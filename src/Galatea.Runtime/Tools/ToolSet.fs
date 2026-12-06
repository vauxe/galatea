namespace Galatea.App.Tools

open System
open System.IO
open System.Runtime.ExceptionServices
open System.Threading
open System.Threading.Tasks
open Galatea.Agent
open Galatea.App.Common

/// Explicit inputs for the host's tool adapters.
[<NoEquality; NoComparison>]
type internal ToolSetOptions =
    {
        shell: Sandbox
        allowUnsandboxed: unit -> bool
        shellEnvironment: Settings -> Set<string> * Set<string>
        mcpEnvironment: Set<string> -> string -> bool
        /// The `read` adapter with the host's image support.
        fileRead: FileTracker -> ToolAdapter
        webRedirectDecision: Settings -> Uri -> Decision
        prepareImage: byte array -> Result<string * byte array, string>
        hooks: unit -> HooksConfiguration
        mcp: McpMountOptions list
        providerName: Settings -> string option
        profileNames: unit -> Result<string list, string>
        /// Directories whose subdirectories hold `SKILL.md` files.
        skillDirectories: string list
    }

/// The host's tool adapters and the owner of their live resources (MCP connections).
[<NoEquality; NoComparison>]
type internal ToolSet =
    {
        snapshot: unit -> ToolSnapshot
        getNotices: unit -> string list
        fileTracker: FileTracker
        reload:
            McpMountOptions list
                -> (ToolSpec list -> ToolSnapshot -> (unit -> unit) -> Task)
                -> CancellationToken
                -> Task<Result<string list, string>>
        refreshShell: (ToolSpec list -> ToolSnapshot -> (unit -> unit) -> Task) -> CancellationToken -> Task<unit>
        close: unit -> Task
    }

    member this.notices = this.getNotices ()

    interface IAsyncDisposable with
        member this.DisposeAsync() = ValueTask(this.close ())

module internal ToolSet =
    [<NoEquality; NoComparison>]
    type private Active =
        {
            build: bool -> ToolSnapshot
            allowUnsandboxed: bool
            snapshot: ToolSnapshot
            mounts: Map<McpMountOptions, McpToolAdapters.Mount>
            notices: string list
        }

    let private closeAll mounts =
        mounts
        |> List.map (fun (options: McpMountOptions, mount: McpToolAdapters.Mount) ->
            "MCP " + options.prefix, mount.close)
        |> ResourceCleanup.close ResourceCleanup.timeout

    let private close mounts =
        task {
            let! failures = closeAll mounts

            if not failures.IsEmpty then
                raise (IOException(String.concat "\n" failures))
        }
        :> Task

    let create (options: ToolSetOptions) (cancellation: CancellationToken) =
        let tracker = FileTracker()

        let readers = [ options.fileRead tracker ]

        let files = readers @ [ FileTools.edit tracker; FileTools.write tracker ]

        let pool = WebFetchTool.createPool ()

        let web =
            try
                WebFetchTool.createWith pool System.Net.Http.HttpClient.DefaultProxy options.webRedirectDecision
            with _ ->
                (pool :> IDisposable).Dispose()
                reraise ()

        let decorate (adapter: ToolAdapter) =
            { adapter with
                run =
                    fun context arguments cancellation ->
                        let active =
                            if context.isChild || context.settings.mode = PermissionMode.Plan then
                                adapter
                            else
                                HookRunner.decorate (options.hooks ()) adapter

                        active.run context arguments cancellation
            }

        let build skills external offered =
            {
                adapters = files @ [ web ] @ skills @ external |> List.map decorate
                shell =
                    Some(fun caps ->
                        ShellTool.forSession
                            options.shell
                            options.shellEnvironment
                            options.allowUnsandboxed
                            { caps with
                                allowUnsandboxed = offered && caps.allowUnsandboxed
                            }
                        |> decorate)
            }

        let validate next =
            (next.snapshot.adapters |> List.map (_.spec >> _.name))
            @ [ "shell" ]
            @ (Host.BuiltInTools |> List.map _.name)
            |> List.countBy id
            |> List.tryFind (fun (_, count) -> count > 1)
            |> function
                | Some(name, _) -> Error $"Two tools are named %s{name}."
                | None -> Ok next

        let mutable active =
            {
                build = build [] []
                allowUnsandboxed = false
                snapshot = ToolSnapshot.defaults []
                mounts = Map.empty
                notices = []
            }

        let read () = Volatile.Read(&active)
        let reloadGate = AsyncResourceGate(CancellationToken.None)

        let forceRetirement =
            TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

        let retiring = ResizeArray<Task<string list>>()

        let completedRetirements () =
            [
                for index in retiring.Count - 1 .. -1 .. 0 do
                    let retirement = retiring[index]

                    if retirement.IsCompleted then
                        retiring.RemoveAt index
                        yield! retirement.GetAwaiter().GetResult()
            ]

        let reload next (publish: ToolSpec list -> ToolSnapshot -> (unit -> unit) -> Task) cancellation =
            reloadGate.Run(
                cancellation,
                fun token ->
                    let previous = read ()
                    let opened = ResizeArray<McpMountOptions * McpToolAdapters.Mount>()

                    let rec mount mounts notices =
                        function
                        | [] -> Task.FromResult(Ok(mounts, List.rev notices))
                        | (optionsForMount: McpMountOptions) :: rest ->
                            task {
                                token.ThrowIfCancellationRequested()

                                match previous.mounts.TryFind optionsForMount with
                                | Some existing -> return! mount ((optionsForMount, existing) :: mounts) notices rest
                                | None ->
                                    match!
                                        McpToolAdapters.mount
                                            options.mcpEnvironment
                                            options.prepareImage
                                            optionsForMount
                                            token
                                    with
                                    | Ok mounted ->
                                        opened.Add(optionsForMount, mounted)
                                        return! mount ((optionsForMount, mounted) :: mounts) notices rest
                                    | Error reason when optionsForMount.required ->
                                        return Error $"Required MCP %s{optionsForMount.prefix}: %s{reason}"
                                    | Error reason ->
                                        return!
                                            mount mounts ($"MCP %s{optionsForMount.prefix}: %s{reason}" :: notices) rest
                            }

                    task {
                        let mutable committed = false

                        let prepare () =
                            task {
                                match! mount [] [] next with
                                | Error reason -> return Error reason
                                | Ok(mounts, mcpNotices) ->
                                    return
                                        SkillTool.withGuide
                                            options.providerName
                                            options.profileNames
                                            (mounts |> List.map (fst >> _.prefix))
                                            options.skillDirectories
                                        |> Result.bind (fun (skill, skillNotices) ->
                                            let rebuild =
                                                build [ skill ] (mounts |> List.rev |> List.collect (snd >> _.tools))

                                            let offered = options.allowUnsandboxed ()

                                            validate
                                                {
                                                    snapshot = rebuild offered
                                                    allowUnsandboxed = offered
                                                    build = rebuild
                                                    mounts = Map.ofList mounts
                                                    notices = skillNotices @ mcpNotices
                                                })
                            }

                        let! outcome =
                            task {
                                try
                                    match! prepare () with
                                    | Error reason -> return Error reason
                                    | Ok next ->
                                        token.ThrowIfCancellationRequested()

                                        let retired =
                                            previous.mounts
                                            |> Map.filter (fun options _ -> not (next.mounts.ContainsKey options))
                                            |> Map.toList

                                        let specs =
                                            retired |> List.collect (fun (_, mount) -> mount.tools |> List.map _.spec)

                                        let drained =
                                            publish specs next.snapshot (fun () ->
                                                Volatile.Write(&active, next)
                                                committed <- true)

                                        if not retired.IsEmpty then
                                            retiring.Add(
                                                task {
                                                    let! ready = Task.WhenAny(drained, forceRetirement.Task)
                                                    do! ready
                                                    return! closeAll retired
                                                }
                                            )

                                        return Ok(next.notices @ completedRetirements ())
                                // boundary: A failed attempt owns the new mounts until it publishes the snapshot.
                                with failure ->
                                    if not committed then
                                        try
                                            do! close (List.ofSeq opened)
                                        // boundary: Keep the reload failure when newly opened mounts also fail to close.
                                        with cleanup ->
                                            failure.Data["Tool reload cleanup"] <- cleanup

                                    ExceptionDispatchInfo.Throw failure
                                    return raise failure
                            }

                        if Result.isError outcome then
                            let! failures = closeAll (List.ofSeq opened)

                            return
                                outcome
                                |> Result.mapError (fun reason -> String.concat "\n" (reason :: failures))
                        else
                            return outcome
                    }
            )

        let refreshShell (publish: ToolSpec list -> ToolSnapshot -> (unit -> unit) -> Task) cancellation =
            reloadGate.Run(
                cancellation,
                fun _ ->
                    task {
                        let previous = read ()
                        let offered = options.allowUnsandboxed ()

                        if offered <> previous.allowUnsandboxed then
                            let next =
                                { previous with
                                    snapshot = previous.build offered
                                    allowUnsandboxed = offered
                                }

                            do! publish [] next.snapshot (fun () -> Volatile.Write(&active, next))
                    }
            )

        let closing =
            lazy
                (task {
                    use _pool = pool
                    do! reloadGate.Close()
                    let current = closeAll (Map.toList (read ()).mounts)

                    let! retired =
                        task {
                            let joined = Task.WhenAll retiring

                            try
                                return! joined.WaitAsync ResourceCleanup.timeout
                            with :? TimeoutException ->
                                forceRetirement.TrySetResult() |> ignore
                                return! joined
                        }

                    let! current = current
                    let failures = current @ (retired |> Array.toList |> List.concat)

                    if not failures.IsEmpty then
                        raise (IOException(String.concat "\n" failures))
                }
                :> Task)

        task {
            try
                match!
                    reload
                        options.mcp
                        (fun _ _ publish ->
                            publish ()
                            Task.CompletedTask)
                        cancellation
                with
                | Error reason ->
                    do! closing.Value
                    return Error reason
                | Ok _ ->
                    return
                        Ok
                            {
                                snapshot = fun () -> (read ()).snapshot
                                getNotices = fun () -> (read ()).notices
                                fileTracker = tracker
                                reload = reload
                                refreshShell = refreshShell
                                close = fun () -> closing.Value
                            }
            // boundary: Initialization may fail before the caller receives the resource owner.
            with failure ->
                try
                    do! closing.Value
                // boundary: Preserve the startup failure and retain the cleanup failure for diagnostics.
                with cleanup ->
                    if not (Object.ReferenceEquals(failure, cleanup)) then
                        failure.Data["Tool startup cleanup"] <- cleanup

                ExceptionDispatchInfo.Throw failure
                return raise failure
        }
