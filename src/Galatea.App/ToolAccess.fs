namespace Galatea.App

open System
open System.Diagnostics
open System.IO
open System.Runtime.InteropServices
open System.Text
open System.Threading
open System.Threading.Tasks
open Galatea.Core

// Execution control for the explicitly owner-trusted process adapter. Filesystem roots are not represented here:
// path strings cannot enforce a filesystem capability, so bounded fs tools stay absent until an OS-backed boundary exists.
type ToolAccess = { timeout: TimeSpan }

// `run` executes UNCONFINED: the program has this process's full privileges. The owner opts into that authority explicitly.
module Exec =

    let private killQuietly (p: Process) =
        try
            p.Kill true
        with _ ->
            ()

    // Resolve which shell `run` / a session executes a command line with. `run`'s contract is "interpret a shell
    // command" (pipes, &&, redirection, globs), so it needs a shell — but WHICH one is the owner's environment, not
    // a derived constant. An explicit config value wins; otherwise the platform default: the user's $SHELL (else bash,
    // found on PATH) with -lc on Unix; COMSPEC (else cmd.exe) with /c on Windows. Idempotent on an already-resolved
    // (non-empty) shell. The command strings the model writes are POSIX/bash-shaped, so a non-POSIX $SHELL (e.g. fish) or
    // Windows cmd has different semantics — the owner overrides `shell`/`shellArgs` on the tool access entry when their host needs it.
    let resolveShell (shell: string) (shellArgs: string list) : string * string list =
        let isWindows = RuntimeInformation.IsOSPlatform OSPlatform.Windows

        let envOr name dflt =
            match Environment.GetEnvironmentVariable name with
            | null
            | "" -> dflt
            | v -> v

        let prog =
            if shell <> "" then shell
            elif isWindows then envOr "COMSPEC" "cmd.exe"
            else envOr "SHELL" "bash"

        let argv =
            if not (List.isEmpty shellArgs) then shellArgs
            elif isWindows then [ "/c" ]
            else [ "-lc" ]

        prog, argv

    // Run a program to completion, mapping its result to an honest ToolOutcome. A launch failure is Refused because
    // target code did not start. After Start, timeout or transport failure raises so the loop records Uncertain. A
    // nonzero exit is the tool's own opaque result (Returned). A future sandbox backend prepends its launcher here.
    let run (access: ToolAccess) (program: string) (argv: string list) (cwd: string) : Task<ToolOutcome> =
        task {
            let mutable started = false

            try
                let psi =
                    ProcessStartInfo(
                        program,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        UseShellExecute = false
                    )

                if cwd <> "" then
                    psi.WorkingDirectory <- cwd

                for a in argv do
                    psi.ArgumentList.Add a

                use proc = new Process(StartInfo = psi)
                proc.Start() |> ignore
                started <- true
                let outT = proc.StandardOutput.ReadToEndAsync()
                let errT = proc.StandardError.ReadToEndAsync()
                use cts = new CancellationTokenSource(access.timeout)

                let! timedOut =
                    task {
                        try
                            do! proc.WaitForExitAsync cts.Token
                            return false
                        with :? OperationCanceledException ->
                            return true
                    }

                if timedOut then
                    killQuietly proc
                    // Bound the post-kill drain: a detached grandchild can hold the pipe open so ReadToEnd never hits EOF.
                    // Wait a short grace then raise regardless (output is discarded on timeout) — `use proc` always disposes.
                    try
                        do! Task.WhenAll([| outT :> Task; errT :> Task |]).WaitAsync(TimeSpan.FromSeconds 2.0)
                    with _ ->
                        ()
                    // No honest completion result exists after dispatch; the loop records Uncertain.
                    return raise (TimeoutException(sprintf "timed out after %gs" access.timeout.TotalSeconds))
                else
                    let! out = outT
                    let! err = errT

                    if proc.ExitCode = 0 then
                        return Returned [ Text out ]
                    else
                        return Returned [ Text(sprintf "exit %d: %s%s" proc.ExitCode out err) ]
            with
            | :? TimeoutException as ex -> return raise ex
            | ex when started -> return raise ex
            | ex -> return ToolOutcome.refused "launch_failed" ex.Message
        }

// ---- run SESSIONS: the non-blocking / interactive mode of `run` ----
//
// A long or interactive process should not block model calls. A session opens a command, returns its id at once,
// and the process's output streams back as a `Input` (coalesced per burst, tagged with the session) — the same
// inbound path a person uses, so the core needs no new shape (a session is just another producer of Input).
// The model writes to it verbatim ({session, input}) and closes it (cancel-in-flight). This is also the peer channel of
// § Beyond: reaching another instance IS a session — input in, its Input out.
//
// The channel is PIPES, not a PTY. PTY-backed TTY semantics (so readline / prompts / full-screen TUIs behave, and a
// literal \x03 becomes SIGINT) are a DEFERRED substrate refinement — symmetric with the OS-sandbox `run` defers: the
// ToolAccess (long tasks, line-based interaction, the peer channel, output→Input) is delivered now; the TTY is
// built when load-bearing. Over a pipe, control bytes are just bytes (no signal); to stop a session, close it.
module Sessions =

    [<Literal>]
    let private quietMs = 120 // flush a burst this long after the last line (coalesce per burst)

    [<Literal>]
    let private maxBurst = 65536 // ...or flush immediately at this size, so one window isn't blown

    type private Session =
        { proc: Process
          timer: Timer // one-shot debounce, reset on each line
          closed: bool ref // closed deliberately by the model → suppress the exit notice it didn't ask for
          disposing: int ref } // dispose-once guard: Exited / close / shutdown may all race to clean up

    // Process-global: there is one runtime instance per process, matching the lifetime of the MCP clients.
    let private sessions =
        Collections.Concurrent.ConcurrentDictionary<string, Session>()

    // How a session's output reaches the model: injected as an Input (the runtime never fabricates it). The shell wires
    // this once at startup (`setEmitter`) to the inbox. Until it is wired there is no honest output channel, so
    // openSession REFUSES rather than promise a stream it would silently drop. Process-global, like the registry.
    let mutable private emitter: string -> string -> unit = fun _ _ -> ()
    let mutable private wired = false

    let setEmitter (f: string -> string -> unit) =
        emitter <- f
        wired <- true

    // Dispose a session's OS handles (timer + process) exactly once, whichever path reaches it first.
    let private dispose (proc: Process) (timer: Timer) (guard: int ref) =
        if System.Threading.Interlocked.Exchange(guard, 1) = 0 then
            try
                timer.Dispose()
            with _ ->
                ()

            try
                proc.Dispose()
            with _ ->
                ()

    // Open a session: spawn `command` via the resolved shell (Exec.resolveShell — "" / [] = platform default),
    // stream coalesced output to the inbox (as Input), return the id. Unconfined, like sync `run` — there is no
    // `ToolAccess` to wrap until the OS-sandbox backend lands (same deferral).
    let openSession (shell: string) (shellArgs: string list) (cwd: string) (command: string) : ToolOutcome =
        if not wired then
            ToolOutcome.refused
                "session_unavailable"
                "sessions are not wired in this context; their output would be lost"
        else

            let shellProg, shellArgv = Exec.resolveShell shell shellArgs
            let mutable started = false

            try
                let psi =
                    ProcessStartInfo(
                        shellProg,
                        RedirectStandardInput = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        UseShellExecute = false
                    )

                for a in shellArgv do
                    psi.ArgumentList.Add a

                psi.ArgumentList.Add command

                if cwd <> "" then
                    psi.WorkingDirectory <- cwd

                let id = Guid.NewGuid().ToString("N").Substring(0, 8)
                let proc = new Process(StartInfo = psi)
                let buf = StringBuilder()
                let gate = obj ()
                let closed = ref false
                let guard = ref 0

                let flush () =
                    let burst =
                        lock gate (fun () ->
                            let t = buf.ToString() in
                            buf.Clear() |> ignore
                            t)

                    if burst <> "" then
                        emitter id burst

                let timer = new Timer((fun _ -> flush ()), null, Timeout.Infinite, Timeout.Infinite)

                let onData (line: string) =
                    if not (isNull line) then
                        let overflow =
                            lock gate (fun () ->
                                buf.AppendLine line |> ignore
                                buf.Length >= maxBurst)

                        if overflow then
                            flush ()
                        else
                            timer.Change(quietMs, Timeout.Infinite) |> ignore // debounce: emit on quiet

                proc.OutputDataReceived.Add(fun e -> onData e.Data)
                proc.ErrorDataReceived.Add(fun e -> onData e.Data)
                proc.EnableRaisingEvents <- true

                proc.Exited.Add(fun _ ->
                    // Drain the readers to EOF first so the final output flushes BEFORE the exit notice (honest ordering).
                    // The PARAMETERLESS WaitForExit() waits for the output handlers; run it bounded so a grandchild holding
                    // the pipe open can't park us forever (its late tail just arrives later; the close path produces EOF).
                    try
                        (Task.Run(fun () -> proc.WaitForExit())).Wait 2000 |> ignore
                    with _ ->
                        ()

                    flush ()

                    if not closed.Value then
                        emitter
                            id
                            (sprintf
                                "(session %s exited %d)"
                                id
                                (try
                                    proc.ExitCode
                                 with _ ->
                                     -1))

                    sessions.TryRemove id |> ignore
                    dispose proc timer guard)
                // Register BEFORE Start: a fast-exiting command can fire Exited before we get here, and the handler must
                // find the entry to remove (else a dead session lingers and the exit notice races the opened-reply).
                sessions.[id] <-
                    { proc = proc
                      timer = timer
                      closed = closed
                      disposing = guard }
                // If Start / BeginRead throws (e.g. a bad cwd), Exited never fires on a never-started process — so clean up
                // here, else the entry leaks (a stray Process+Timer, and a dishonest closeSession). dispose is guard-idempotent.
                try
                    proc.Start() |> ignore
                    started <- true
                    proc.BeginOutputReadLine()
                    proc.BeginErrorReadLine()
                with _ ->
                    sessions.TryRemove id |> ignore

                    if started then
                        try
                            proc.Kill true
                        with _ ->
                            ()

                    dispose proc timer guard
                    reraise ()

                Returned
                    [ Text(
                          sprintf
                              "session %s opened — output streams as it arrives. Write to it with {\"session\":\"%s\",\"input\":\"...\"}; close it with {\"session\":\"%s\",\"close\":true}."
                              id
                              id
                              id
                      ) ]
            with
            | ex when started -> raise ex
            | ex -> ToolOutcome.refused "session_open_failed" ex.Message

    // Write to a session's stdin, VERBATIM (control chars are just bytes — no signal over a pipe; close to stop).
    // BOUNDED by `timeout`: a child that is not reading can fill the pipe. Once a write begins, timeout or failure is
    // raised so the loop records Uncertain; it cannot honestly prove how many bytes reached the child.
    let writeSession (timeout: TimeSpan) (id: string) (input: string) : Task<ToolOutcome> =
        task {
            match sessions.TryGetValue id with
            | false, _ -> return ToolOutcome.refused "session_missing" (sprintf "no such session: %s" id)
            | true, s ->
                if
                    s.closed.Value
                    || try
                        s.proc.HasExited
                       with _ ->
                           true
                then
                    return ToolOutcome.refused "session_closed" (sprintf "session %s has closed" id)
                else
                    try
                        do! s.proc.StandardInput.WriteAsync(input).WaitAsync timeout
                        do! s.proc.StandardInput.FlushAsync().WaitAsync timeout
                        return Returned [ Text(sprintf "wrote to session %s" id) ]
                    with
                    | :? TimeoutException as ex -> return raise ex
                    | ex -> return raise ex
        }

    // Close (cancel) a session: mark it closed (so its imminent exit isn't echoed back as an unbidden notice) and
    // kill it; the Exited handler does the cleanup. An absent id is an honest no-op, never a fabricated success.
    let closeSession (id: string) : ToolOutcome =
        match sessions.TryGetValue id with
        | false, _ -> Returned [ Text(sprintf "(no such session %s — it may have already closed)" id) ]
        | true, s ->
            s.closed.Value <- true

            try
                s.proc.Kill true
            with ex ->
                raise ex // the close may have raced or partially taken effect; the loop records Uncertain

            Returned [ Text(sprintf "closed session %s" id) ]

    // Live sessions for `status`: (id, alive). A finished session removes itself on Exited, so this is the open set.
    let openSessions () : (string * bool) list =
        [ for kv in sessions ->
              kv.Key,
              (try
                  not kv.Value.proc.HasExited
               with _ ->
                   false) ]

    // Kill every surviving session when the loop ends — a session never outlives the runtime instance (symmetric with MCP clients).
    let shutdownAll () =
        for kv in sessions do
            kv.Value.closed.Value <- true

            try
                kv.Value.proc.Kill true
            with _ ->
                ()

            dispose kv.Value.proc kv.Value.timer kv.Value.disposing

        sessions.Clear()
