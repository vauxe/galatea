namespace Galatea.Agent

open System
open System.Collections.Generic
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks

type internal HostBuiltInsPorts =
    { store: Store
      config: HostConfig
      runtime: HostRuntime
      catalog: ToolCatalog
      depth: Session -> int
      wake: SessionId -> unit
      stopSession: SessionId -> unit
      prepareStopTask: TaskRecord -> bool -> (unit -> unit)
      belongsTo: SessionId -> Session -> bool
      onBranch: SessionId -> MessageId -> bool
      isOpen: SessionId -> bool }

module internal HostBuiltIns =
    let todo arguments =
        let parseItem (item: JsonElement) =
            if item.ValueKind <> JsonValueKind.Object then
                None
            else
                let fields = item.EnumerateObject() |> Seq.truncate 3 |> List.ofSeq

                match fields with
                | [ _; _ ] ->
                    match
                        ToolArguments.text item "title",
                        ToolArguments.text item "status" |> Option.bind TodoStatus.parse
                    with
                    | Some title, Some status when
                        not (String.IsNullOrWhiteSpace title)
                        && Encoding.UTF8.GetByteCount title <= 200
                        && not (title |> Seq.exists (fun c -> Char.IsControl c || c = '\u2028' || c = '\u2029'))
                        ->
                        Some { title = title; status = status }
                    | _ -> None
                | _ -> None

        let parse (root: JsonElement) =
            match root.EnumerateObject() |> Seq.truncate 2 |> List.ofSeq with
            | [ field ] when field.NameEquals "items" && field.Value.ValueKind = JsonValueKind.Array ->
                let items = field.Value

                if items.GetArrayLength() > 12 then
                    Error "todo accepts at most 12 items."
                else
                    let parsed = items.EnumerateArray() |> Seq.choose parseItem |> List.ofSeq

                    if parsed.Length = items.GetArrayLength() then
                        Ok parsed
                    else
                        Error
                            "Each todo item requires only a nonblank single-line title of at most 200 UTF-8 bytes and a valid status."
            | _ -> Error "todo requires a single 'items' array."

        match ToolArguments.parse BuiltInTool.Todo parse arguments with
        | Ok items -> Outcome.Returned [ Part.TodoList items ]
        | Error reason -> Outcome.Failed reason

    let private rootBudgetSpent (ports: HostBuiltInsPorts) (current: Session) =
        ports.store.Session current.root |> Option.exists Loop.budgetSpent

    let private runAgent (ports: HostBuiltInsPorts) (current: Session) origin arguments =
        fun (cancellation: CancellationToken) ->
            task {
                let childSettings =
                    HostTools.agentArguments arguments
                    |> Result.bind (fun (prompt, selected, workdir) ->
                        let writable = workdir.IsSome

                        let directory =
                            match workdir with
                            | None -> Ok current.settings.directory
                            | Some _ when current.settings.mode = PermissionMode.Plan ->
                                Error "Plan mode is read-only and cannot spawn writable child Sessions."
                            | Some _ when current.parent.IsSome && not current.workspaceWrite ->
                                Error "A read-only child Session cannot delegate workspace writes."
                            | Some path -> ports.config.childDirectory current.settings.directory path

                        directory
                        |> Result.map (fun directory ->
                            let adapters = ports.catalog.ChildAdapters writable
                            let available = Set.union HostTools.builtInNames (adapters |> Map.keys |> Set.ofSeq)

                            let available =
                                if ports.depth current + 1 >= ports.config.maxDepth then
                                    available |> Set.remove BuiltInTool.Agent |> Set.remove BuiltInTool.AgentSend
                                else
                                    available

                            let inherited = Set.intersect current.settings.tools available

                            let tools =
                                selected
                                |> Option.map (Set.intersect inherited)
                                |> Option.defaultValue inherited

                            prompt,
                            { current.settings with
                                directory = directory
                                tools = tools },
                            writable))

                match childSettings with
                | Error reason -> return Outcome.Failed reason
                | Ok(prompt, settings, writable) ->
                    let started =
                        ports.runtime.Run(fun () ->
                            cancellation.ThrowIfCancellationRequested()

                            if not (ports.isOpen current.id) then
                                Error "The Session is closed."
                            elif rootBudgetSpent ports current then
                                Error "The Session budget is spent."
                            elif not (ports.store.IsOnBranch(current.id, origin)) then
                                Error "The calling turn is no longer active."
                            elif
                                writable
                                && (ports.store.Session current.id).Value.settings.mode = PermissionMode.Plan
                            then
                                Error "Plan mode is read-only and cannot spawn writable child Sessions."
                            elif
                                writable
                                && (ports.store.Session current.id).Value.settings.directory
                                   <> current.settings.directory
                            then
                                Error "The parent working directory changed before delegation."
                            else
                                ports.store.CreateAgentSession(
                                    settings,
                                    current.id,
                                    origin,
                                    prompt,
                                    ports.config.clock (),
                                    writable
                                )
                                |> Result.map (fun child ->
                                    let waiter =
                                        TaskCompletionSource<Outcome>(
                                            TaskCreationOptions.RunContinuationsAsynchronously
                                        )

                                    ports.runtime.ChildWaiters[child.id] <- waiter
                                    ports.wake child.id
                                    child, waiter))

                    match started with
                    | Error message -> return Outcome.Failed message
                    | Ok(child, waiter) ->
                        try
                            use _ = cancellation.Register(fun () -> ports.stopSession child.id)
                            let! outcome = waiter.Task.WaitAsync cancellation
                            let (SessionId childId) = child.id

                            return
                                match outcome with
                                | Outcome.Returned parts ->
                                    Outcome.Returned(Part.Text $"Child Session %s{childId}:\n" :: parts)
                                | other -> other
                        finally
                            ports.runtime.Run(fun () -> ports.runtime.ChildWaiters.Remove child.id |> ignore)
            }

    let private sendToAgent (ports: HostBuiltInsPorts) (current: Session) origin arguments =
        fun (cancellation: CancellationToken) ->
            let parse root =
                ToolArguments.requiredText BuiltInTool.AgentSend root "session"
                |> Result.bind (fun target ->
                    ToolArguments.requiredText BuiltInTool.AgentSend root "message"
                    |> Result.map (fun message -> SessionId target, message))

            match ToolArguments.parse BuiltInTool.AgentSend parse arguments with
            | Error reason -> Task.FromResult(Outcome.Failed reason)
            | Ok(target, message) ->
                ports.runtime.Run(fun () ->
                    cancellation.ThrowIfCancellationRequested()

                    match ports.store.Session target with
                    | Some child when
                        child.parent = Some current.id
                        && child.workspaceWrite
                        && (ports.store.Session current.id
                            |> Option.exists (fun parent -> parent.settings.mode = PermissionMode.Plan))
                        ->
                        Outcome.Failed "Plan mode cannot send work to a writable child Session."
                    | Some child when child.parent = Some current.id && rootBudgetSpent ports current ->
                        Outcome.Failed "The Session budget is spent."
                    | Some child when
                        child.parent = Some current.id
                        && not child.closed
                        && ports.onBranch current.id origin
                        ->
                        ports.store.QueueFromAgent(child.id, origin, current.id, message, ports.config.clock ())
                        |> ignore

                        ports.wake child.id
                        Outcome.Returned [ Part.Text "Sent." ]
                    | _ -> Outcome.Failed "No open child Session has that ID.")
                |> Task.FromResult

    let private stopFromTool (ports: HostBuiltInsPorts) (current: Session) arguments =
        fun _ ->
            match
                ToolArguments.parse
                    BuiltInTool.TaskStop
                    (fun root -> ToolArguments.requiredText BuiltInTool.TaskStop root "task")
                    arguments
            with
            | Error reason -> Task.FromResult(Outcome.Failed reason)
            | Ok target ->
                let stop =
                    ports.runtime.Close(fun () ->
                        ports.runtime.Run(fun () ->
                            ports.store.Task(TaskId target)
                            |> Option.filter (fun task ->
                                ports.store.Session task.session
                                |> Option.exists (fun owner -> not owner.closed && ports.belongsTo current.id owner))
                            |> Option.map (fun task -> ports.prepareStopTask task true)))

                match stop with
                | Some stop ->
                    stop ()
                    Task.FromResult(Outcome.Returned [ Part.Text "Stop requested." ])
                | None ->
                    Task.FromResult(Outcome.Failed "No task with that ID belongs to this Session or its descendants.")

    let runTool
        (ports: HostBuiltInsPorts)
        (current: Session)
        origin
        (task: TaskRecord)
        adapter
        reviewedTarget
        yieldTurn
        : (string -> unit) -> CancellationToken -> Task<Outcome> =
        match task.name with
        | BuiltInTool.Agent -> fun _ -> runAgent ports current origin task.arguments
        | BuiltInTool.AgentSend -> fun _ -> sendToAgent ports current origin task.arguments
        | BuiltInTool.TaskStop -> fun _ -> stopFromTool ports current task.arguments
        | BuiltInTool.SessionQuery ->
            fun _ cancellation ->
                Task.FromResult(HostHistory.run ports.store ports.config current task.arguments cancellation)
        | _ ->
            match adapter with
            | None -> fun _ _ -> Task.FromResult(Outcome.Failed "This tool is no longer available.")
            | Some adapter ->
                fun write cancellation ->
                    let commitObservation commit =
                        ports.runtime.Run(fun () ->
                            if ports.onBranch current.id origin then
                                commit ())

                    let context =
                        HostTools.context
                            current
                            task
                            (ports.store.SessionDirectory current.id)
                            write
                            commitObservation
                            (match reviewedTarget with
                             | Target.Path path -> Some path
                             | _ -> None)
                            yieldTurn

                    if HostTools.hostScopeDisabled ports.config reviewedTarget then
                        Task.FromResult(Outcome.Denied HostTools.hostScopeDisabledReason)
                    else
                        adapter.run context task.arguments cancellation
