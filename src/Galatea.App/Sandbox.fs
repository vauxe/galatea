namespace Galatea.App

open System
open System.Diagnostics
open System.IO
open System.Net
open System.Runtime.InteropServices
open System.Text
open System.Threading
open System.Threading.Tasks
open Galatea.Core

// The boundary between the runtime instance and external systems: one ToolAccess value bounds what a tool may reach.
// It is not a judge of intent; it is a mechanism-enforced bound. The substrate is never exposed through fs tools; allowedHosts default-deny.
type NetworkAccess =
    | NoNetwork
    | AllowedHosts of string list // exact host or "*.suffix"

type ToolAccess =
    { reads: string list     // directories the tool may read
      writes: string list     // directories the tool may write (default: a fresh scratch dir)
      allowedHosts: NetworkAccess
      timeout: TimeSpan }

[<CompilationRepresentation(CompilationRepresentationFlags.ModuleSuffix)>]
module ToolAccess =

    let scratchOnly (scratch: string) : ToolAccess =
        { reads = [ scratch ]; writes = [ scratch ]; allowedHosts = NoNetwork; timeout = TimeSpan.FromSeconds 30.0 }

    // A real path: resolve EVERY component's symlinks (not just the leaf), so a path through a symlinked
    // intermediate directory (e.g. work/peek → store) canonicalizes to its true target. Path.GetFullPath resolves
    // `..` but no symlinks; resolving only the leaf (the old bug) misses an intermediate-dir link that escapes a
    // access path into the store. Resolve the parent first (recursively), then the leaf's own link chain. A path that
    // doesn't exist yet (a file about to be written) keeps its real, resolved parent.
    let rec private canon (p: string) : string =
        let full = Path.GetFullPath p
        match Path.GetDirectoryName full with
        | null | "" -> full // a root (e.g. "/")
        | parent ->
            let realParent = canon parent
            let combined = Path.Combine(realParent, Path.GetFileName full)
            // resolve the leaf's whole link chain (returnFinalTarget = true) whether it's a dir or a file link.
            let resolved =
                try
                    let di = DirectoryInfo combined
                    if di.Exists then (match di.ResolveLinkTarget true with null -> None | t -> Some t.FullName)
                    else
                        let fi = FileInfo combined
                        if fi.Exists then (match fi.ResolveLinkTarget true with null -> None | t -> Some t.FullName)
                        else None
                with _ -> None
            match resolved with
            | Some target -> canon target // re-normalize the resolved target (firmlinks, intermediate links) for a consistent realpath; a final target is never itself a link, so this terminates
            | None -> combined

    // Path comparison: case-insensitive on macOS/Windows (whose default filesystems are), case-sensitive on Linux.
    // So the store guard never misses a case-variant of the store on a case-insensitive FS, and an access entry never
    // widens to a differently-cased sibling on a case-sensitive one. Both directions stay fail-closed.
    let private pathCmp =
        if RuntimeInformation.IsOSPlatform OSPlatform.Linux then StringComparison.Ordinal else StringComparison.OrdinalIgnoreCase

    let private eq (a: string) (b: string) = String.Equals(a, b, pathCmp)

    // `p` is strictly under `root` (root's subtree, not root itself). Don't double the separator when root is the
    // filesystem root "/" (else the prefix "//" matches nothing and a "/" access entry would be silently accepted-but-inert).
    let private under (root: string) (p: string) =
        let sep = string Path.DirectorySeparatorChar
        let prefix = if root.EndsWith sep then root else root + sep
        p.StartsWith(prefix, pathCmp)

    // True if `path` canonicalizes to one of `roots` or somewhere under it (symlinks fully resolved). The fs
    // primitives use this to keep a tool inside its allowed reads/writes — the same canonicalization `validate`
    // uses, so the store (already excluded from fs ToolAccess) stays unreachable even through an intermediate link.
    let within (roots: string list) (path: string) : bool =
        let p = canon path
        roots |> List.exists (fun r -> let r = canon r in eq p r || under r p)

    // The fully-resolved real path (every component's symlinks resolved). The fs primitives perform the actual read/
    // write on THIS path — the same one `within` validated — so an intermediate-dir symlink can't redirect the op
    // between check and use. (The residual leaf-symlink race awaits the OS-sandbox backend's O_NOFOLLOW-equivalent.)
    let canonical (p: string) : string = canon p

    // Reject a ToolAccess that would let a tool reach the runtime instance's own store — event ledger / seed / memory are never
    // exposed through fs tools (the irreversible identity boundary that does not move). Rejects the store, anything under it, and
    // any ancestor that would contain it — after fully resolving symlinks and case.
    let validate (storeDir: string) (access: ToolAccess) : Result<ToolAccess, string> =
        let store = canon storeDir
        let touchesStore (p: string) =
            let q = canon p
            eq q store || under store q || under q store
        if (access.reads @ access.writes) |> List.exists touchesStore then
            Error "ToolAccess must not name the runtime instance's store"
        else
            Ok access

// NetworkAccess policy: a default-deny allowlist + a pure IP classifier (ported from openclaw net-policy/ip.ts) so a
// host that resolves into a private/loopback/metadata range can't be reached. Fail-closed on anything unparsed.
// NOTE: no live caller today — `net.fetch` was folded into `run`, and the `mcp` HTTP transport connects to an
// owner-configured (often localhost) endpoint, so it is trusted, not allowlist-vetted. Retained (and unit-tested)
// for the allowedHosts backend that will confine `run`'s network once the OS sandbox lands; the `allowedHosts` field is likewise
// carried but not yet consumed. Not dead-by-accident — kept on purpose for that seam.
module NetPolicy =

    type Decision =
        | Allowed
        | Denied of string

    // True for non-global IPs we must never let a tool reach: loopback/private/link-local/CGNAT/benchmark/
    // multicast/reserved (v4) and loopback/link-local/ULA/multicast (v6), incl. IPv4-mapped IPv6.
    let rec isBlockedIp (s: string) : bool =
        match IPAddress.TryParse s with
        | false, _ -> true // unparseable → fail-closed
        | true, ip ->
            let b = ip.GetAddressBytes()
            if b.Length = 4 then
                let o0, o1 = int b.[0], int b.[1]
                o0 = 0 // 0.0.0.0/8
                || o0 = 10 // private
                || o0 = 127 // loopback
                || (o0 = 169 && o1 = 254) // link-local (incl. 169.254.169.254 metadata)
                || (o0 = 172 && o1 >= 16 && o1 <= 31) // private
                || (o0 = 192 && o1 = 168) // private
                || (o0 = 100 && o1 >= 64 && o1 <= 127) // CGNAT 100.64/10 (incl. 100.100.100.200 metadata)
                || (o0 = 198 && (o1 = 18 || o1 = 19)) // benchmark 198.18/15
                || o0 >= 224 // multicast / reserved / broadcast
            elif b.Length = 16 then
                // IPv4-mapped ::ffff:a.b.c.d — classify the embedded v4.
                let mappedV4 = (b.[0..9] |> Array.forall ((=) 0uy)) && b.[10] = 0xffuy && b.[11] = 0xffuy
                if mappedV4 then
                    isBlockedIp (IPAddress(b.[12..15]).ToString())
                else
                    let b0, b1 = int b.[0], int b.[1]
                    // transition forms that tunnel a v4 — classify the embedded address (NAT64, 6to4) or block (Teredo)
                    let nat64 = b0 = 0x00 && b1 = 0x64 && int b.[2] = 0xff && int b.[3] = 0x9b && (b.[4..11] |> Array.forall ((=) 0uy)) // 64:ff9b::/96
                    let sixToFour = b0 = 0x20 && b1 = 0x02 // 2002::/16
                    let teredo = b0 = 0x20 && b1 = 0x01 && b.[2] = 0uy && b.[3] = 0uy // 2001:0000::/32
                    if nat64 then isBlockedIp (IPAddress(b.[12..15]).ToString())
                    elif sixToFour then isBlockedIp (IPAddress(b.[2..5]).ToString())
                    elif teredo then true
                    else
                        IPAddress.IsLoopback ip // ::1
                        || (b |> Array.forall ((=) 0uy)) // ::
                        || b0 = 0xff // multicast ff00::/8
                        || (b0 = 0xfe && (b1 &&& 0xc0) = 0x80) // link-local fe80::/10
                        || (b0 &&& 0xfe) = 0xfc // unique-local fc00::/7
            else
                true

    let private hostAllowed (allow: string list) (host: string) =
        allow
        |> List.exists (fun a ->
            if a.StartsWith "*." then
                host.EndsWith(a.Substring 1, StringComparison.OrdinalIgnoreCase) // ".example.com"
                || String.Equals(host, a.Substring 2, StringComparison.OrdinalIgnoreCase) // bare apex
            else
                String.Equals(host, a, StringComparison.OrdinalIgnoreCase))

    // Pre-DNS check: http(s) only; host in the allowlist; a literal-IP host not in a blocked range.
    let check (allow: string list) (uri: Uri) : Decision =
        if uri.Scheme <> Uri.UriSchemeHttp && uri.Scheme <> Uri.UriSchemeHttps then
            Denied("scheme not allowed: " + uri.Scheme)
        else
            let host = uri.Host
            match IPAddress.TryParse host with
            | true, _ when isBlockedIp host -> Denied("blocked address: " + host)
            | _ -> if hostAllowed allow host then Allowed else Denied("host not in allowlist: " + host)

    // The post-DNS rebind defense — re-resolving the host and connecting ONLY to a vetted global IP via `isBlockedIp`,
    // pinning the connection so a host can't resolve public at check time and private at connect time — belongs in the
    // allowedHosts backend (the `mcp` HTTP transport / OS sandbox) when it lands. There is no live HTTP caller today.

// Runs an external program for the `run` tool. The OS sandbox (Seatbelt/bwrap) that would confine it to the
// ToolAccess's reads/writes/allowedHosts is SET ASIDE for now (built when load-bearing), so `run` executes UNCONFINED —
// the program has this process's full privileges; the ToolAccess's fs/allowedHosts are advisory here, not enforced
// (`run` is owner-provisioned and the owner is warned at startup). When an OS backend returns, `run` becomes
// `backend wraps argv`, enforcing the ToolAccess — the seam is this module and the unchanged `ToolAccess` type.
module Sandbox =

    [<Literal>]
    let private maxRunOutput = 262144 // 256 KiB — bound one run's output into one attention window (oversized → blob is a later seam)

    // Cap output to one window, with an honest, non-silent truncation note. Back off a split surrogate pair so the
    // cut never emits a lone U+FFFD.
    let private bound (s: string) =
        if s.Length <= maxRunOutput then s
        else
            let cut = if maxRunOutput > 0 && Char.IsHighSurrogate s.[maxRunOutput - 1] then maxRunOutput - 1 else maxRunOutput
            s.Substring(0, cut) + sprintf "\n(truncated; %d chars total)" s.Length

    let private firstLine (s: string) =
        match s.Split('\n') |> Array.tryHead with
        | Some l -> l.Trim()
        | None -> ""

    // A nonzero exit whose stderr smells like an OS sandbox/permission denial → an honest Refused, not a
    // (still-untrusted) Returned. Best-effort heuristic, as codex's is.
    let private looksDenied (stderr: string) =
        let s = stderr.ToLowerInvariant()
        [ "operation not permitted"; "permission denied"; "read-only file system"; "sandbox"; "seccomp"; "landlock" ]
        |> List.exists s.Contains

    let private killQuietly (p: Process) = try p.Kill true with _ -> ()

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
            | null | "" -> dflt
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

    // Run a program to completion, mapping its result to an honest ToolOutcome. A timeout is no honest answer (raises →
    // the shell folds it to an attributed ToolCompleted Refused); a launch failure is a Refused; a nonzero exit is the tool's
    // own opaque failure (Returned). When an OS sandbox backend returns, it prepends a launcher to the argv here.
    let run (access: ToolAccess) (program: string) (argv: string list) (cwd: string) : Task<ToolOutcome> =
        task {
            try
                let psi = ProcessStartInfo(program, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false)
                if cwd <> "" then psi.WorkingDirectory <- cwd
                for a in argv do psi.ArgumentList.Add a
                use proc = new Process(StartInfo = psi)
                proc.Start() |> ignore
                let outT = proc.StandardOutput.ReadToEndAsync()
                let errT = proc.StandardError.ReadToEndAsync()
                use cts = new CancellationTokenSource(access.timeout)
                let! timedOut =
                    task {
                        try
                            do! proc.WaitForExitAsync cts.Token
                            return false
                        with :? OperationCanceledException -> return true
                    }
                if timedOut then
                    killQuietly proc
                    // Bound the post-kill drain: a detached grandchild can hold the pipe open so ReadToEnd never hits EOF.
                    // Wait a short grace then raise regardless (output is discarded on timeout) — `use proc` always disposes.
                    try
                        do! Task.WhenAll([| (outT :> Task); (errT :> Task) |]).WaitAsync(TimeSpan.FromSeconds 2.0)
                    with _ -> ()
                    // a timeout is no honest answer (not a boundary refusal): raise → the shell folds it to a ToolCompleted Refused.
                    return raise (TimeoutException(sprintf "timed out after %gs" access.timeout.TotalSeconds))
                else
                    let! out = outT
                    let! err = errT
                    if proc.ExitCode = 0 then return Returned [ Text(bound out) ]
                    elif looksDenied err then return Refused("not permitted: " + firstLine err)
                    else return Returned [ Text(bound (sprintf "exit %d: %s%s" proc.ExitCode out err)) ] // the tool's own failure, opaque
            with
            | :? TimeoutException as ex -> return raise ex // no answer -> an attributed ToolCompleted Refused, never a fabricated Refused/Returned
            | ex -> return Refused("could not run: " + ex.Message)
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
          timer: Timer            // one-shot debounce, reset on each line
          closed: bool ref        // closed deliberately by the model → suppress the exit notice it didn't ask for
          disposing: int ref }    // dispose-once guard: Exited / close / shutdown may all race to clean up

    // Process-global: there is one runtime instance per process, so the registry is the process's (symmetric with the old
    // background-run registry it replaces, and with the MCP clients).
    let private sessions = System.Collections.Concurrent.ConcurrentDictionary<string, Session>()

    // How a session's output reaches the model: injected as an Input (the runtime never fabricates it). The shell wires
    // this once at startup (`setEmitter`) to the inbox. Until it is wired there is no honest output channel, so
    // openSession REFUSES rather than promise a stream it would silently drop. Process-global, like the registry.
    let mutable private emitter: string -> string -> unit = fun _ _ -> ()
    let mutable private wired = false
    let setEmitter (f: string -> string -> unit) = emitter <- f; wired <- true

    // Dispose a session's OS handles (timer + process) exactly once, whichever path reaches it first.
    let private dispose (proc: Process) (timer: Timer) (guard: int ref) =
        if System.Threading.Interlocked.Exchange(guard, 1) = 0 then
            (try timer.Dispose() with _ -> ())
            (try proc.Dispose() with _ -> ())

    // Open a session: spawn `command` via the resolved shell (Sandbox.resolveShell — "" / [] = platform default),
    // stream coalesced output to the inbox (as Input), return the id. Unconfined, like sync `run` — there is no
    // `ToolAccess` to wrap until the OS-sandbox backend lands (same deferral).
    let openSession (shell: string) (shellArgs: string list) (cwd: string) (command: string) : ToolOutcome =
        if not wired then Refused "sessions are not wired in this context (no Input channel) — its output would be lost"
        else

        let shellProg, shellArgv = Sandbox.resolveShell shell shellArgs
        try
            let psi = ProcessStartInfo(shellProg, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false)
            for a in shellArgv do psi.ArgumentList.Add a
            psi.ArgumentList.Add command
            if cwd <> "" then psi.WorkingDirectory <- cwd
            let id = Guid.NewGuid().ToString("N").Substring(0, 8)
            let proc = new Process(StartInfo = psi)
            let buf = StringBuilder()
            let gate = obj ()
            let closed = ref false
            let guard = ref 0
            let flush () =
                let burst = lock gate (fun () -> let t = buf.ToString() in buf.Clear() |> ignore; t)
                if burst <> "" then emitter id burst
            let timer = new Timer((fun _ -> flush ()), null, Timeout.Infinite, Timeout.Infinite)
            let onData (line: string) =
                if not (isNull line) then
                    let overflow = lock gate (fun () -> buf.AppendLine line |> ignore; buf.Length >= maxBurst)
                    if overflow then flush ()
                    else timer.Change(quietMs, Timeout.Infinite) |> ignore // debounce: emit on quiet
            proc.OutputDataReceived.Add(fun e -> onData e.Data)
            proc.ErrorDataReceived.Add(fun e -> onData e.Data)
            proc.EnableRaisingEvents <- true
            proc.Exited.Add(fun _ ->
                // Drain the readers to EOF first so the final output flushes BEFORE the exit notice (honest ordering).
                // The PARAMETERLESS WaitForExit() waits for the output handlers; run it bounded so a grandchild holding
                // the pipe open can't park us forever (its late tail just arrives later; the close path produces EOF).
                (try (Task.Run(fun () -> proc.WaitForExit())).Wait 2000 |> ignore with _ -> ())
                flush ()
                if not closed.Value then
                    emitter id (sprintf "(session %s exited %d)" id (try proc.ExitCode with _ -> -1))
                sessions.TryRemove id |> ignore
                dispose proc timer guard)
            // Register BEFORE Start: a fast-exiting command can fire Exited before we get here, and the handler must
            // find the entry to remove (else a dead session lingers and the exit notice races the opened-reply).
            sessions.[id] <- { proc = proc; timer = timer; closed = closed; disposing = guard }
            // If Start / BeginRead throws (e.g. a bad cwd), Exited never fires on a never-started process — so clean up
            // here, else the entry leaks (a stray Process+Timer, and a dishonest closeSession). dispose is guard-idempotent.
            try
                proc.Start() |> ignore
                proc.BeginOutputReadLine()
                proc.BeginErrorReadLine()
            with _ ->
                sessions.TryRemove id |> ignore
                dispose proc timer guard
                reraise ()
            Returned [ Text(sprintf "session %s opened — output streams as it arrives. Write to it with {\"session\":\"%s\",\"input\":\"...\"}; close it with {\"session\":\"%s\",\"close\":true}." id id id) ]
        with ex ->
            Refused("could not open session: " + ex.Message)

    // Write to a session's stdin, VERBATIM (control chars are just bytes — no signal over a pipe; close to stop).
    // BOUNDED by `timeout`: a child that isn't reading fills the OS pipe buffer; a blocking write would freeze the
    // single-writer loop, so it is async + deadlined and honestly Refused on timeout (never a frozen loop).
    // (Two concurrent writes to the SAME session — a reply's parallel tool calls — are not serialized; the shared
    // StreamWriter may throw, which surfaces as an honest `write failed` Refused, never a fabricated success.)
    let writeSession (timeout: TimeSpan) (id: string) (input: string) : Task<ToolOutcome> =
        task {
            match sessions.TryGetValue id with
            | false, _ -> return Refused(sprintf "no such session: %s (it may have closed)" id)
            | true, s ->
                if s.closed.Value || (try s.proc.HasExited with _ -> true) then
                    return Refused(sprintf "session %s has closed" id)
                else
                    try
                        do! s.proc.StandardInput.WriteAsync(input).WaitAsync timeout
                        do! s.proc.StandardInput.FlushAsync().WaitAsync timeout
                        return Returned [ Text(sprintf "wrote to session %s" id) ]
                    with
                    | :? TimeoutException -> return Refused(sprintf "write to session %s timed out — it is not reading its input" id)
                    | ex -> return Refused("write failed: " + ex.Message)
        }

    // Close (cancel) a session: mark it closed (so its imminent exit isn't echoed back as an unbidden notice) and
    // kill it; the Exited handler does the cleanup. An absent id is an honest no-op, never a fabricated success.
    let closeSession (id: string) : ToolOutcome =
        match sessions.TryGetValue id with
        | false, _ -> Returned [ Text(sprintf "(no such session %s — it may have already closed)" id) ]
        | true, s ->
            s.closed.Value <- true
            (try s.proc.Kill true with _ -> ()) // → fires Exited, which flushes, skips the notice (closed), removes, disposes
            Returned [ Text(sprintf "closed session %s" id) ]

    // Live sessions for `status`: (id, alive). A finished session removes itself on Exited, so this is the open set.
    let openSessions () : (string * bool) list =
        [ for kv in sessions -> kv.Key, (try not kv.Value.proc.HasExited with _ -> false) ]

    // Kill every surviving session when the loop ends — a session never outlives the runtime instance (symmetric with MCP clients).
    let shutdownAll () =
        for kv in sessions do
            kv.Value.closed.Value <- true
            (try kv.Value.proc.Kill true with _ -> ())
            dispose kv.Value.proc kv.Value.timer kv.Value.disposing
        sessions.Clear()
