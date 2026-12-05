namespace Galatea.Agent

open System
open System.Collections.Generic
open System.Threading
open System.Threading.Tasks

type internal HostControlPorts =
    {
        config: HostConfig
        worktrees: HostWorktrees
        store: Store
        runtime: HostRuntime
        shutdown: CancellationTokenSource
        publishTask: TaskId -> unit
        cacheInstructions: Session -> InstructionSnapshot -> unit
        forgetInstructions: SessionId -> unit
        requireOpen: SessionId -> Result<Session, string>
        wake: SessionId -> unit
        startInput: StoredMessage -> unit
        syncTools: SessionId -> (Set<string> -> Set<string>) -> bool
        isStepping: SessionId -> bool
        clearClosed: SessionId list -> unit
        subtree: Session -> Session list
        openOrActive: Session -> bool
        sealStopped: SessionId -> Task<Result<WorktreeRecord option, string>>
        stopClosed: SessionId -> unit
        waitForIdle: TimeSpan -> (unit -> Task array) -> Task<bool>
        cancel: CancellationTokenSource -> unit
        stopTask: TaskId -> unit
        interruptSuspended: SessionId -> (unit -> unit) list option
        isOpen: SessionId -> bool
        onBranch: SessionId -> MessageId -> bool
        prepareStopTask: TaskRecord -> bool -> (unit -> unit)
        clearContext: SessionId -> unit
    }

type internal HostControl(ports: HostControlPorts) =
    let now () = ports.config.clock ()
    let publish event = ports.config.publish event

    let deleting = HashSet<SessionId>()
    let pendingDeletes = HashSet<Task>()

    let refreshBinding id (previous: Settings) (next: Settings) =
        if next <> previous then
            ports.runtime.Update(HostState.invalidateReportedInput id)

        if
            next.workspace <> previous.workspace
            || next.rawPrompt <> previous.rawPrompt
            || next.profile <> previous.profile
            || next.tools <> previous.tools
            || next.mode <> previous.mode
            || next.instructions <> previous.instructions
        then
            ports.forgetInstructions id

    let startClientTurn id (stored: StoredMessage) =
        ports.runtime.AddClientTurn(
            id,
            {
                receipt = stored.message.id
                interrupt = None
            }
        )

        ports.runtime.Update(HostState.resetStopBlocks id)
        ports.startInput stored

    member _.CreateSession
        (
            settings: Settings,
            ?title: string,
            ?id: SessionId,
            ?selector: string,
            ?preparedInstructionLength: int,
            ?budget: int64,
            ?activatedTools: Set<string>
        ) =
        ports.runtime.Admit(fun () ->
            ports.store.CreateSession(
                settings,
                None,
                title,
                now (),
                ?id = id,
                ?selector = selector,
                ?budget = budget,
                ?activatedTools = activatedTools
            )
            |> Result.map (fun current ->
                preparedInstructionLength
                |> Option.iter (InstructionSnapshot.PreparedLength >> ports.cacheInstructions current)

                current))

    member _.CreateRootInput
        (settings, id, selector, title, budget, stage: SessionStaging, source, parts, client, requireIdle, length)
        =
        stage.Flush()

        ports.runtime.Admit(fun () ->
            let attached = requireIdle && source = Source.User

            ports.store.CreateRootInput(
                settings,
                id,
                selector,
                title,
                budget,
                now (),
                stage,
                MessageBody.Input(source, parts),
                client,
                attached
            )
            |> Result.map (fun (session, stored) ->
                ports.cacheInstructions session (InstructionSnapshot.PreparedLength length)

                if attached then
                    startClientTurn id stored
                elif source = Source.User then
                    ports.wake id

                stored))

    member _.CreateRootFork(settings, id, selector, title, activated, source, messages, length) =
        use stage = ports.store.StageSession()
        stage.CopyForkFiles(ports.store.SessionDirectory source, messages)

        ports.runtime.Admit(fun () ->
            ports.store.CreateRootFork(settings, id, selector, title, activated, now (), stage, messages)
            |> Result.map (fun session ->
                ports.cacheInstructions session (InstructionSnapshot.PreparedLength length)
                session))

    member private _.PrivateSession(id) =
        if (ports.store.GroupOf id).IsSome then
            Error "This Session belongs to a Group; post in the Group instead."
        else
            Ok()

    member this.Send(id, parts: Part list, ?client: ClientRequest) =
        ports.runtime.Admit(fun () ->
            this.PrivateSession id
            |> Result.bind (fun () -> ports.requireOpen id)
            |> Result.bind (fun _ ->
                ports.store.Queue(id, MessageBody.Input(Source.User, parts), now (), ?client = client))
            |> Result.map (fun stored ->
                if stored.queued then
                    if not (ports.runtime.HasClientTurn id) then
                        ports.runtime.Update(HostState.resetStopBlocks id)

                    ports.wake id

                stored))

    member this.SendWhenIdle(id, source, parts, client, binding, budget) =
        ports.runtime.Admit(fun () ->
            let busy =
                ports.shutdown.IsCancellationRequested
                || ports.isStepping id
                || ports.runtime.HasSuspendedTurn id
                || ports.runtime.HasStepPublication id
                || ports.runtime.HasClientTurn id

            this.PrivateSession id
            |> Result.bind (fun _ ->
                ports.store.QueueWhenIdle(id, MessageBody.Input(source, parts), now (), client, binding, budget, busy))
            |> Result.map (fun (stored, admitted) ->
                admitted
                |> Option.iter (fun (previous, next) ->
                    refreshBinding id previous.settings next

                    if budget.IsSome then
                        ports.runtime.BudgetChanged previous.root

                    match source with
                    | Source.System _ -> ()
                    | Source.User -> startClientTurn id stored
                    | _ ->
                        ports.runtime.Update(HostState.resetStopBlocks id)
                        ports.wake id)

                stored))

    member this.SendContext(id, source: Source, parts: Part list, ?client: ClientRequest) =
        ports.runtime.Admit(fun () ->
            this.PrivateSession id
            |> Result.bind (fun () -> ports.requireOpen id)
            |> Result.bind (fun _ -> ports.store.Queue(id, MessageBody.Input(source, parts), now (), ?client = client)))

    member _.Interrupt(id: SessionId, receipt: MessageId option) =
        ports.runtime.AdmitLifecycle(
            (),
            fun () ->
                let pending =
                    ports.runtime.Run(fun () ->
                        ports.runtime.BeginInterrupt(id, receipt)
                        |> Option.map (fun token -> token, ports.interruptSuspended id))

                match pending with
                | Some(_, Some stops) ->
                    stops |> List.iter (fun stop -> stop ())
                    ports.wake id
                | Some(token, None) -> token |> Option.iter ports.cancel
                | None -> ()
        )

    /// Swaps the catalog and returns a drain for work that still owns retired adapters.
    member _.ReplaceToolSnapshot(retired: ToolSpec list, replace: unit -> unit) =
        let isRetired spec =
            retired |> List.exists (fun previous -> obj.ReferenceEquals(previous, spec))

        let draining () =
            ports.runtime.Run(fun () ->
                if ports.runtime.Stopped then
                    [||]
                else
                    [|
                        for adapters, completion in ports.runtime.ToolStepValues() do
                            if adapters |> Map.exists (fun _ adapter -> isRetired adapter.spec) then
                                yield completion.Task :> Task

                        for turn in ports.runtime.SuspendedTurnValues() do
                            if
                                turn.replies
                                |> List.exists (function
                                    | _, CallReply.Waiting(_, _, Some adapter) -> isRetired adapter.spec
                                    | _ -> false)
                            then
                                yield turn.settled.Task :> Task

                        for spec, completion in ports.runtime.AdapterTaskValues() do
                            if isRetired spec && not completion.IsCompleted then
                                yield completion
                    |])

        ports.runtime.RequireAdmission replace

        task {
            let mutable active = draining ()

            // A step can transfer an adapter to a suspended turn or background task while it drains.
            while active.Length > 0 do
                do! Task.WhenAll active
                active <- draining ()
        }
        :> Task

    /// Synchronizes selected tools and invalidates the Session's instructions at the next safe point.
    member _.SyncTools(id: SessionId, change: Set<string> -> Set<string>) =
        ports.runtime.Admit(
            false,
            fun () ->
                if ports.runtime.HasToolStep id && ports.isOpen id then
                    match ports.runtime.FindToolChange id with
                    | true, prior -> ports.runtime.SetToolChange id (prior >> change)
                    | _ -> ports.runtime.AddToolChange(id, change)

                    true
                else
                    ports.syncTools id change
        )

    member _.Bind(id: SessionId, change: Settings -> Result<Settings, string>) =
        ports.runtime.AdmitLifecycle(fun () ->
            ports.runtime.Run(fun () ->
                ports.requireOpen id
                |> Result.bind (fun current ->
                    change current.settings
                    |> Result.bind (fun next ->
                        let directoryChanged = next.workspace <> current.settings.workspace
                        let modeChanged = next.mode <> current.settings.mode

                        let enteringPlan = modeChanged && next.mode = PermissionMode.Plan

                        if enteringPlan && (ports.isStepping id || ports.runtime.HasSuspendedTurn id) then
                            Error "Stop the current turn before entering Plan mode."
                        elif directoryChanged && ports.runtime.HasSuspendedTurn id then
                            Error "Finish the waiting turn before changing the working directory."
                        else
                            ports.store.Bind(id, fun _ -> next)
                            |> Result.map (fun () -> refreshBinding id current.settings next)))))

    member _.Answer(id: TaskId, allow: bool, ?beforeApprove: unit -> Result<unit, string>) =
        let answer =
            ports.runtime.AdmitLifecycle(fun () ->
                let prompt =
                    ports.runtime.Run(fun () ->
                        match ports.store.Task id with
                        | Some({
                                   state = TaskState.WaitingForPermission directory
                               } as task) ->
                            ports.requireOpen task.session
                            |> Result.bind (fun current ->
                                if allow && current.settings.directory <> directory then
                                    Error "The working directory changed after this permission prompt opened."
                                elif allow && not (ports.onBranch task.session task.turn) then
                                    Error "The calling turn is no longer active."
                                else
                                    Ok task)
                        | _ -> Error "No permission prompt is open for that task.")

                prompt
                |> Result.bind (fun task ->
                    let persisted =
                        if allow then
                            beforeApprove
                            |> Option.map (fun persist -> persist ())
                            |> Option.defaultValue (Ok())
                        else
                            Ok()

                    persisted
                    |> Result.map (fun () ->
                        ports.runtime.Run(fun () ->
                            let next =
                                if allow then
                                    TaskState.Approved
                                else
                                    TaskState.Done(Outcome.Denied "The user denied this call.")

                            ports.store.SetTaskState(id, next, now ()) |> ignore

                            let announced =
                                TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                            ports.runtime.AddPromptNotification(id, announced)
                            task, announced))))

        answer
        |> Result.map (fun (task, announced) ->
            try
                ports.publishTask id
            finally
                ports.runtime.Run(fun () ->
                    ports.runtime.RemovePromptNotification id |> ignore

                    try
                        ports.wake task.session
                    finally
                        announced.SetResult()))

    /// Answers an open `ask_user` question and wakes its issuing turn.
    member _.Respond(id: TaskId, text: string) =
        let outcome = Outcome.Returned [ Part.Text("The user answered: " + text) ]

        ports.runtime.Admit(fun () ->
            match ports.store.Task id with
            | Some({ state = TaskState.WaitingForAnswer } as task) ->
                ports.requireOpen task.session
                |> Result.map (fun _ ->
                    ports.store.SetTaskState(id, TaskState.Done outcome, now ()) |> ignore
                    ports.runtime.Update(HostState.recordToolOutcome task.session outcome)
                    task)
            | _ -> Error "No question is open for that task.")
        |> Result.map (fun task ->
            ports.publishTask id
            ports.wake task.session)

    member _.StopTask(id: TaskId) =
        ports.runtime.AdmitLifecycle((), fun () -> ports.stopTask id)

    member _.Close(id: SessionId, ?condition: Session -> bool, ?seal) =
        ports.runtime.AdmitLifecycle(
            [],
            fun () ->
                let seals, notices, groups =
                    ports.runtime.Run(fun () ->
                        match ports.store.Session id with
                        | Some current when defaultArg condition (fun _ -> true) current ->
                            let active = ports.subtree current |> List.filter ports.openOrActive
                            let closed = active |> List.filter (fun child -> not child.closed) |> List.map _.id

                            let notices =
                                if closed.IsEmpty then
                                    []
                                else
                                    ports.store.CloseSessions(closed, now ())

                            let seal = defaultArg seal ports.sealStopped
                            let seals = active |> List.map (fun s -> s.id, seal s.id)
                            ports.clearClosed closed
                            seals, notices, closed |> List.choose ports.store.GroupOf |> List.distinct
                        | _ -> [], [], [])

                notices |> List.iter (Event.GroupMessage >> publish)
                groups |> List.iter (fun group -> publish (Event.GroupUpdated(group, [])))
                seals |> List.iter (fst >> ports.stopClosed)
                seals
        )

    member _.PendingDeletes() =
        ports.runtime.Run(fun () -> Seq.toArray pendingDeletes)

    member this.Delete
        (
            id: SessionId,
            force: bool,
            ?finalizeDeletion:
                SessionId list
                    -> (unit -> Result<SessionId list, DeleteSessionError>)
                    -> Task<Result<SessionId list, DeleteSessionError>>
        ) : Task<Result<SessionId list, DeleteSessionError>> =
        let stopping =
            ports.runtime.AdmitLifecycle(
                Error DeleteSessionError.Stopping,
                fun () ->
                    let target =
                        ports.runtime.Run(fun () -> ports.store.Session id |> Option.map ports.subtree)

                    match target with
                    | None -> Error DeleteSessionError.NotFound
                    | Some sessions when sessions |> List.exists (fun session -> deleting.Contains session.id) ->
                        Error DeleteSessionError.Stopping
                    | Some sessions when not force && List.exists ports.openOrActive sessions ->
                        Error DeleteSessionError.ActiveSubtree
                    | Some sessions ->
                        ports.worktrees.CheckDeleteBorrowers sessions
                        |> Result.mapError DeleteSessionError.StorageFailure
                        |> Result.map (fun () ->
                            let ids =
                                if force then
                                    this.Close id |> ignore
                                    // Closing can capture a child created after the initial subtree read.
                                    id :: (ports.store.Descendants id |> List.map _.id)
                                else
                                    sessions |> List.map _.id

                            for session in ids do
                                deleting.Add session |> ignore

                            let finished =
                                TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                            ports.runtime.Run(fun () -> pendingDeletes.Add finished.Task |> ignore)
                            ids, finished)
            )

        task {
            match stopping with
            | Error refusal -> return Error refusal
            | Ok(ids, finished) ->
                let pending () = ports.runtime.PendingWorkSnapshot ids

                try
                    do! Task.Yield()
                    let! idle = ports.waitForIdle (TimeSpan.FromSeconds 5.) pending

                    if not idle then
                        return Error DeleteSessionError.Stopping
                    else
                        let marked = Set.ofList ids

                        let checkIdle () =
                            match ports.store.Session id with
                            | None -> Error DeleteSessionError.NotFound
                            | Some current when
                                ports.subtree current
                                |> List.exists (fun child ->
                                    not (marked.Contains child.id)
                                    || ports.openOrActive child
                                    || ports.runtime.HasPendingWork(child.id))
                                ->
                                Error DeleteSessionError.Stopping
                            | Some _ -> Ok()

                        let finalize action =
                            ports.runtime.AdmitLifecycle(
                                Error DeleteSessionError.Stopping,
                                fun () -> ports.runtime.Run(fun () -> checkIdle () |> Result.map action)
                            )

                        match finalize (fun () -> ports.store.OwnedWorktrees ids) with
                        | Error refusal -> return Error refusal
                        | Ok trees ->
                            match! ports.worktrees.ReclaimForDelete(trees, marked) with
                            | Error reason -> return Error(DeleteSessionError.StorageFailure reason)
                            | Ok reclaimed ->
                                let remove () =
                                    finalize (fun () -> ())
                                    |> Result.bind (fun () ->
                                        ports.store.DeleteDirectories ids
                                        |> Result.mapError (fun failure ->
                                            DeleteSessionError.StorageFailure failure.Message))
                                    |> Result.bind (fun () ->
                                        finalize (fun () ->
                                            let deleted = ports.store.DeleteRows(id, reclaimed = reclaimed)
                                            ports.clearClosed deleted
                                            deleted))

                                return!
                                    defaultArg finalizeDeletion (fun _ remove -> Task.FromResult(remove ())) ids remove
                finally
                    ports.runtime.Close(fun () ->
                        for session in ids do
                            deleting.Remove session |> ignore

                        ports.runtime.Run(fun () ->
                            pendingDeletes.Remove finished.Task |> ignore
                            finished.SetResult()))
        }

    member _.Rewind(id: SessionId, head: MessageId option, ?expectedHead: MessageId option) =
        ports.runtime.AdmitLifecycle(fun () ->
            ports.runtime.Run(fun () ->
                ports.requireOpen id
                |> Result.bind (fun session ->
                    if ports.isStepping id || ports.runtime.HasSuspendedTurn id then
                        Error "Stop the Session before rewinding it."
                    elif expectedHead |> Option.exists ((<>) session.head) then
                        Error "The active conversation changed. Open rewind again."
                    else
                        ports.store.RewindInputs(id, head)
                        |> Result.map (fun (branch, detached) ->
                            let kept = Set.ofList branch

                            let abandonedChildren =
                                ports.store.DirectChildren id
                                |> List.filter (fun child ->
                                    match child.lineage with
                                    | SessionLineage.Child(_, turn) ->
                                        not (kept.Contains turn)
                                        || (ports.store.AgentInputs child.id
                                            |> List.exists (fun (_, origin) ->
                                                origin |> Option.exists (kept.Contains >> not)))
                                    | SessionLineage.Root _ -> false)

                            let closed =
                                abandonedChildren
                                |> List.filter (fun child -> not child.closed)
                                |> List.map _.id

                            let notices =
                                ports.store.CloseSessions(
                                    closed,
                                    now (),
                                    rewind = (id, head, detached, abandonedChildren |> List.map _.id)
                                )

                            closed |> List.iter (ports.sealStopped >> ignore)
                            ports.clearContext id
                            ports.runtime.Update(HostState.resetSessionMetrics id)
                            ports.config.onSessionCleared id
                            ports.clearClosed closed

                            let stops =
                                ports.store.UnfinishedTasks id
                                |> List.filter (fun task -> not (kept.Contains task.turn))
                                |> List.map (fun task -> ports.prepareStopTask task false)

                            closed, stops, notices, ports.store.GroupOf id)))
            |> Result.map (fun (closed, stops, notices, group) ->
                notices |> List.iter (Event.GroupMessage >> publish)
                group |> Option.iter (fun id -> publish (Event.GroupUpdated(id, [])))

                for stop in stops do
                    stop ()

                closed |> List.iter ports.stopClosed
                ports.store.TryMarkClean(id, Recovery.plan)
                publish (Event.SessionChanged id)))
