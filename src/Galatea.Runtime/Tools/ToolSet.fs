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
        directory: string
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
        loadedMcp: unit -> McpMountOptions list
        reload: Host -> McpMountOptions list -> CancellationToken -> Task<Result<string list * SessionId list, string>>
        close: unit -> Task
    }

    member this.notices = this.getNotices ()

    interface IAsyncDisposable with
        member this.DisposeAsync() = ValueTask(this.close ())

module internal ToolSet =
    [<NoEquality; NoComparison>]
    type private Active =
        {
            snapshot: ToolSnapshot
            mounts: Map<McpMountOptions, McpToolAdapters.Mount>
            notices: string list
        }

    let catalog (adapters: ToolAdapter list) =
        [
            for adapter in adapters do
                adapter.spec.name, (adapter.spec, adapter.source.Label)
            for spec in Host.BuiltInTools do
                spec.name, (spec, "Galatea")
        ]
        |> Map.ofList

    let rootAdapters directory allowUnsandboxed (snapshot: ToolSnapshot) =
        let caps =
            {
                isChild = false
                mode = PermissionMode.Ask
                workspace = Workspace.Dir(directory, WorkspaceAccess.ReadWrite)
                allowUnsandboxed = allowUnsandboxed
            }

        ToolCatalog.SelectAdapters(snapshot, caps)

    let rootCatalog directory allowUnsandboxed snapshot =
        rootAdapters directory allowUnsandboxed snapshot
        |> Map.values
        |> Seq.toList
        |> catalog

    let rootNames catalog =
        (catalog |> Map.keys |> Set.ofSeq).Remove "tool_search"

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

        let build skills external =
            {
                adapters = files @ [ web ] @ skills @ external |> List.map decorate
                shell =
                    Some(fun caps ->
                        ShellTool.forSession options.shell options.shellEnvironment options.allowUnsandboxed caps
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
                snapshot = ToolSnapshot.defaults []
                mounts = Map.empty
                notices = []
            }

        let read () = Volatile.Read(&active)
        let reloadGate = AsyncResourceGate(cancellation)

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

        let reload host next cancellation =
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
                                            validate
                                                {
                                                    snapshot =
                                                        build
                                                            [ skill ]
                                                            (mounts |> List.rev |> List.collect (snd >> _.tools))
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

                                        let replace () =
                                            Volatile.Write(&active, next)
                                            committed <- true

                                        let drained, updated =
                                            match host with
                                            | Some(host: Host) ->
                                                let names snapshot =
                                                    rootCatalog options.directory false snapshot |> rootNames

                                                let prior = names previous.snapshot
                                                let current = names next.snapshot
                                                let removed = Set.difference prior current
                                                let added = Set.difference current prior

                                                let select selected =
                                                    let kept = Set.difference selected removed

                                                    if Set.isSubset prior selected then
                                                        Set.union kept added
                                                    else
                                                        kept

                                                host.ReplaceToolSnapshot(
                                                    specs,
                                                    fun () ->
                                                        replace ()

                                                        try
                                                            Ok(host.SyncRootTools select)
                                                        // boundary: Retire the previous mounts before propagating a post-swap storage failure.
                                                        with failure ->
                                                            Error(ExceptionDispatchInfo.Capture failure)
                                                )
                                            | None ->
                                                replace ()
                                                Task.CompletedTask, Ok []

                                        if not retired.IsEmpty then
                                            retiring.Add(
                                                task {
                                                    let! ready = Task.WhenAny(drained, forceRetirement.Task)
                                                    do! ready
                                                    return! closeAll retired
                                                }
                                            )

                                        match updated with
                                        | Ok sessions -> return Ok(next.notices @ completedRetirements (), sessions)
                                        | Error failure ->
                                            failure.Throw()
                                            return raise failure.SourceException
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
                match! reload None options.mcp cancellation with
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
                                loadedMcp = fun () -> (read ()).mounts |> Map.keys |> Seq.toList
                                reload = fun host -> reload (Some host)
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
