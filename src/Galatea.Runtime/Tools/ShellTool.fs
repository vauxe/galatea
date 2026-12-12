namespace Galatea.App.Tools

open Galatea.Core
open System
open System.IO
open System.Text
open System.Threading
open System.Threading.Tasks
open Galatea.Agent
open Galatea.App.Common
open Galatea.App.Common.ResultWorkflow

/// Combined command output, written through as it arrives and retained with a bounded head and tail.
type internal ShellCapture(limit: int, write: string -> unit) =
    let gate = Lock()
    let half = limit / 2
    let head = StringBuilder()
    let tail = lazy (Array.zeroCreate<char> half)
    let mutable tailLength = 0
    let mutable next = 0
    let mutable omitted = 0L

    member _.Add(text: string) =
        write text

        Galatea.Sync.withLock gate (fun () ->
            let leading = min (half - head.Length) text.Length
            head.Append(text, 0, leading) |> ignore
            let count = text.Length - leading
            let retained = min count half
            omitted <- omitted + int64 (max 0 (count - (half - tailLength)))

            if retained > 0 then
                let first = min retained (half - next)
                let start = text.Length - retained
                text.CopyTo(start, tail.Value, next, first)
                text.CopyTo(start + first, tail.Value, 0, retained - first)
                next <- (next + retained) % half
                tailLength <- min half (tailLength + retained))

    member _.Text =
        Galatea.Sync.withLock gate (fun () ->
            let output = StringBuilder(head.Length + tailLength)
            output.Append(head) |> ignore

            if omitted > 0L then
                output.Append($"\n[... %d{omitted} characters omitted; see the retained task output file ...]\n")
                |> ignore

            if tailLength > 0 then
                let start = if tailLength = half then next else 0
                let first = min tailLength (half - start)

                output.Append(tail.Value, start, first).Append(tail.Value, 0, tailLength - first)
                |> ignore

            output.ToString())

/// How a command ended, as observed by its owner.
[<RequireQualifiedAccess>]
type ShellEnd =
    | Exited of code: int
    | TimedOut of timeoutMs: int
    /// The process failed; whether the command's effects completed is unknown.
    | ProcessFailed of reason: string

/// Whether every byte of output reached the capture.
[<RequireQualifiedAccess>]
type ShellCaptureEnd =
    | Complete
    | PipeHeldOpen
    | Failed of reason: string

module ShellTool =
    /// Retained characters of combined output; the task output file has a separate byte limit.
    [<Literal>]
    let private capturedCharacters = 1_000_000

    let private linux = OperatingSystem.IsLinux()

    /// A command and its optional hard time bound; without one it runs until it ends or is stopped.
    type internal Request =
        {
            command: string
            timeoutMs: int option
            background: bool
            launch: ShellLaunch
        }

    // ---- pure core ----

    let private disabled =
        "Unsandboxed commands are disabled by permissions.allow_unsandboxed."

    let internal parse allowUnsandboxed shellAccess arguments =
        result {
            let fields = [ "command"; "timeout_ms"; "description"; "background" ]

            let fields =
                match shellAccess with
                | ShellAccess.Workspace _ -> "network" :: "unsandboxed" :: fields
                | _ -> fields

            let! root = ToolJson.parseObject fields arguments
            let! command = ToolJson.requiredString root "command"
            let! description = ToolJson.optionalString root "description"

            let! background = ToolJson.flag root "background"
            let! unsandboxed = ToolJson.flag root "unsandboxed"

            let! launch =
                result {
                    if unsandboxed then
                        do! check allowUnsandboxed disabled

                        do!
                            check
                                (StrictJson.tryProperty "network" root |> Option.isNone)
                                "'unsandboxed' cannot be combined with 'network'."

                        do!
                            check
                                (description |> Option.exists (String.IsNullOrWhiteSpace >> not))
                                "Unsandboxed commands require a nonblank 'description'."

                        return ShellLaunch.Unsandboxed
                    else
                        let! network = ToolJson.flag root "network"

                        return
                            ShellLaunch.Sandboxed(
                                if network then
                                    ShellAccess.Workspace NetworkAccess.Online
                                else
                                    shellAccess
                            )
                }

            let! timeout = ToolJson.optionalInt root "timeout_ms" 1 Int32.MaxValue
            do! check (not (String.IsNullOrWhiteSpace command)) "'command' must not be blank."
            do! check (not (command.Contains '\000')) "'command' must not contain NUL characters."

            return
                {
                    command = command
                    timeoutMs = timeout
                    background = background
                    launch = launch
                }
        }

    let internal target allowUnsandboxed shellAccess arguments =
        parse allowUnsandboxed shellAccess arguments
        |> Result.map (fun request ->
            match request.launch with
            | ShellLaunch.Unsandboxed -> Target.Scope CommandScope.Unsandboxed
            | ShellLaunch.Sandboxed(ShellAccess.Workspace NetworkAccess.Online) ->
                Target.Scope CommandScope.NetworkSandbox
            | ShellLaunch.Sandboxed _ -> Target.Scope CommandScope.OfflineSandbox)

    let private captureNote capture =
        match capture with
        | ShellCaptureEnd.Complete -> ""
        | ShellCaptureEnd.PipeHeldOpen -> "\n[Output capture stopped: a background process kept the output pipe open.]"
        | ShellCaptureEnd.Failed reason -> $"\n[Output capture failed: %s{reason}]"

    /// The task outcome for a command that was not cancelled.
    let internal outcome (output: string) capture ending =
        let output = output + captureNote capture

        match ending with
        | ShellEnd.Exited code ->
            let body =
                if output = "" then "(no output)\n"
                elif output.EndsWith('\n') then output
                else output + "\n"

            Outcome.Returned [ Part.Text $"%s{body}Exit code: %d{code}" ]
        | ShellEnd.TimedOut timeoutMs ->
            Outcome.Failed $"%s{output}\nCommand timed out after %d{timeoutMs} ms; its process tree was terminated."
        | ShellEnd.ProcessFailed reason -> Outcome.Unknown $"%s{output}\nThe command's process failed: %s{reason}"

    // ---- process shell ----

    let private fromPlan plan =
        let launched = ShellProcess.launch plan

        try
            // Commands read end of file; the core offers no interactive input.
            use input = launched.stdin
            plan.seccomp |> Option.iter (fun filter -> input.Write filter)
        with _ ->
            launched.release ()
            reraise ()

        launched

    let private startUnsandboxed excluded directory command =
        let temp = Directory.CreateTempSubdirectory "gt-"

        let removeTemp () =
            if Directory.Exists temp.FullName then
                temp.Delete true

        let mutable launched = false

        try
            ExecutionEnvironment.unsandboxed excluded directory temp.FullName command
            |> Result.map (fun plan ->
                let child = fromPlan plan
                launched <- true

                { child with
                    release =
                        fun () ->
                            try
                                child.release ()
                            finally
                                removeTemp ()
                })
        finally
            if not launched then
                removeTemp ()

    /// Decodes one pipe as UTF-8 and passes each chunk on as it arrives. The loop state is local to this task.
    let private pump (stream: Stream) (sink: string -> unit) =
        task {
            let decoder = Encoding.UTF8.GetDecoder()
            let bytes = Array.zeroCreate<byte> 8192
            let chars = Array.zeroCreate<char>(Encoding.UTF8.GetMaxCharCount bytes.Length)
            let mutable reading = true

            while reading do
                let! count = stream.ReadAsync(bytes.AsMemory())
                let flush = count = 0
                let decoded = decoder.GetChars(bytes, 0, count, chars, 0, flush)

                if decoded > 0 then
                    sink (String(chars, 0, decoded))

                reading <- not flush
        }

    /// Waits for both pipes to drain. The Linux PID namespace ends every descendant, so pipes reach end of
    /// file; elsewhere a background process can hold them open after the command exits.
    let private drain (pumps: Task) =
        task {
            let limit =
                if linux then
                    ResourceCleanup.timeout
                else
                    TimeSpan.FromSeconds 2.

            try
                do! pumps.WaitAsync limit
                return ShellCaptureEnd.Complete
            with
            | :? TimeoutException when not pumps.IsCompleted -> return ShellCaptureEnd.PipeHeldOpen
            // boundary: Output failures are reflected in the recorded shell capture status.
            | _ ->
                return
                    match Option.ofObj pumps.Exception with
                    | Some failure -> ShellCaptureEnd.Failed(failure.GetBaseException().Message)
                    | None -> ShellCaptureEnd.Complete
        }

    /// Runs one command, streaming combined output to `context.write`.
    /// Cancellation and timeout stop the process tree; cancellation then propagates to the core.
    let internal execute
        backend
        allowUnsandboxed
        keepEnvironment
        (context: ToolContext)
        (request: Request)
        (cancellation: CancellationToken)
        =
        task {
            cancellation.ThrowIfCancellationRequested()

            let prepared =
                result {
                    if
                        request.launch <> ShellLaunch.Sandboxed ShellAccess.ReadOnly
                        && request.launch <> ShellLaunch.Sandboxed ShellAccess.ReviewWorktree
                    then
                        do! context.CommitIfActive ignore

                    cancellation.ThrowIfCancellationRequested()

                    if request.launch = ShellLaunch.Unsandboxed then
                        do! check (allowUnsandboxed ()) disabled

                    let! workdir = context.directory |> ofOption "Shell requires a workspace."

                    match context.settings.workspace, request.launch with
                    | Workspace.Dir(_, WorkspaceAccess.ReadOnly), ShellLaunch.Sandboxed ShellAccess.ReadOnly
                    | Workspace.Worktree(_, WorkspaceAccess.ReadOnly), ShellLaunch.Sandboxed ShellAccess.ReviewWorktree ->
                        ()
                    | (Workspace.Dir(_, WorkspaceAccess.ReadOnly) | Workspace.Worktree(_, WorkspaceAccess.ReadOnly)), _ ->
                        return! Error "This workspace is read-only."
                    | Workspace.Worktree _,
                      (ShellLaunch.Unsandboxed | ShellLaunch.Sandboxed(ShellAccess.Workspace NetworkAccess.Online)) ->
                        return! Error "Managed worktrees require an offline sandbox."
                    | _ -> ()

                    return workdir
                }

            let! started =
                task {
                    match prepared with
                    | Error reason -> return Error reason
                    | Ok workdir ->
                        let! reads = context.worktreeReads cancellation

                        return
                            result {
                                let! root, allowed = reads

                                match root, context.settings.workspace with
                                | Some _, Workspace.Worktree(wt, _) ->
                                    do! check (List.contains wt.path allowed) "The mounted worktree is unavailable."
                                | Some root, _ when HostFilePath.within root workdir ->
                                    return! Error "Shell access here requires a managed worktree mount."
                                | _ -> ()

                                cancellation.ThrowIfCancellationRequested()

                                match request.launch with
                                | ShellLaunch.Unsandboxed ->
                                    return! startUnsandboxed (fst keepEnvironment) workdir request.command
                                | ShellLaunch.Sandboxed access ->
                                    return!
                                        ExecutionEnvironment.sandboxed
                                            backend
                                            access
                                            keepEnvironment
                                            workdir
                                            context.session
                                            (root, allowed)
                                            context.settings.effectiveExtraDirs
                                            request.command
                                        |> Result.map fromPlan
                            }
                }

            match started with
            | Error reason ->
                return
                    {
                        outcome = Outcome.Failed reason
                        facts = Some(TaskFacts.Shell(None, false))
                    }
            | Ok child ->
                let release =
                    lazy
                        (try
                            child.release ()
                            None
                         // boundary: Shell cleanup failures make the command outcome unknown.
                         with failure ->
                             Some failure.Message)

                try
                    let capture = ShellCapture(capturedCharacters, context.write)

                    let output = pump child.stdout capture.Add :> Task

                    Galatea.Sync.observeFault output

                    use timeout = new CancellationTokenSource()
                    request.timeoutMs |> Option.iter timeout.CancelAfter

                    use stopping =
                        CancellationTokenSource.CreateLinkedTokenSource(cancellation, timeout.Token)

                    let stopped =
                        TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                    use stopRegistration =
                        stopping.Token.Register(fun () ->
                            stopped.TrySetResult() |> ignore
                            child.stop ())

                    let! ending =
                        task {
                            try
                                match!
                                    ManagedProcess.waitWithOutput child.completion output stopped.Task child.stop
                                with
                                | Error reason -> return ShellEnd.ProcessFailed reason
                                | Ok code -> return ShellEnd.Exited code
                            with :? TimeoutException as failure ->
                                return ShellEnd.ProcessFailed failure.Message
                        }

                    timeout.CancelAfter Timeout.Infinite
                    cancellation.ThrowIfCancellationRequested()
                    let! captured = drain output

                    if output.IsCompleted && not output.IsCompletedSuccessfully then
                        do! output

                    stopRegistration.Dispose()

                    let ending =
                        match request.timeoutMs with
                        | Some milliseconds when
                            timeout.IsCancellationRequested && not cancellation.IsCancellationRequested
                            ->
                            ShellEnd.TimedOut milliseconds
                        | _ -> ending

                    let ending =
                        match ending, release.Value with
                        | ShellEnd.ProcessFailed _, _
                        | _, None -> ending
                        | _, Some reason -> ShellEnd.ProcessFailed reason

                    cancellation.ThrowIfCancellationRequested()

                    let facts =
                        match ending with
                        | ShellEnd.Exited code -> TaskFacts.Shell(Some code, false)
                        | ShellEnd.TimedOut _ -> TaskFacts.Shell(None, true)
                        | ShellEnd.ProcessFailed _ -> TaskFacts.Shell(None, false)

                    return
                        {
                            outcome = outcome capture.Text captured ending
                            facts = Some facts
                        }
                finally
                    release.Value |> ignore
        }

    let internal createWithPolicy offered sandbox environment allowUnsandboxed shellAccess : ToolAdapter =
        let sandboxDescription, properties =
            match shellAccess with
            | ShellAccess.ReviewWorktree
            | ShellAccess.ReadOnly -> "Run a shell command in a read-only, offline OS sandbox.", ""
            | ShellAccess.ChildWorkspace ->
                "Run an offline shell command with writes confined to this workdir and a private temporary directory.",
                ""
            | ShellAccess.Workspace _ ->
                "Run a shell command in the offline workspace write sandbox. Set network: true only when needed. Network access requires separate authorization.",
                ""","network":{"type":"boolean","description":"Enable network access while keeping the workspace write sandbox."}"""

        let description, properties =
            match shellAccess with
            | ShellAccess.Workspace _ when offered ->
                sandboxDescription
                + " Set unsandboxed: true with a justification when host access is required.",
                properties
                + ""","unsandboxed":{"type":"boolean","description":"Run directly as the host user outside the OS sandbox when host access is required. Requires a nonblank description and cannot be combined with network."}"""
            | _ -> sandboxDescription, properties

        {
            spec =
                {
                    name = "shell"
                    description =
                        description
                        + " stdout and stderr are combined. "
                        + "Input is closed. Use background: true to return a task handle immediately. In the final tool batch, commands still running after 3 seconds continue in the background. "
                        + "Read the task output file with `read` and use `task_stop` when offered to stop the task. "
                        + "Without `timeout_ms` the command runs until it ends or is stopped; "
                        + "with it, the process tree is terminated at the timeout."
                    schema =
                        """{"type":"object","properties":{"command":{"type":"string","description":"The command to run."},"timeout_ms":{"type":"integer","minimum":1,"description":"Optional hard timeout in milliseconds."},"description":{"type":"string","description":"What the command does, in a few words."},"background":{"type":"boolean","description":"Run in the background immediately and report completion as a notification."}"""
                        + properties
                        + """},"required":["command"],"additionalProperties":false}"""
                }
            source = ToolSource.Local "Galatea"
            effect = ToolEffect.IsolatedWrite
            requiresWorkspace = true
            inlineWait =
                fun arguments ->
                    match parse (allowUnsandboxed ()) shellAccess arguments with
                    | Ok request when request.background -> ToolInlineWait.Background
                    | _ -> ToolInlineWait.milliseconds 3000u
            target = fun _ arguments -> target (allowUnsandboxed ()) shellAccess arguments
            run =
                fun context arguments cancellation ->
                    match parse (allowUnsandboxed ()) shellAccess arguments with
                    | Error reason ->
                        Task.FromResult
                            {
                                outcome = Outcome.Failed reason
                                facts = Some(TaskFacts.Shell(None, false))
                            }
                    | Ok request ->
                        task {
                            try
                                return!
                                    execute
                                        sandbox
                                        allowUnsandboxed
                                        (environment context.settings)
                                        context
                                        request
                                        cancellation
                            // boundary: Shell process failures settle with unknown effects and no observed exit code.
                            with error ->
                                cancellation.ThrowIfCancellationRequested()

                                return
                                    {
                                        outcome = Outcome.Unknown error.Message
                                        facts = Some(TaskFacts.Shell(None, false))
                                    }
                        }
        }

    let create sandbox environment allowUnsandboxed shellAccess =
        createWithPolicy (allowUnsandboxed ()) sandbox environment allowUnsandboxed shellAccess

    let forSession sandbox environment allowUnsandboxed (caps: SessionCapabilities) =
        let access =
            match caps.workspace with
            | Workspace.Worktree(_, WorkspaceAccess.ReadOnly) -> ShellAccess.ReviewWorktree
            | _ when caps.mode = PermissionMode.Plan || not (Workspace.isWritable caps.workspace) ->
                ShellAccess.ReadOnly
            | Workspace.Worktree _ -> ShellAccess.ChildWorkspace
            | _ when caps.isChild -> ShellAccess.ChildWorkspace
            | _ -> ShellAccess.Workspace NetworkAccess.Offline

        createWithPolicy caps.allowUnsandboxed sandbox environment allowUnsandboxed access
