namespace Galatea.Agent

open System
open System.Collections.Generic
open System.Diagnostics
open System.Runtime.ExceptionServices
open System.Text.Json
open System.Threading
open System.Threading.Tasks

module J = JsonOutput

type private ChildAction =
    | Stop
    | Close
    | Bind of ModelBindingRequest
    | Apply of reclaim: bool

/// Owns Session scheduling, live resources, and publication boundaries over the persistent store.
type Host
    private (store: Store, configuration: HostConfig, shutdownDrainWait: TimeSpan, cancellation: CancellationToken) =
    let startedAt = configuration.clock ()

    let runtime =
        SessionCoordinator (function
            | Event.SessionCleared id -> configuration.onSessionCleared id
            | event -> configuration.publish event)

    let config =
        { configuration with
            publish = runtime.Publish
        }

    let shutdown, taskRunner =
        let shutdown = CancellationTokenSource.CreateLinkedTokenSource cancellation

        try
            shutdown, new HostTaskRunner(store, config, shutdown.Token, runtime.Owner)
        with _ ->
            shutdown.Dispose()
            runtime.Complete()
            reraise ()

    let worktrees = HostWorktrees(store, config, runtime)
    let catalog = ToolCatalog(config, worktrees.CanWrite)
    let classifier = config.classifier |> Option.map AutoClassifier.bounded

    let now () = config.clock ()
    let publish event = config.publish event

    let session id =
        store.Session id
        |> Option.defaultWith (fun () -> invalidArg (nameof id) "The Session does not exist.")

    let isOpen id =
        store.Session id |> Option.exists (fun current -> not current.closed)

    let append id body =
        runtime.Run(fun () ->
            if isOpen id then
                Some(store.Append(id, body, now ()))
            else
                None)
        |> Option.map (fun message ->
            publish (Event.MessageAppended message)
            message)

    let budgetSpent (current: Session) =
        Loop.budgetSpent current
        || (current.root <> current.id
            && store.Session current.root |> Option.exists Loop.budgetSpent)

    let belongsTo id (current: Session) =
        current.id = id || current.parent = Some id

    let cancel (operation: OperationCancellation) = operation.Cancel() |> ignore

    let context = HostContext(store, config, runtime, catalog)

    let clearClosed ids =
        for id in ids do
            runtime.PreferOrdinary(id, false)
            runtime.ReleaseGroupTurn id |> ignore
            runtime.FinishSuspension id
            runtime.ClearSessionProgress id
            publish (Event.SessionCleared id)

    let isStepping id = runtime.IsStepping id

    let publishTask id =
        store.Task id |> Option.iter (Event.TaskChanged >> publish)

    let onBranch id origin =
        isOpen id && store.IsOnBranch(id, origin)

    let syncTools id change =
        match store.Session id with
        | Some current when not current.closed ->
            let tools = change current.settings.tools
            runtime.InvalidateBinding(id, refreshInstructions = true)

            if tools = current.settings.tools then
                true
            else
                store.Bind(id, fun settings -> { settings with tools = tools }) |> Result.isOk
        | _ -> false

    let subtree (current: Session) =
        if current.parent.IsSome then
            [ current ]
        else
            current :: store.DirectChildren current.id

    let openOrActive (current: Session) =
        not current.closed
        || isStepping current.id
        || not (store.UnfinishedTasks current.id).IsEmpty

    let requireOpen id =
        match store.Session id with
        | None -> Error "The Session does not exist."
        | Some current when current.closed -> Error "The Session is closed."
        | Some current -> Ok current

    let checkAttach edits action =
        if
            edits
            |> List.exists (function
                | GroupMemberEdit.Add(GroupMemberSession.Existing id, _, _) -> not (runtime.IsIdle id)
                | _ -> false)
        then
            Error "Attaching a Session requires an idle Root."
        else
            action ()


    let pendingWork () =
        runtime.Run(fun () ->
            if runtime.Stopped then
                [||]
            else
                Array.append (runtime.PendingWorkSnapshot()) (worktrees.Pending()))

    let shutdownCompleted =
        lazy
            (let completed =
                task {
                    try
                        runtime.Close(fun () -> runtime.Run ignore)

                        let! cancellationError =
                            task {
                                try
                                    do! shutdown.CancelAsync()
                                    return None
                                with :? AggregateException as failure ->
                                    return Some(Runtime.ExceptionServices.ExceptionDispatchInfo.Capture failure)
                            }

                        let! _ = SessionCoordinator.WaitForIdle(None, pendingWork)

                        runtime.Run(fun () ->
                            for id, _ in runtime.Suspensions() do
                                runtime.FinishSuspension id

                            runtime.Complete())

                        cancellationError |> Option.iter (fun failure -> failure.Throw())
                    finally
                        shutdown.Dispose()
                        (taskRunner :> IDisposable).Dispose()
                }
                :> Task

             // A synchronous disposer can reach its deadline before shutdown reports a fault.
             completed.ContinueWith(
                 (fun (failed: Task) -> failed.Exception |> ignore),
                 CancellationToken.None,
                 TaskContinuationOptions.OnlyOnFaulted
                 ||| TaskContinuationOptions.ExecuteSynchronously,
                 TaskScheduler.Default
             )
             |> ignore

             completed)

    member private this.ScheduleLoop id progressed input =
        let token =
            OperationCancellation(CancellationTokenSource.CreateLinkedTokenSource shutdown.Token)

        runtime.InstallStepCancellation(id, token)

        // Publishing can call back into the host. Wait for the event without holding the host gate.
        let previousPublication =
            runtime.Publication id
            |> Option.map (fun published -> published.Task :> Task)
            |> Option.defaultValue Task.CompletedTask

        runtime.Track(
            id,
            Task.Run(
                Func<Task>(fun () ->
                    token.Run(fun () ->
                        task {
                            do! previousPublication
                            do! this.RunLoop id token progressed input
                        }))
            )
        )

    member private this.Wake id =
        runtime.Run(fun () ->
            if not shutdown.IsCancellationRequested && isOpen id && runtime.TryStart(id, true) then
                this.ScheduleLoop id false None)

    member private this.WakeReady() =
        for id in store.ReadyGroupSessions() do
            if not (runtime.HasSuspendedTurn id) then
                this.Wake id

    member private this.AnnouncePost(message: GroupMessageRecord, change) =
        match change with
        | GroupPostChange.Replay -> ()
        | GroupPostChange.RelayPaused notice ->
            publish (Event.GroupMessage message)
            publish (Event.GroupMessage notice)
            publish (Event.GroupUpdated(message.groupId, []))
        | GroupPostChange.Posted ->
            try
                publish (Event.GroupMessage message)
                publish (Event.GroupUpdated(message.groupId, []))
            finally
                runtime.Run this.WakeReady

        message

    member private this.StartInput(stored: StoredMessage) =
        let id = stored.message.session
        runtime.TryStart(id, true) |> ignore
        this.ScheduleLoop id false (Some stored)

    /// Queues input and wakes the Session. Input waits for a boundary, so call pairing stays intact.
    member private this.Deliver id body =
        runtime.Run(fun () ->
            if isOpen id then
                store.Queue(id, body, now ()) |> Result.defaultWith invalidOp |> ignore
                this.Wake id)

    member private this.ReportTask (task: TaskRecord) outcome =
        runtime.Run(fun () ->
            if onBranch task.session task.turn then
                this.Deliver task.session (MessageBody.Input(Source.Task task.id, Loop.describeOutcome task outcome)))

    member private this.PrepareStop (task: TaskRecord) notify =
        let noChange () = Task.CompletedTask

        match task.state, taskRunner.TryGet task.id with
        | TaskState.Done _, _ -> noChange
        | _, (true, (operation, _)) -> operation.Cancel
        | ((TaskState.Active ActiveTaskState.Pending) | (TaskState.Active ActiveTaskState.Approved) | (TaskState.Active(ActiveTaskState.WaitingForPermission _)) | (TaskState.Active ActiveTaskState.WaitingForAnswer)),
          _ ->
            store.SetTaskState(task.id, TaskState.Done Outcome.Cancelled, now ()) |> ignore

            fun () ->
                publishTask task.id

                if
                    notify
                    && (TaskState.isWaiting task.state
                        || task.state = (TaskState.Active ActiveTaskState.Approved))
                then
                    this.Wake task.session
                elif notify && task.name <> BuiltInTool.Todo then
                    this.ReportTask task Outcome.Cancelled

                Task.CompletedTask
        | (TaskState.Active ActiveTaskState.Running), _ -> noChange

    member private this.PrepareStopTask record notify =
        let stop = this.PrepareStop record notify
        fun () -> stop () |> ignore

    member private this.InterruptSuspended id =
        runtime.Close(fun () ->
            runtime.Run(fun () ->
                runtime.InterruptSuspended id
                |> Option.map (
                    List.choose (function
                        | _, CallReply.Waiting(record, _, _) ->
                            store.Task record.id |> Option.map (fun task -> this.PrepareStopTask task false)
                        | _ -> None)
                )))

    member private this.StopTaskCore(id: TaskId) =
        runtime.Close(fun () ->
            let finish =
                runtime.Run(fun () -> store.Task id |> Option.map (fun task -> this.PrepareStopTask task true))

            finish |> Option.iter (fun stop -> stop ()))

    member private this.StopSession(id: SessionId) =
        runtime.Close(fun () ->
            let token, tasks =
                runtime.Run(fun () ->
                    let token = runtime.BeginInterrupt(id, None) |> Option.flatten
                    runtime.InterruptSuspended id |> ignore

                    token,
                    store.UnfinishedTasks id
                    |> List.map (fun task -> this.PrepareStopTask (TaskRecord.toTask task) true))

            token |> Option.iter cancel

            for stop in tasks do
                stop ())

    member private this.CloseChild authorized child =
        task {
            let closed =
                runtime.Close(fun () ->
                    if authorized () then
                        this.CloseSubtree child
                        |> List.tryHead
                        |> Option.map snd
                        |> Option.defaultWith (fun () -> this.AwaitClosedWorktree child)
                        |> Ok
                    else
                        Error "An owned child Session is required.")

            match closed with
            | Error reason -> return Error reason
            | Ok sealing ->
                let! settled = sealing

                return
                    settled
                    |> Result.mapError (fun reason ->
                        "The child Session was closed, but worktree sealing failed: " + reason)
        }

    member private this.Launch
        (current: Session)
        (record: TaskRecord)
        origin
        delivery
        adapter
        reviewedTarget
        yieldTurn
        =
        if delivery <> TaskDelivery.Suspended then
            runtime.StartTask(record.id, (delivery = TaskDelivery.Background))

        let canRun () = onBranch current.id origin

        let finished outcome release =
            runtime.Run(fun () ->
                release ()

                match outcome with
                | None ->
                    if delivery = TaskDelivery.Suspended then
                        match runtime.Suspension current.id with
                        | Some turn ->
                            // Release adapter waiters and wake the parked loop to finish its client or Group turn.
                            turn.settled.TrySetResult() |> ignore
                            this.Wake current.id
                        | _ -> ()

                    runtime.AbandonTask record.id

                    Report.None
                | Some outcome ->
                    if canRun () then
                        runtime.RecordToolOutcome(current.id, outcome)

                    if delivery = TaskDelivery.Suspended then
                        this.Wake current.id
                        Report.None
                    else
                        runtime.FinishTask(record.id, outcome))

        let turnCancellation =
            match record.name, runtime.StepCancellation current.id with
            | (BuiltInTool.AgentSpawn | BuiltInTool.AgentManage | BuiltInTool.AgentSend), Some turn -> turn.Token
            | _ -> CancellationToken.None

        let completion, worker =
            taskRunner.Start(
                record,
                turnCancellation,
                (fun cancellation ->
                    runtime.Run(fun () ->
                        if not cancellation.IsCancellationRequested && canRun () then
                            store.SetTaskState(record.id, (TaskState.Active ActiveTaskState.Running), config.clock ())
                            |> ignore

                            true
                        else
                            false)),
                (this.RunTool current origin record adapter reviewedTarget yieldTurn),
                (fun outcome ->
                    runtime.Run(fun () ->
                        match
                            store.SetTaskState(
                                record.id,
                                TaskState.Done outcome.outcome,
                                now (),
                                ?facts = outcome.facts
                            )
                        with
                        | Some(TaskState.Done _)
                        | None -> false
                        | Some _ -> true)),
                finished,
                this.ReportTask record
            )

        let tracked =
            match adapter with
            | None -> worker
            | Some adapter ->
                runtime.TrackAdapterTask(record.id, (adapter.spec, completion))

                task {
                    try
                        do! worker
                    finally
                        runtime.FinishAdapterTask record.id
                }
                :> Task

        runtime.Track(current.id, tracked, taskId = record.id)
        completion

    member private this.RunStep (current: Session) cancellation =
        task {
            let completion =
                TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

            let current, adapters =
                runtime.Run(fun () ->
                    let latest = session current.id
                    let adapters = catalog.Adapters latest
                    runtime.BeginToolStep(current.id, adapters, completion)
                    latest, adapters)

            try
                return! this.StepWithTools adapters current cancellation
            finally
                try
                    let changed =
                        runtime.Run(fun () -> runtime.EndToolStep current.id |> Option.exists (syncTools current.id))

                    if changed then
                        publish (Event.SessionChanged current.id)
                finally
                    completion.SetResult()
        }

    member private this.SealStopped recordFailure id =
        let current = session id

        match Workspace.ownedWorktree current.settings.workspace with
        | None -> Task.FromResult(Ok None)
        | Some wt ->
            let sealing = worktrees.Seal(wt, runtime.PendingWorkSnapshot [ id ])

            let finish =
                Task.Run(
                    Func<Task>(fun () ->
                        task {
                            match! sealing with
                            | Ok _ -> publish (Event.SessionChanged id)
                            | Error reason when recordFailure ->
                                let notice =
                                    store.Append(id, MessageBody.Notice("Worktree seal failed: " + reason), now ())

                                publish (Event.MessageAppended notice)
                            | Error _ -> ()
                        })
                )

            runtime.Track(id, finish)

            task {
                let! result = sealing
                return Result.map Some result
            }

    member private this.DeliverChildReport(child: Session) =
        let id = child.id

        let canClose (current: Session) =
            not current.closed
            && not (runtime.HasSuspendedTurn id)
            && not (store.HasPendingChildWork id)
            && (store.Head id |> Option.bind (fun head -> ChildReport.parts head.body)).IsSome

        runtime.Close(fun () ->
            let seal =
                if child.autoClose then
                    this.CloseSubtree(id, condition = canClose, seal = this.SealStopped false)
                    |> List.tryHead
                else
                    None

            match seal with
            | None -> store.DeliverChildReport(id, now ()) |> Option.iter this.Wake
            | Some(_, sealing) ->
                runtime.Track(
                    id,
                    task {
                        let! settled = sealing

                        let failure =
                            match settled with
                            | Error reason -> Some reason
                            | Ok _ -> None

                        let parent, notice =
                            runtime.Close(fun () ->
                                store.DeliverChildReport(
                                    id,
                                    now (),
                                    allowClosedAutoClose = true,
                                    sealFailure = failure
                                ))

                        try
                            notice |> Option.iter (Event.MessageAppended >> publish)
                        finally
                            parent |> Option.iter this.Wake
                    }
                ))

    member private this.PublishStepRelease id afterRelease settle =
        let published =
            TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

        let mutable released = None

        let release () =
            released <- runtime.ReleaseClientTurn id
            released

        try
            try
                // A concurrent close must publish its recovery records before this turn completes.
                runtime.Close(fun () ->
                    runtime.Run(fun () ->
                        runtime.BeginPublication(id, published)
                        settle release))

                afterRelease ()
                publish (Event.SessionChanged id)
            finally
                released
                |> Option.iter (fun turn -> publish (Event.TurnFinished(id, turn.receipt)))
        finally
            runtime.EndPublication id

    member private this.FinishStep id (token: OperationCancellation) progressed retryGroup =
        let mutable settled = None

        let announce () =
            settled
            |> Option.iter (fun (group, message) ->
                try
                    message |> Option.iter (Event.GroupMessage >> publish)
                    publish (Event.GroupUpdated(group, []))
                finally
                    runtime.Run(fun () ->
                        for ready in store.ReadyGroupSessions() do
                            if ready <> id && not (runtime.HasSuspendedTurn ready) then
                                this.Wake ready))

        this.PublishStepRelease id announce (fun release ->
            let suspended = runtime.HasSuspendedTurn id

            match (if suspended then None else runtime.ReleaseGroupTurn id) with
            | Some active ->
                let wake = active.wake

                let message =
                    match active.post with
                    | GroupTurnPost.Settled -> None
                    | _ -> store.CancelGroupWake(wake.inputId, now ())

                settled <- Some(wake.groupId, message)
            | _ -> ()

            let released = if suspended then None else release ()

            let handoff =
                match released with
                | Some {
                           interrupt = Some InterruptScope.Receipt
                       } -> true
                | Some {
                           interrupt = Some InterruptScope.Session
                       } -> false
                | Some _ -> not token.IsCancellationRequested
                | None -> false

            let queued = store.HasQueued(id, requiringStep = true)

            let groupWork =
                retryGroup
                && not suspended
                && (store.GroupOf id).IsSome
                && (queued || store.ReadyGroupSessions() |> List.contains id)

            let open_ = not shutdown.IsCancellationRequested && isOpen id

            let again = runtime.EndStep(id, open_, groupWork || (handoff && queued))

            if again then
                this.ScheduleLoop id progressed None
            elif not shutdown.IsCancellationRequested && isOpen id then
                store.TryMarkClean(id, Recovery.plan))

    member private this.RunLoop id (token: OperationCancellation) previouslyProgressed input =
        task {
            let mutable retryGroup = true
            let mutable progressed = previouslyProgressed || Option.isSome input

            try
                try
                    input |> Option.iter (Event.MessageAppended >> publish)
                    let mutable continuing = true
                    let mutable firstIteration = true

                    while continuing do
                        token.Token.ThrowIfCancellationRequested()
                        let current = session id

                        let ready, resumed =
                            if current.closed then
                                false, false
                            else
                                this.ResumeTurn current

                        progressed <- progressed || resumed

                        if not ready then
                            continuing <- false
                        else
                            let ordinaryFirst () =
                                runtime.PrefersOrdinary id && store.HasQueued(id, requiringStep = true)

                            let candidate =
                                if firstIteration && not resumed then
                                    runtime.Run(fun () ->
                                        if runtime.HasTurn id || ordinaryFirst () then
                                            None
                                        else
                                            retryGroup <- false
                                            store.GroupWakeCandidate id)
                                else
                                    None

                            let! probed =
                                task {
                                    match candidate with
                                    | Some candidate ->
                                        let! readable =
                                            HostConfig.probeWake config candidate.reader candidate.trees token.Token

                                        return Some(candidate, readable)
                                    | None -> return None
                                }

                            let attached =
                                runtime.Run(fun () ->
                                    token.Token.ThrowIfCancellationRequested()

                                    if isOpen id then
                                        let attached =
                                            if runtime.HasTurn id then
                                                []
                                            elif (store.GroupOf id).IsNone then
                                                store.AttachQueued id
                                            elif not firstIteration || resumed then
                                                []
                                            else
                                                let ordinary () =
                                                    let rows = store.AttachQueued id

                                                    if not rows.IsEmpty then
                                                        runtime.PreferOrdinary(id, false)

                                                    rows

                                                if ordinaryFirst () then
                                                    ordinary ()
                                                else
                                                    match
                                                        probed
                                                        |> Option.bind (fun (candidate, readable) ->
                                                            store.ClaimGroupWake(candidate, readable, now ()))
                                                    with
                                                    | Some(w, stored) ->
                                                        runtime.SetGroupTurn(
                                                            id,
                                                            {
                                                                wake = w
                                                                post = GroupTurnPost.Unposted
                                                            }
                                                        )

                                                        runtime.PreferOrdinary(id, true)
                                                        [ stored ]
                                                    | None -> ordinary ()

                                        runtime.ClearRerun id

                                        if
                                            attached
                                            |> List.exists (fun stored ->
                                                match stored.message.body with
                                                | MessageBody.Input(Source.User, _) -> true
                                                | _ -> false)
                                        then
                                            runtime.ResetStopBlocks id

                                        attached
                                    else
                                        [])

                            retryGroup <- true
                            progressed <- progressed || not attached.IsEmpty

                            for message in attached do
                                publish (Event.MessageAppended message)

                                match message.message.body with
                                | MessageBody.Input(Source.Peer(PeerOrigin.Group group), _) ->
                                    publish (Event.GroupUpdated(group, []))
                                | _ -> ()

                            let needsStep =
                                match store.Head id |> Option.map _.body with
                                | _ when firstIteration && not resumed && attached.IsEmpty && (store.GroupOf id).IsSome ->
                                    false
                                | Some(MessageBody.Result _) when firstIteration && not resumed && attached.IsEmpty ->
                                    false
                                | head -> Loop.needsStep head

                            if not needsStep then
                                continuing <- false
                            elif budgetSpent current then
                                append id (MessageBody.Notice "The Session budget is spent.") |> ignore
                                continuing <- false
                            else
                                runtime.Run(fun () ->
                                    if isOpen id then
                                        runtime.ModelStepped id)

                                progressed <- true
                                let! more = this.RunStep current token.Token
                                firstIteration <- false
                                continuing <- more
                with
                | :? OperationCanceledException when token.IsCancellationRequested ->
                    retryGroup <- true

                    if not shutdown.IsCancellationRequested then
                        runtime.InterruptStep id

                        match this.InterruptSuspended id with
                        | Some stops ->
                            stops |> List.iter (fun stop -> stop ())
                            this.Wake id
                        | None -> append id (MessageBody.Notice "Interrupted.") |> ignore
                // boundary: A failed step stops this Session's loop with a visible notice; other Sessions continue.
                | failure ->
                    runtime.InterruptStep id

                    append id (MessageBody.Notice("The Session stopped after an internal error: " + failure.Message))
                    |> ignore

                if not shutdown.IsCancellationRequested then
                    let current = session id

                    if current.parent.IsSome && not current.closed then
                        this.DeliverChildReport current
            finally
                this.FinishStep id token progressed retryGroup
        }

    member private this.StopClosed id =
        let token, tasks, changed, messages, released =
            runtime.Run(fun () ->
                let released = if isStepping id then None else runtime.ReleaseClientTurn id
                runtime.InterruptStep id

                let token = runtime.StepCancellation id

                let tasks =
                    store.UnfinishedTasks id
                    |> List.choose (fun task ->
                        match taskRunner.TryGet task.id with
                        | true, (token, _) -> Some token
                        | _ -> None)

                let changed, messages = store.Recover(id, Recovery.close, now ())

                token, tasks, changed, messages, released)

        try
            changed |> List.iter publishTask
            messages |> List.iter (Event.MessageAppended >> publish)
            publish (Event.SessionChanged id)
        finally
            token |> Option.iter cancel
            tasks |> List.iter cancel

        match released with
        | Some turn -> publish (Event.TurnFinished(id, turn.receipt))
        | _ -> ()

    member private this.BindChild authorized child request =
        runtime.Run(fun () ->
            if
                not (authorized ())
                || not (isOpen child)
                || not (store.UnfinishedTasks child).IsEmpty
                || not (runtime.IsIdle child)
            then
                Error "An idle owned child Session is required."
            else
                let previous = (session child).settings

                config.resolveBindModel previous request
                |> Result.bind (fun resolved ->
                    let next =
                        { previous with
                            model = resolved.model
                            effort = resolved.effort
                            providerProfile = resolved.providerProfile
                        }

                    store.Bind(child, fun _ -> next)
                    |> Result.map (fun () ->
                        if previous <> next then
                            runtime.InvalidateBinding child

                        next)))
        |> Result.map (fun next ->
            publish (Event.SessionChanged child)
            next)

    member private this.RootBudgetSpent(current: Session) =
        store.Session current.root |> Option.exists Loop.budgetSpent

    member private this.WritableParent(parent: Session) =
        if parent.settings.mode = PermissionMode.Plan then
            Error "Plan mode is read-only and cannot spawn writable child Sessions."
        elif not (Workspace.isWritable parent.settings.workspace) then
            Error "The parent workspace is read-only."
        else
            match Workspace.worktreeRef parent.settings.workspace with
            | Some wt when not (catalog.WorktreeWritable wt) -> Error "The parent worktree is no longer active."
            | _ -> Ok()

    member private this.Mount (current: Session) childId request cancellation =
        task {
            match request with
            | SpawnWorkspace.None -> return Ok(Workspace.None, None)
            | SpawnWorkspace.ReadOnly ->
                match current.settings.workspace with
                | Workspace.Worktree(wt, _) -> return Ok(Workspace.Worktree(wt, WorkspaceAccess.ReadOnly), None)
                | other -> return Ok(Workspace.readOnlyDirectory (Workspace.directory other), None)
            | SpawnWorkspace.ReadOnlyWorktree id ->
                match store.ReviewMount(current.id, id) with
                | Some reviewed when reviewed.workspace = current.settings.workspace ->
                    let! allowed = config.worktrees.canRead current reviewed.tree cancellation

                    if allowed then
                        return
                            Workspace.reviewMount "The requested worktree is unavailable." (Some reviewed.tree)
                            |> Result.map (fun workspace -> workspace, Some reviewed)
                    else
                        return Error "The requested worktree is unavailable."
                | _ -> return Error "The requested worktree is unavailable."
            | SpawnWorkspace.Worktree ->
                match this.WritableParent current, current.settings.directory with
                | Ok(), Some path ->
                    let! acquired = worktrees.Acquire(childId, path, cancellation)
                    return Result.map (fun wt -> Workspace.Worktree(wt, WorkspaceAccess.ReadWrite), None) acquired
                | Error reason, _ -> return Error reason
                | _, None -> return Error "The parent has no repository workspace."
        }

    member private this.SpawnChildSession
        (parent: Session)
        origin
        childId
        (request: SpawnRequest)
        (resolved: Settings)
        workspace
        reviewed
        fork
        =
        let writable = request.workspace = SpawnWorkspace.Worktree

        let mode = PermissionMode.restrict parent.settings.mode resolved.mode

        if parent.closed then
            Error "The Session is closed."
        elif parent.parent.IsSome then
            Error "Only a Root Session can create a child."
        elif this.RootBudgetSpent parent then
            Error "The Session budget is spent."
        elif writable && mode = PermissionMode.Plan then
            Error "Plan mode is read-only and cannot spawn writable child Sessions."
        elif parent.settings <> request.parent then
            Error "The parent settings changed before delegation."
        else
            (if writable then this.WritableParent parent else Ok())
            |> Result.bind (fun () ->
                let settings =
                    { resolved with
                        workspace = workspace
                        mode = mode
                    }

                let childBuiltIns = Set.difference HostTools.builtInNames BuiltInTool.rootOnly

                let names adapters =
                    Set.union childBuiltIns (adapters |> Map.keys |> Set.ofSeq)

                let tools =
                    Set.intersectMany
                        [
                            catalog.Adapters parent |> names
                            catalog.NewChildAdapters(settings) |> names
                            parent.settings.tools
                            resolved.tools
                            defaultArg request.tools parent.settings.tools
                        ]

                store.CommitChildSession(
                    { settings with tools = tools },
                    parent.id,
                    origin,
                    request.prompt,
                    request.autoClose,
                    config.clock (),
                    fork,
                    childId,
                    ?reviewedMount = reviewed
                )
                |> Result.map (fun child ->
                    this.Wake child.id
                    child))

    member private _.GroupWaitError =
        "wait=true on agent_spawn or agent_send is unavailable during a Group turn; finish the Group turn or call group_post(wait=true)."

    member private this.YieldPrivateTurn id yieldTurn =
        runtime.Run(fun () ->
            if not (runtime.HasClientTurn id) then
                yieldTurn ())

    member private this.RunAgent (current: Session) origin yieldTurn request (cancellation: CancellationToken) =
        let failed reason =
            ToolResult.ofOutcome (Outcome.Failed reason)

        task {
            let resolved =
                request
                |> Result.bind (fun request ->
                    if current.parent.IsSome then
                        Error "Only a Root Session can create a child."
                    else
                        config.resolveSpawn request
                    |> Result.map (fun settings -> request, settings))

            match resolved with
            | Error reason -> return failed reason
            | Ok(request, _) when request.wait && runtime.Run(fun () -> (runtime.GroupTurn current.id).IsSome) ->
                return failed this.GroupWaitError
            | Ok(request, resolved) when
                request.workspace = SpawnWorkspace.Worktree
                && resolved.mode = PermissionMode.Plan
                ->
                return failed "Plan mode is read-only and cannot spawn writable child Sessions."
            | Ok(request, resolved) ->
                let childId = SessionId(StoreSql.newId ())
                let! mounted = this.Mount current childId request.workspace cancellation

                match mounted with
                | Error reason -> return failed reason
                | Ok(workspace, reviewed) ->
                    let start () =
                        store.WithChildFork(
                            current.id,
                            origin,
                            request.context,
                            cancellation,
                            fun fork ->
                                runtime.Run(fun () ->
                                    if cancellation.IsCancellationRequested then
                                        Error "The spawn request was cancelled."
                                    else
                                        match store.Session current.id with
                                        | None -> Error "The Session is closed."
                                        | Some parent ->
                                            this.SpawnChildSession
                                                parent
                                                origin
                                                childId
                                                request
                                                resolved
                                                workspace
                                                reviewed
                                                fork)
                        )

                    let discard () =
                        match Workspace.ownedWorktree workspace with
                        | Some wt -> config.worktrees.discard wt
                        | None -> Task.FromResult(Ok())

                    let! started =
                        task {
                            try
                                return start ()
                            // boundary: Keep the original operation failure and attach the cleanup failure.
                            with failure ->
                                try
                                    match! discard () with
                                    | Ok() -> ()
                                    | Error reason -> failure.Data["Worktree cleanup"] <- reason
                                // boundary: Await cleanup before rethrowing the original launch failure.
                                with cleanup ->
                                    failure.Data["Worktree cleanup"] <- cleanup

                                ExceptionDispatchInfo.Throw failure
                                return Unchecked.defaultof<_>
                        }

                    match started with
                    | Error reason ->
                        match! discard () with
                        | Ok() -> return failed reason
                        | Error cleanup -> return failed (reason + " " + cleanup)
                    | Ok child ->
                        let (SessionId sid) = child.id
                        let wt = Workspace.worktreeRef workspace

                        if request.wait then
                            this.YieldPrivateTurn current.id yieldTurn

                        let text =
                            J.objectText
                                [
                                    "auto_close", J.boolean child.autoClose
                                    "base_commit", J.optional J.text (wt |> Option.map _.baseCommit)
                                    "session_id", J.text sid
                                    "worktree_id", J.optional J.text (wt |> Option.map _.id)
                                ]

                        return ToolResult.ofOutcome (Outcome.Returned [ Part.Text text ])
        }

    member private this.SendToAgent (current: Session) origin arguments yieldTurn =
        fun (cancellation: CancellationToken) ->
            let parse root =
                ToolArguments.requiredText BuiltInTool.AgentSend root "session"
                |> Result.bind (fun target ->
                    ToolArguments.requiredText BuiltInTool.AgentSend root "message"
                    |> Result.bind (fun message ->
                        match ToolArguments.optionalBool root "wait" false with
                        | Some wait -> Ok(SessionId target, message, wait)
                        | None -> Error "agent_send wait must be a boolean."))

            match ToolArguments.parse BuiltInTool.AgentSend parse arguments with
            | Error reason -> Task.FromResult(Outcome.Failed reason)
            | Ok(target, message, wait) ->
                runtime.Run(fun () ->
                    cancellation.ThrowIfCancellationRequested()

                    match store.Session target with
                    | _ when wait && (runtime.GroupTurn current.id).IsSome -> Outcome.Failed this.GroupWaitError
                    | Some child when
                        child.parent = Some current.id
                        && Workspace.isWritable child.settings.workspace
                        && (store.Session current.id
                            |> Option.exists (fun parent -> parent.settings.mode = PermissionMode.Plan))
                        ->
                        Outcome.Failed "Plan mode cannot send work to a writable child Session."
                    | Some child when child.parent = Some current.id && this.RootBudgetSpent current ->
                        Outcome.Failed "The Session budget is spent."
                    | Some child when child.parent = Some current.id && not child.closed && onBranch current.id origin ->
                        store.QueueFromAgent(child.id, origin, current.id, message, config.clock ())
                        |> ignore

                        this.Wake child.id

                        if wait then
                            this.YieldPrivateTurn current.id yieldTurn

                        Outcome.Returned [ Part.Text "Sent." ]
                    | _ -> Outcome.Failed "No open child Session has that ID.")
                |> Task.FromResult

    member private _.ManageArguments arguments =
        let parse (root: JsonElement) =
            let fields = root.EnumerateObject() |> Seq.map _.Name |> List.ofSeq
            let field = ToolArguments.text root
            let bindingFields = fields |> List.filter (fun f -> f <> "action" && f <> "session")

            let action =
                match field "action", bindingFields with
                | Some "stop", [] -> Some Stop
                | Some "close", [] -> Some Close
                | Some "apply", ([] | [ "reclaim" ]) ->
                    ToolArguments.optionalBool root "reclaim" false |> Option.map Apply
                | Some "bind_model", _ :: _ when
                    bindingFields
                    |> List.forall (fun f ->
                        match f with
                        | "reasoning_effort" -> true
                        | "provider"
                        | "model" -> field f |> Option.exists (String.IsNullOrWhiteSpace >> not)
                        | _ -> false)
                    ->
                    HostTools.reasoningEffort BuiltInTool.AgentManage root
                    |> Result.toOption
                    |> Option.map (fun effort ->
                        Bind
                            {
                                provider = field "provider"
                                model = field "model"
                                effort = effort
                            })
                | _ -> None

            match field "session", action with
            | Some id, Some action when not (String.IsNullOrWhiteSpace id) && List.distinct fields = fields ->
                Ok(id, action)
            | _ -> Error "Invalid agent_manage arguments."

        ToolArguments.parse BuiltInTool.AgentManage parse arguments

    member private this.ManageAgent (current: Session) origin arguments reviewedTarget (token: CancellationToken) =
        task {
            match this.ManageArguments arguments with
            | Error reason -> return Outcome.Failed reason
            | Ok(sid, action) ->
                let child = SessionId sid

                let authorized () =
                    not token.IsCancellationRequested
                    && onBranch current.id origin
                    && (store.Session child
                        |> Option.exists (fun s -> (action = Close || not s.closed) && s.parent = Some current.id))

                let! result =
                    match action with
                    | Stop ->
                        runtime.Close(fun () ->
                            if authorized () then
                                this.StopSession child
                                Ok(J.objectText [ "session_id", J.text sid; "stopped", J.boolean true ])
                            else
                                Error "An open owned private child is required.")
                        |> Task.FromResult
                    | Bind request ->
                        this.BindChild authorized child request
                        |> Result.map (fun s ->
                            J.objectText
                                [
                                    "model", J.text s.model
                                    "provider", J.optional J.text (config.providerName s)
                                    "reasoning_effort", J.optional J.text s.effort
                                    "session_id", J.text sid
                                ])
                        |> Task.FromResult
                    | Apply reclaim ->
                        runtime.Close(fun () ->
                            runtime.Run(fun () ->
                                match store.Session current.id, store.Session child with
                                | Some parent, Some target when
                                    not token.IsCancellationRequested
                                    && onBranch parent.id origin
                                    && target.parent = Some parent.id
                                    && target.closed
                                    ->
                                    match
                                        parent.settings.workspace, Workspace.ownedWorktree target.settings.workspace
                                    with
                                    | Workspace.Dir(dir, WorkspaceAccess.ReadWrite), Some wt when
                                        reviewedTarget = Target.Path dir
                                        && parent.settings.mode <> PermissionMode.Plan
                                        ->
                                        task {
                                            let! applied = this.ApplyWorktree(wt.id, dir, reclaim, token)

                                            return
                                                applied
                                                |> Result.map (fun (row, stat) ->
                                                    J.objectText
                                                        [
                                                            "applied", J.boolean true
                                                            "session_id", J.text sid
                                                            "stat", J.text stat
                                                            "target_dir", J.text dir
                                                            "worktree_id", J.text wt.id
                                                            "worktree_state", J.text (StoreWorktrees.key row.state)
                                                        ])
                                        }
                                    | _, None -> Task.FromResult(Error "The child must own a managed worktree.")
                                    | _ ->
                                        Task.FromResult(
                                            Error
                                                "Applying a worktree requires the approved writable directory workspace."
                                        )
                                | _ -> Task.FromResult(Error "A closed owned private child is required.")))
                    | Close ->
                        task {
                            let! closed = this.CloseChild authorized child

                            return
                                closed
                                |> Result.map (fun wt ->
                                    J.objectText
                                        [
                                            "closed", J.boolean true
                                            "diff_summary", J.optional J.text (wt |> Option.bind _.diffSummary)
                                            "session_id", J.text sid
                                            "worktree_id", J.optional J.text (wt |> Option.map _.id)
                                            "worktree_state",
                                            J.optional J.text (wt |> Option.map (_.state >> StoreWorktrees.key))
                                        ])
                        }

                return
                    match result with
                    | Ok json -> Outcome.Returned [ Part.Text json ]
                    | Error reason -> Outcome.Failed reason
        }

    member private this.StopFromTool (current: Session) arguments =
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
                    runtime.Close(fun () ->
                        runtime.Run(fun () ->
                            store.Task(TaskId target)
                            |> Option.filter (fun task ->
                                store.Session task.session
                                |> Option.exists (fun owner -> not owner.closed && belongsTo current.id owner))
                            |> Option.map (fun task -> this.PrepareStopTask task true)))

                match stop with
                | Some stop ->
                    stop ()
                    Task.FromResult(Outcome.Returned [ Part.Text "Stop requested." ])
                | None ->
                    Task.FromResult(Outcome.Failed "No task with that ID belongs to this Session or its descendants.")

    member private this.RunGroup (current: Session) origin name arguments yieldTurn (token: CancellationToken) =
        let failed = Outcome.Failed >> ToolResult.ofOutcome

        let success text =
            ToolResult.ofOutcome (Outcome.Returned [ Part.Text text ])

        let active () =
            isOpen current.id
            && onBranch current.id origin
            && not token.IsCancellationRequested

        task {
            let caller =
                runtime.Run(fun () -> if active () then store.GroupMember current.id else None)

            match caller, GroupToolArguments.parse name arguments with
            | None, _ -> return failed "An open, unmuted Group member is required."
            | _, Error reason -> return failed reason
            | Some m, Ok call ->
                let group = m.groupId

                match call with
                | GroupCall.Post(message, handles, order, wait) ->
                    let result =
                        runtime.Run(fun () ->
                            if not (active ()) then
                                Error "The calling turn is no longer active."
                            else
                                store.PostGroupMessage(
                                    group,
                                    Some current.id,
                                    message,
                                    GroupDispatch.Handles(handles, order),
                                    config.clock (),
                                    ?maxAutoHops = config.maxGroupAutoHops
                                )
                                |> Result.map (fun ((post, _) as result) ->
                                    match runtime.GroupTurn current.id with
                                    | Some active when active.wake.groupId = group ->
                                        let waitRequested =
                                            (wait)
                                            || (match active.post with
                                                | GroupTurnPost.WaitRequested _ -> true
                                                | _ -> false)

                                        let state =
                                            if waitRequested then
                                                GroupTurnPost.WaitRequested post.seq
                                            else
                                                GroupTurnPost.Published post.seq

                                        runtime.SetGroupTurn(current.id, { active with post = state })
                                    | _ -> ()

                                    result))

                    match result with
                    | Error reason -> return failed reason
                    | Ok result ->
                        let post = this.AnnouncePost result

                        if wait then
                            yieldTurn ()

                        return success $"Posted [#%d{post.seq}]."
                | GroupCall.Read(after, seqs, limit) ->
                    return
                        runtime.Run(fun () ->
                            if
                                not (active ())
                                || store.GroupMember current.id
                                   |> Option.forall (fun actual -> actual.groupId <> group)
                            then
                                failed "The Group member is unavailable."
                            else
                                store.ReadGroupHistory(group, after, seqs, limit)
                                |> List.map (fun post -> $"[#%d{post.seq}] @%s{post.handle}: %s{post.content}")
                                |> String.concat "\n"
                                |> success)
        }

    member private this.RunTool
        (current: Session)
        origin
        (task: TaskRecord)
        adapter
        reviewedTarget
        yieldTurn
        : (string -> unit) -> CancellationToken -> Task<ToolResult> =
        match task.name with
        | name when current.parent.IsSome && BuiltInTool.delegation.Contains name ->
            fun _ _ ->
                Task.FromResult(ToolResult.ofOutcome (Outcome.Denied "Only a Root Session can delegate to children."))
        | BuiltInTool.GroupPost
        | BuiltInTool.GroupRead -> fun _ -> this.RunGroup current origin task.name task.arguments yieldTurn
        | BuiltInTool.AgentSpawn ->
            fun _ -> this.RunAgent current origin yieldTurn (HostTools.agentArguments current.settings task.arguments)
        | BuiltInTool.AgentManage ->
            fun _ token ->
                this.ManageAgent current origin task.arguments reviewedTarget token
                |> ToolResult.fromTask
        | BuiltInTool.AgentSend ->
            fun _ token ->
                this.SendToAgent current origin task.arguments yieldTurn token
                |> ToolResult.fromTask
        | BuiltInTool.TaskStop -> fun _ token -> this.StopFromTool current task.arguments token |> ToolResult.fromTask
        | BuiltInTool.ToolSearch ->
            fun _ token ->
                HostBuiltIns.search
                    runtime
                    store
                    catalog
                    config.deferredMcpThreshold
                    current.id
                    origin
                    task.arguments
                    token.ThrowIfCancellationRequested
                |> ToolResult.ofOutcome
                |> Task.FromResult
        | BuiltInTool.SessionQuery ->
            fun _ cancellation ->
                Task.FromResult(
                    HostHistory.run store config current task.arguments cancellation
                    |> ToolResult.ofOutcome
                )
        | _ ->
            match adapter with
            | None ->
                fun _ _ -> Task.FromResult(ToolResult.ofOutcome (Outcome.Failed "This tool is no longer available."))
            | Some adapter ->
                fun write cancellation ->
                    let commitObservation commit =
                        runtime.Run(fun () ->
                            if onBranch current.id origin then
                                commit ())

                    let workspace =
                        Workspace.effective catalog.WorktreeWritable current.settings.workspace

                    let effective =
                        { current with
                            settings =
                                { current.settings with
                                    workspace = workspace
                                }
                        }

                    let context =
                        HostTools.context
                            config
                            effective
                            task
                            (store.SessionDirectory current.id)
                            write
                            commitObservation
                            (match reviewedTarget with
                             | Target.Path path -> Some path
                             | _ -> None)
                            yieldTurn

                    if not (Workspace.isWritable workspace) && adapter.kind = ToolKind.Edit then
                        Task.FromResult(ToolResult.ofOutcome (Outcome.Denied "The workspace is read-only."))
                    elif
                        not (Workspace.isWritable workspace)
                        && (match reviewedTarget with
                            | Target.Command((CommandScope.NetworkSandbox | CommandScope.Unsandboxed), _) -> true
                            | _ -> false)
                    then
                        Task.FromResult(
                            ToolResult.ofOutcome (Outcome.Denied "Read-only workspaces require an offline sandbox.")
                        )
                    elif HostTools.hostScopeDisabled config reviewedTarget then
                        Task.FromResult(ToolResult.ofOutcome (Outcome.Denied HostTools.hostScopeDisabledReason))
                    else
                        adapter.run context task.arguments cancellation

    member private _.CompactHistory
        (current: Session)
        focus
        prefixRequest
        (summaryInput: Message list)
        plan
        (cancellation: CancellationToken)
        =
        task {
            let fullPath = store.Path current.id

            let charge invoke =
                runtime.ChargeTurn(store, current.id, cancellation, invoke)

            match! HostModel.summarize charge config current focus prefixRequest summaryInput plan cancellation with
            | Ok text ->
                cancellation.ThrowIfCancellationRequested()
                let trailing = Loop.trailingInputs fullPath

                let files =
                    HostTools.recentPaths
                        (catalog.Adapters current)
                        current.settings.directory
                        (store.SessionDirectory current.id)
                        fullPath

                let summary =
                    let recent =
                        if files.IsEmpty then
                            ""
                        else
                            "\n\nRecently referenced files:\n"
                            + (files |> List.map (fun p -> "- " + p) |> String.concat "\n")

                    text + recent


                let parent =
                    match trailing with
                    | first :: _ -> first.parent
                    | [] -> (List.last fullPath).id |> Some

                let tools = context.OfferedTools (catalog.Adapters current) current

                let capacity =
                    Context.summaryCapacity
                        (config.contextWindow current.settings)
                        (config.reservedOutput current.settings)
                        (context.RenderPrefix current tools None)
                        tools
                        fullPath.Head
                        trailing

                let readPage head =
                    store.RecentBranch(current.id, head, 256)

                match
                    SummaryRetention.compose
                        config.retainedResult
                        config.retentionHeading
                        readPage
                        parent
                        summary
                        (store.TodosAt parent)
                        capacity
                        cancellation
                with
                | Error reason ->
                    append current.id (MessageBody.Notice("Compaction failed: " + reason)) |> ignore

                    return false
                | Ok summary ->
                    let appended =
                        runtime.Run(fun () ->
                            if isOpen current.id then
                                cancellation.ThrowIfCancellationRequested()

                                let appended =
                                    store.AppendSummary(current.id, parent, summary, trailing, config.clock ())

                                if not appended.IsEmpty then
                                    runtime.ClearContext current.id

                                appended
                            else
                                [])

                    for message in appended do
                        publish (Event.MessageAppended message)

                    return not appended.IsEmpty
            | Error error ->
                append current.id (MessageBody.Notice("Compaction failed: " + error)) |> ignore

                return false
        }

    member private this.AnswerCall
        adapters
        (current: Session)
        origin
        (call: ToolCall)
        tool
        finalBatchStart
        deferMutation
        remember
        yieldTurn
        (cancellation: CancellationToken)
        =
        task {
            let! decision, _, reviewedTarget =
                HostTools.decide
                    store
                    config
                    classifier
                    (fun token -> runtime.AcquireCharge(store, current.id, token))
                    (fun pending -> runtime.Track(current.id, pending))
                    current
                    call
                    adapters
                    tool
                    cancellation

            let initial =
                match decision with
                | Decision.Deny reason ->
                    let outcome = Outcome.Denied reason

                    if call.name = SessionQuery.spec.name then
                        TaskState.Done(SessionQuery.boundOutcome config.inlineChars outcome)
                    else
                        TaskState.Done outcome
                | Decision.Ask
                | Decision.Classify ->
                    (TaskState.Active(ActiveTaskState.WaitingForPermission current.settings.directory))
                | Decision.Allow when call.name = BuiltInTool.AskUser ->
                    match Loop.askUser call.arguments with
                    | Ok _ -> (TaskState.Active ActiveTaskState.WaitingForAnswer)
                    | Error reason -> TaskState.Done(Outcome.Failed reason)
                | Decision.Allow when deferMutation -> (TaskState.Active ActiveTaskState.Approved)
                | Decision.Allow -> (TaskState.Active ActiveTaskState.Pending)

            let inlineTodo =
                if
                    initial = (TaskState.Active ActiveTaskState.Pending)
                    && call.name = BuiltInTool.Todo
                then
                    Some(HostBuiltIns.todo call.arguments)
                else
                    None

            let inlineWait =
                match initial, tool, call.name with
                | (TaskState.Active ActiveTaskState.Pending), Some(_, Some adapter), _ ->
                    match adapter.inlineWait call.arguments with
                    | ToolInlineWait.Bounded _ when Option.isNone finalBatchStart -> ToolInlineWait.Infinite
                    | wait -> wait
                | (TaskState.Active ActiveTaskState.Pending),
                  _,
                  (BuiltInTool.ToolSearch | BuiltInTool.GroupPost | BuiltInTool.GroupRead | BuiltInTool.AgentSpawn | BuiltInTool.AgentSend | BuiltInTool.AgentManage) ->
                    ToolInlineWait.Infinite
                | _ -> ToolInlineWait.milliseconds 10000u

            let background = inlineWait = ToolInlineWait.Background
            let adapter = tool |> Option.bind snd

            let admitted =
                runtime.Run(fun () ->
                    if not cancellation.IsCancellationRequested && isOpen current.id then
                        let record = store.CreateTask(current.id, call, initial, origin)
                        remember record.id

                        match initial with
                        | TaskState.Done outcome -> runtime.RecordToolOutcome(current.id, outcome)
                        | _ -> ()

                        let completed =
                            if initial = (TaskState.Active ActiveTaskState.Pending) && inlineTodo.IsNone then
                                this.Launch
                                    current
                                    record
                                    origin
                                    (if background then
                                         TaskDelivery.Background
                                     else
                                         TaskDelivery.Inline)
                                    adapter
                                    reviewedTarget
                                    (if background then ignore else yieldTurn)
                            else
                                Task.CompletedTask

                        Some(record, completed)
                    else
                        None)

            match admitted, inlineTodo with
            | None, _ -> return CallReply.Settled(SettledCallReply.Answered(TaskReply.Finished Outcome.Cancelled))
            | Some(record, _), Some outcome -> return CallReply.Settled(SettledCallReply.Inline(record.id, outcome))
            | Some(record, completed), None ->
                match initial with
                | TaskState.Done outcome ->
                    publish (Event.TaskChanged record)
                    return CallReply.Settled(SettledCallReply.Answered(TaskReply.Finished outcome))
                | (TaskState.Active(ActiveTaskState.WaitingForPermission _)) ->
                    publish (Event.PermissionRequested record)
                    return CallReply.Waiting(record, reviewedTarget, adapter)
                | (TaskState.Active ActiveTaskState.Approved)
                | (TaskState.Active ActiveTaskState.WaitingForAnswer) ->
                    publish (Event.TaskChanged record)
                    return CallReply.Waiting(record, reviewedTarget, adapter)
                | (TaskState.Active ActiveTaskState.Pending) when background ->
                    return CallReply.Settled(SettledCallReply.Answered(TaskReply.Started(record.id, record.output)))
                | _ ->
                    let remaining =
                        match inlineWait, finalBatchStart with
                        | ToolInlineWait.Bounded duration, Some start when adapter.IsSome ->
                            max TimeSpan.Zero (PositiveMs.duration duration - Stopwatch.GetElapsedTime start)
                        | ToolInlineWait.Bounded duration, _ -> PositiveMs.duration duration
                        | ToolInlineWait.Infinite, _ -> Timeout.InfiniteTimeSpan
                        | ToolInlineWait.Background, _ -> TimeSpan.Zero

                    let! answer =
                        HostTools.reply runtime.EndInlineWait record completed remaining cancellation

                    return CallReply.Settled(SettledCallReply.Answered answer)
        }


    member private this.AppendReplies session replies (notice: string option) (requested: YieldSignal) =
        let replies =
            replies
            |> List.map (fun (call, reply) ->
                match reply with
                | SettledCallReply.Inline(id, _) ->
                    match store.Task id with
                    | Some { state = TaskState.Done outcome } ->
                        call, SettledCallReply.Answered(TaskReply.Finished outcome)
                    | _ -> call, reply
                | _ -> call, reply)

        let completed =
            replies
            |> List.choose (function
                | _, SettledCallReply.Inline(id, outcome) -> Some(id, outcome)
                | _ -> None)

        let results =
            replies
            |> List.map (fun (call, reply) ->
                call,
                (match reply with
                 | SettledCallReply.Answered answer -> answer
                 | SettledCallReply.Inline(_, outcome) -> TaskReply.Finished outcome))

        let requested = notice.IsNone && requested.IsRequested

        let groupYield =
            match runtime.GroupTurn session with
            | Some({
                       post = GroupTurnPost.WaitRequested seq
                   } as active) when requested -> Some(active, seq)
            | _ -> None

        let messages =
            store.AppendTurnResults(
                session,
                results,
                now (),
                completed = completed,
                ?notice = notice,
                ?groupYield = (groupYield |> Option.map (fun (active, seq) -> active.wake, seq))
            )

        groupYield
        |> Option.iter (fun (active, _) ->
            runtime.SetGroupTurn(
                session,
                { active with
                    post = GroupTurnPost.Settled
                }
            ))

        for _, outcome in completed do
            runtime.RecordToolOutcome(session, outcome)

        let yielded =
            groupYield.IsSome
            || (requested
                && (results
                    |> List.forall (function
                        | _, TaskReply.Finished(Outcome.Returned _) -> true
                        | _ -> false)))

        messages, List.map fst completed, yielded

    member private this.AttachTools
        adapters
        id
        (turn: AssistantTurn)
        (assistant: StoredMessage)
        (cancellation: CancellationToken)
        =
        let origin = assistant.message.id
        let indexed = List.indexed turn.calls

        let cancelled =
            CallReply.Settled(SettledCallReply.Answered(TaskReply.Finished Outcome.Cancelled))

        let replies = Array.create indexed.Length None
        let admitted = Array.create indexed.Length None
        let admissionErrors = Array.create indexed.Length None
        let mutable committed = false
        let yieldRequested = YieldSignal()

        let settle failure =
            runtime.Close(fun () ->
                runtime.Run(fun () ->
                    if not (isOpen id) then
                        [], []
                    else
                        let cancelled = ResizeArray<TaskId>()

                        let results =
                            indexed
                            |> List.map (fun (index, call) ->
                                let answer =
                                    match replies[index] with
                                    | Some(CallReply.Settled(SettledCallReply.Answered answer)) -> answer
                                    | _ ->
                                        match admitted[index] |> Option.bind store.Task with
                                        | Some record when taskRunner.IsActive record.id ->
                                            match runtime.EndInlineWait record.id with
                                            | Report.Inline outcome -> TaskReply.Finished outcome
                                            | _ -> TaskReply.Started(record.id, record.output)
                                        | Some({ state = TaskState.Done outcome } as record) ->
                                            runtime.EndInlineWait record.id |> ignore
                                            TaskReply.Finished outcome
                                        | Some({
                                                   state = (TaskState.Active ActiveTaskState.Running)
                                               } as record) ->
                                            // A released worker can still have an uncommitted outcome. Recovery owns it.
                                            TaskReply.Started(record.id, record.output)
                                        | Some record ->
                                            cancelled.Add record.id
                                            TaskReply.Finished Outcome.Cancelled
                                        | None ->
                                            TaskReply.Finished(
                                                match failure with
                                                | Some reason -> Outcome.Failed reason
                                                | None -> Outcome.Cancelled
                                            )

                                call.id, answer)

                        let cancelled = List.ofSeq cancelled

                        let messages =
                            store.AppendTurnResults(id, results, now (), cancelled = cancelled, ?notice = failure)

                        committed <- true
                        messages, cancelled))

        let publishSettlement (messages, changed) =
            changed |> List.iter publishTask
            messages |> List.iter (Event.MessageAppended >> publish)

        let mutable waitingMutation = false

        let answer (stopAdmission: CancellationTokenSource) current finalBatchStart (index, (call: ToolCall, tool)) =
            task {
                try
                    if stopAdmission.IsCancellationRequested then
                        replies[index] <- Some cancelled
                    else
                        let ordered = HostTools.isOrderedMutation call.name

                        let! reply =
                            this.AnswerCall
                                adapters
                                current
                                origin
                                call
                                tool
                                finalBatchStart
                                (ordered && waitingMutation)
                                (fun id -> admitted[index] <- Some id)
                                yieldRequested.Request
                                stopAdmission.Token

                        replies[index] <- Some reply

                        match reply with
                        | CallReply.Waiting _ when ordered -> waitingMutation <- true
                        | _ -> ()
                // boundary: Keep successful sibling replies when another tool fails admission.
                with failure ->
                    admissionErrors[index] <- Some failure
                    stopAdmission.Cancel()
            }

        task {
            use stopAdmission = CancellationTokenSource.CreateLinkedTokenSource cancellation

            try
                publish (Event.MessageAppended assistant)
                runtime.ResetStopBlocks id
                let current = session id

                let batches =
                    indexed
                    |> List.map (fun (index, call) -> index, (call, ToolCatalog.Find(adapters, call.name)))
                    |> Loop.toolBatches (fun (_, (call, tool)) ->
                        not (HostTools.isOrderedMutation call.name)
                        && Option.exists (fst >> Loop.isConcurrencySafe) tool)
                    |> List.indexed

                let last = batches.Length - 1

                for index, (batch, concurrent) in batches do
                    let finalBatchStart =
                        if index = last then
                            Some(Stopwatch.GetTimestamp())
                        else
                            None

                    let answer = answer stopAdmission current finalBatchStart

                    if concurrent then
                        let isLeaf (_, (call: ToolCall, _)) = HostTools.usesLeafSlot call.name
                        let mutable slots = max 1 config.maxTasks
                        let mutable suffix = batch

                        let started =
                            [
                                for item in batch do
                                    let leaf = isLeaf item

                                    if slots > 0 then
                                        suffix <- suffix.Tail

                                        if leaf then
                                            slots <- slots - 1

                                        yield leaf, answer item
                                    elif not leaf then
                                        yield false, answer item
                            ]

                        // Controls can stop a running leaf or start children. Admit them even when every
                        // leaf waiter is occupied, then refill each waiter from the original batch.
                        let remaining = suffix |> Seq.filter isLeaf |> Seq.toArray
                        let mutable next = -1

                        let drain (first: Task<unit>) =
                            task {
                                do! first
                                let mutable index = Interlocked.Increment(&next)

                                while index < remaining.Length do
                                    do! answer remaining[index]
                                    index <- Interlocked.Increment(&next)
                            }

                        do!
                            started
                            |> Seq.map (fun (leaf, first) ->
                                (if leaf && remaining.Length > 0 then drain first else first) :> Task)
                            |> Task.WhenAll
                    else
                        for item in batch do
                            do! answer item

                    match batch |> List.tryPick (fun (index, _) -> admissionErrors[index]) with
                    | Some error -> Runtime.ExceptionServices.ExceptionDispatchInfo.Throw error
                    | None -> ()

                let messages, changed, yielded =
                    runtime.Close(fun () ->
                        runtime.Run(fun () ->
                            if not (isOpen id) then
                                [], [], false
                            elif cancellation.IsCancellationRequested then
                                let messages, cancelled = settle None
                                messages, cancelled, false
                            else
                                let ordered =
                                    indexed
                                    |> List.map (fun (index, call) -> call.id, defaultArg replies[index] cancelled)

                                let settled =
                                    ordered
                                    |> List.choose (function
                                        | call, CallReply.Settled reply -> Some(call, reply)
                                        | _, CallReply.Waiting _ -> None)

                                if List.length settled = List.length ordered then
                                    let messages, completed, yielded =
                                        this.AppendReplies id settled None yieldRequested

                                    committed <- true
                                    messages, completed, yielded
                                else
                                    runtime.Suspend(
                                        id,
                                        {
                                            replies = ordered
                                            yieldRequested = yieldRequested
                                            interrupted = false
                                            settled =
                                                TaskCompletionSource<unit>(
                                                    TaskCreationOptions.RunContinuationsAsynchronously
                                                )
                                        }
                                    )

                                    committed <- true
                                    [], [], false))

                publishSettlement (messages, changed)
                cancellation.ThrowIfCancellationRequested()
                return not yielded
            with
            | :? OperationCanceledException when cancellation.IsCancellationRequested ->
                if not committed then
                    settle None |> publishSettlement

                cancellation.ThrowIfCancellationRequested()
                return false
            // boundary: After committing an assistant turn, pair every call before reporting an admission error.
            | failure when not committed ->
                let reason = "The Session stopped after a tool admission error: " + failure.Message
                settle (Some reason) |> publishSettlement
                runtime.InterruptStep id
                return false
        }

    member private this.ResumeTurn(current: Session) =
        let ready, messages, completed =
            runtime.Run(fun () ->
                match runtime.Suspension current.id with
                | None -> true, [], []
                | Some turn when turn.settled.Task.IsCompleted ->
                    // The worker could not persist its outcome. Startup recovery owns the unfinished rows.
                    runtime.FinishSuspension current.id
                    false, [], []
                | Some turn ->
                    let tasks =
                        turn.replies
                        |> List.choose (function
                            | _, CallReply.Waiting(record, target, adapter) ->
                                store.Task record.id |> Option.map (fun task -> task, target, adapter)
                            | _ -> None)

                    if
                        tasks
                        |> List.exists (fun (task, _, _) ->
                            taskRunner.IsActive task.id || (runtime.PromptNotification task.id).IsSome)
                    then
                        false, [], []
                    else
                        // An individually approved later mutation must wait for earlier mutations.
                        let firstMutation =
                            tasks
                            |> List.tryPick (fun (record, _, _) ->
                                match record.state with
                                | TaskState.Active _ when HostTools.isOrderedMutation record.name -> Some record.id
                                | _ -> None)

                        let allowed (task: TaskRecord) =
                            not (HostTools.isOrderedMutation task.name) || firstMutation = Some task.id

                        match
                            tasks
                            |> List.tryFind (fun (task, _, _) ->
                                task.state = TaskState.Active ActiveTaskState.Approved
                                && task.name <> BuiltInTool.Todo
                                && allowed task)
                        with
                        | Some(task, target, adapter) ->
                            this.Launch
                                current
                                task
                                task.turn
                                TaskDelivery.Suspended
                                adapter
                                target
                                turn.yieldRequested.Request
                            |> ignore

                            false, [], []
                        | None ->
                            let tasksById = tasks |> List.map (fun (task, _, _) -> task.id, task) |> Map.ofList

                            let finished outcome =
                                Some(SettledCallReply.Answered(TaskReply.Finished outcome))

                            let settleReply =
                                function
                                | CallReply.Settled(SettledCallReply.Inline(id, _)) when turn.interrupted ->
                                    Some(SettledCallReply.Inline(id, Outcome.Cancelled))
                                | CallReply.Settled answer -> Some answer
                                | CallReply.Waiting(record, _, _) ->
                                    match tasksById.TryFind record.id with
                                    | Some { state = TaskState.Done outcome } -> finished outcome
                                    | Some {
                                               state = TaskState.Active ActiveTaskState.Approved
                                               name = name
                                           } when name = BuiltInTool.Todo ->
                                        let outcome =
                                            if turn.interrupted then
                                                Outcome.Cancelled
                                            else
                                                HostBuiltIns.todo record.arguments

                                        Some(SettledCallReply.Inline(record.id, outcome))
                                    | Some { state = TaskState.Active _ } -> None
                                    | None -> finished (Outcome.Unknown "The task record is missing.")

                            let rec collect settled =
                                function
                                | [] -> Some(List.rev settled)
                                | (id, reply) :: rest ->
                                    settleReply reply
                                    |> Option.bind (fun reply -> collect ((id, reply) :: settled) rest)

                            match collect [] turn.replies with
                            | None -> false, [], []
                            | Some replies ->
                                let notice = if turn.interrupted then Some "Interrupted." else None

                                let messages, completed, yielded =
                                    try
                                        this.AppendReplies current.id replies notice turn.yieldRequested
                                    finally
                                        runtime.FinishSuspension current.id

                                if turn.interrupted then
                                    runtime.InterruptStep current.id

                                if
                                    yielded
                                    && not turn.interrupted
                                    && store.HasQueued(current.id, requiringStep = true)
                                then
                                    runtime.TryStart(current.id, true) |> ignore

                                not turn.interrupted && not yielded, messages, completed)

        completed |> List.iter publishTask
        messages |> List.iter (Event.MessageAppended >> publish)
        ready, not messages.IsEmpty

    member private _.MaxStopHookBlocks = 3

    member private this.FinishNaturalTurn (current: Session) (turn: AssistantTurn) (cancellation: CancellationToken) =
        task {
            cancellation.ThrowIfCancellationRequested()

            let canBlock =
                runtime.Run(fun () ->
                    not ((runtime.GroupTurn current.id).IsSome)
                    && current.parent.IsNone
                    && isOpen current.id
                    && runtime.StopBlocks current.id < this.MaxStopHookBlocks)

            let! outcome =
                if canBlock then
                    config.stop current (Loop.textOf turn.parts) cancellation
                else
                    Task.FromResult(Ok())

            cancellation.ThrowIfCancellationRequested()

            match outcome with
            | Error reason ->
                let appended =
                    append current.id (MessageBody.Input(Source.System "hook:stop", [ Part.Text reason ]))

                if appended.IsSome then
                    runtime.Run(fun () ->
                        if isOpen current.id && not cancellation.IsCancellationRequested then
                            runtime.IncrementStopBlocks current.id)

                return appended.IsSome
            | Ok() ->
                runtime.Run(fun () -> runtime.ResetStopBlocks current.id)
                return false
        }

    member private this.StepWithTools adapters (current: Session) (cancellation: CancellationToken) =
        task {
            cancellation.ThrowIfCancellationRequested()

            let path = store.Path current.id
            let after = List.tryLast path |> Option.map _.id

            let buildRequest path =
                let view, _, assemble =
                    runtime.Run(fun () -> context.CaptureRequest current adapters)

                let request = assemble path
                context.FreezeInstructions current request
                view, request

            let view, request = buildRequest path
            let window = config.contextWindow current.settings
            let reserved = config.reservedOutput current.settings

            let! prepared =
                if Context.needsCompaction window reserved (Context.estimate view.ReportedInputAnchor request) then
                    task {
                        let candidate =
                            Context.selectMicrocompaction config.retainedResult view.Compaction path

                        let candidateRequest =
                            match candidate with
                            | Some _ ->
                                { request with
                                    messages = Context.applyMicrocompact candidate path
                                }
                            | None -> request

                        let fits =
                            let input = Context.estimate None candidateRequest

                            not (Context.needsCompaction window reserved input)
                            && decimal input + decimal reserved <
                                decimal window * decimal Context.microcompactTargetPercent / 100M

                        match candidate with
                        | Some next when fits ->
                            let pinned =
                                runtime.Run(fun () ->
                                    cancellation.ThrowIfCancellationRequested()

                                    if isOpen current.id then
                                        runtime.SetMicrocompaction(current.id, next)
                                        true
                                    else
                                        false)

                            return if pinned then Some(after, candidateRequest) else None
                        | _ ->
                            let plan = Option.orElse view.Compaction candidate

                            let! compacted =
                                this.CompactHistory current None None candidateRequest.messages plan cancellation

                            return
                                if compacted then
                                    let path = store.Path current.id
                                    Some(List.tryLast path |> Option.map _.id, snd (buildRequest path))
                                else
                                    None
                    }
                else
                    Task.FromResult(Some(after, request))

            match prepared with
            | None -> return false
            | Some(after, request) ->
                cancellation.ThrowIfCancellationRequested()

                let charge invoke =
                    runtime.ChargeTurn(store, current.id, cancellation, invoke)

                let groupDelta text =
                    runtime.Run(fun () ->
                        match runtime.GroupTurn current.id with
                        | Some {
                                   wake = wake
                                   post = GroupTurnPost.Unposted
                               } ->
                            store.GroupWakeHandle wake.inputId
                            |> Option.map (fun handle -> Event.GroupDelta(wake.groupId, current.id, handle, text))
                        | _ -> None)
                    |> Option.iter publish

                let! result =
                    task {
                        match! HostModel.stream charge config current after groupDelta request cancellation with
                        | Error error when error.kind = ProviderErrorKind.ContextLimit && not error.started ->
                            let plan = (context.ContextView current.id).Compaction

                            let! compacted =
                                this.CompactHistory current None None request.messages plan cancellation

                            if compacted then
                                let path = store.Path current.id

                                return!
                                    HostModel.stream
                                        charge
                                        config
                                        current
                                        (List.tryLast path |> Option.map _.id)
                                        groupDelta
                                        (snd (buildRequest path))
                                        cancellation
                            else
                                return Error error
                        | other -> return other
                    }

                match result with
                | Error error ->
                    append current.id (MessageBody.Notice("The model request failed: " + error.message))
                    |> ignore

                    return false
                | Ok turn ->
                    let turn, completion = AssistantTurn.prepare turn

                    let assistant =
                        runtime.Run(fun () ->
                            match store.Session current.id with
                            | Some latest when not latest.closed ->
                                let now = config.clock ()

                                let stored, groupPost =
                                    match completion, runtime.GroupTurn current.id with
                                    | TurnCompletion.Natural, Some active when not cancellation.IsCancellationRequested ->
                                        let posted =
                                            match active.post with
                                            | GroupTurnPost.Published seq
                                            | GroupTurnPost.WaitRequested seq -> Some seq
                                            | _ -> None

                                        let committed =
                                            store.AppendGroupReply(current.id, active.wake.inputId, posted, turn, now)

                                        runtime.SetGroupTurn(
                                            current.id,
                                            { active with
                                                post = GroupTurnPost.Settled
                                            }
                                        )

                                        committed
                                    | _ -> store.Append(current.id, MessageBody.Assistant turn, now), None

                                if
                                    turn.usage.input > 0L
                                    && latest.settings = current.settings
                                    && (context.FrozenInstructions latest).IsSome
                                then
                                    runtime.RecordReportedInput(current.id, stored.message.id)

                                Some(stored, groupPost)
                            | _ -> None)

                    match assistant with
                    | None -> return false
                    | Some(assistant, groupPost) ->
                        match completion with
                        | TurnCompletion.ToolBatch ->
                            return! this.AttachTools adapters current.id turn assistant cancellation
                        | TurnCompletion.Natural ->
                            publish (Event.MessageAppended assistant)
                            groupPost |> Option.iter (Event.GroupMessage >> publish)
                            return! this.FinishNaturalTurn current turn cancellation
                        | TurnCompletion.Incomplete reason ->
                            publish (Event.MessageAppended assistant)

                            append current.id (MessageBody.Notice(AssistantTurn.incompleteNotice reason))
                            |> ignore

                            return false
        }

    member private this.RefreshBinding id (previous: Settings) (next: Settings) =
        if next <> previous then
            runtime.InvalidateBinding id

    member private this.StartClientTurn id (stored: StoredMessage) =
        runtime.StartClientTurn(id, stored.message.id)
        this.StartInput stored

    member this.CreateSession
        (
            settings: Settings,
            ?title: string,
            ?id: SessionId,
            ?selector: string,
            ?preparedInstructionLength: int,
            ?budget: int64,
            ?activatedTools: Set<string>
        ) =
        runtime.Admit(fun () ->
            store.CreateSession(
                settings,
                SessionLineage.Root selector,
                title,
                now (),
                ?id = id,
                ?budget = budget,
                ?activatedTools = activatedTools
            )
            |> Result.map (fun current ->
                preparedInstructionLength
                |> Option.iter (InstructionSnapshot.PreparedLength >> context.CacheInstructions current)

                current))

    member internal this.CreateRootInput
        (settings, id, selector, title, budget, stage: SessionStaging, source, parts, client, requireIdle, length)
        =
        stage.Flush()

        runtime.Admit(fun () ->
            let attached = requireIdle && source = Source.User

            store.CreateRootInput(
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
                context.CacheInstructions session (InstructionSnapshot.PreparedLength length)

                if attached then
                    this.StartClientTurn id stored
                elif source = Source.User then
                    this.Wake id

                stored))

    member internal this.CreateRootFork(settings, id, selector, title, activated, source, messages, length) =
        use stage = store.StageSession()
        stage.CopyForkFiles(store.SessionDirectory source, messages)

        runtime.Admit(fun () ->
            store.CreateRootFork(settings, id, selector, title, activated, now (), stage, messages)
            |> Result.map (fun session ->
                context.CacheInstructions session (InstructionSnapshot.PreparedLength length)
                session))

    member private this.PrivateSession(id) =
        if (store.GroupOf id).IsSome then
            Error "This Session belongs to a Group; post in the Group instead."
        else
            Ok()

    member this.Send(id, parts: Part list, ?client: ClientRequest) =
        runtime.Admit(fun () ->
            this.PrivateSession id
            |> Result.bind (fun () -> requireOpen id)
            |> Result.bind (fun _ -> store.Queue(id, MessageBody.Input(Source.User, parts), now (), ?client = client))
            |> Result.map (fun stored ->
                if stored.queued then
                    if not (runtime.HasClientTurn id) then
                        runtime.ResetStopBlocks id

                    this.Wake id

                stored))

    member this.SendWhenIdle(id, source, parts, client, binding, budget) =
        runtime.Admit(fun () ->
            let busy = shutdown.IsCancellationRequested || not (runtime.IsIdle id)

            this.PrivateSession id
            |> Result.bind (fun _ ->
                store.QueueWhenIdle(id, MessageBody.Input(source, parts), now (), client, binding, budget, busy))
            |> Result.map (fun (stored, admitted) ->
                admitted
                |> Option.iter (fun (previous, next) ->
                    this.RefreshBinding id previous.settings next

                    if budget.IsSome then
                        runtime.BudgetChanged previous.root

                    match source with
                    | Source.System _ -> ()
                    | Source.User -> this.StartClientTurn id stored
                    | _ ->
                        runtime.ResetStopBlocks id
                        this.Wake id)

                stored))

    member this.SendContext(id, source: Source, parts: Part list, ?client: ClientRequest) =
        runtime.Admit(fun () ->
            this.PrivateSession id
            |> Result.bind (fun () -> requireOpen id)
            |> Result.bind (fun _ -> store.Queue(id, MessageBody.Input(source, parts), now (), ?client = client)))

    member this.Interrupt(id: SessionId, ?input: MessageId) =
        runtime.AdmitLifecycle(
            (),
            fun () ->
                let pending =
                    runtime.Run(fun () ->
                        runtime.BeginInterrupt(id, input)
                        |> Option.map (fun token -> token, this.InterruptSuspended id))

                match pending with
                | Some(_, Some stops) ->
                    // ResumeTurn needs the step token to settle the interrupted tool replies.
                    stops |> List.iter (fun stop -> stop ())
                    this.Wake id
                | Some(token, None) -> token |> Option.iter cancel
                | None -> ()
        )

    /// Swaps the catalog and returns a drain for work that still owns retired adapters.
    member _.ReplaceToolSnapshot(retired: ToolSpec list, replace: unit -> 'T) =
        let isRetired spec =
            retired |> List.exists (fun previous -> obj.ReferenceEquals(previous, spec))

        let draining () =
            runtime.Run(fun () ->
                if runtime.Stopped then
                    [||]
                else
                    [|
                        for adapters, completion in runtime.ToolStepValues() do
                            if adapters |> Map.exists (fun _ adapter -> isRetired adapter.spec) then
                                yield completion.Task :> Task

                        for _, turn in runtime.Suspensions() do
                            if
                                turn.replies
                                |> List.exists (function
                                    | _, CallReply.Waiting(_, _, Some adapter) -> isRetired adapter.spec
                                    | _ -> false)
                            then
                                yield turn.settled.Task :> Task

                        for spec, completion in runtime.AdapterTaskValues() do
                            if isRetired spec && not completion.IsCompleted then
                                yield completion
                    |])

        let replacement = runtime.RequireAdmission replace

        let drained =
            task {
                let mutable active = draining ()

                // A step can transfer an adapter to a suspended turn or background task while it drains.
                while active.Length > 0 do
                    // Each worker reports its own failure. This wait tracks only adapter ownership.
                    do! (Task.WhenAll active).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing)
                    active <- draining ()
            }

        (drained :> Task), replacement

    /// Synchronizes selected tools and invalidates the Session's instructions at the next safe point.
    member this.SyncTools(id: SessionId, change: Set<string> -> Set<string>) =
        runtime.Admit(
            false,
            fun () ->
                if isOpen id && runtime.DeferToolChange(id, change) then
                    true
                else
                    syncTools id change
        )

    member internal this.SyncRootTools(change: Set<string> -> Set<string>) =
        store.OpenRootSessions()
        |> List.choose (fun session ->
            if this.SyncTools(session.id, change) then
                Some session.id
            else
                None)

    member this.Bind(id: SessionId, change: Settings -> Result<Settings, string>) =
        runtime.AdmitLifecycle(fun () ->
            runtime.Run(fun () ->
                requireOpen id
                |> Result.bind (fun current ->
                    change current.settings
                    |> Result.bind (fun next ->
                        let directoryChanged = next.workspace <> current.settings.workspace
                        let modeChanged = next.mode <> current.settings.mode

                        let enteringPlan = modeChanged && next.mode = PermissionMode.Plan

                        if enteringPlan && (isStepping id || runtime.HasSuspendedTurn id) then
                            Error "Stop the current turn before entering Plan mode."
                        elif directoryChanged && runtime.HasSuspendedTurn id then
                            Error "Finish the waiting turn before changing the working directory."
                        else
                            store.Bind(id, fun _ -> next)
                            |> Result.map (fun () -> this.RefreshBinding id current.settings next)))))

    member this.Answer(id: TaskId, allow: bool, ?beforeApprove: unit -> Result<unit, string>) =
        let answer =
            runtime.AdmitLifecycle(fun () ->
                let prompt =
                    runtime.Run(fun () ->
                        match store.Task id with
                        | Some({
                                   state = (TaskState.Active(ActiveTaskState.WaitingForPermission directory))
                               } as task) ->
                            requireOpen task.session
                            |> Result.bind (fun current ->
                                if allow && current.settings.directory <> directory then
                                    Error "The working directory changed after this permission prompt opened."
                                elif allow && not (onBranch task.session task.turn) then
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
                        runtime.Run(fun () ->
                            let next =
                                if allow then
                                    (TaskState.Active ActiveTaskState.Approved)
                                else
                                    TaskState.Done(Outcome.Denied "The user denied this call.")

                            store.SetTaskState(id, next, now ()) |> ignore

                            let announced =
                                TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                            runtime.BeginPromptNotification(id, announced)
                            task, announced))))

        answer
        |> Result.map (fun (task, announced) ->
            try
                publishTask id
            finally
                runtime.Run(fun () ->
                    runtime.FinishPromptNotification id

                    try
                        this.Wake task.session
                    finally
                        announced.SetResult()))

    /// Answers an open `ask_user` question and wakes its issuing turn.
    member this.Respond(id: TaskId, text: string) =
        let outcome = Outcome.Returned [ Part.Text("The user answered: " + text) ]

        runtime.Admit(fun () ->
            match store.Task id with
            | Some({
                       state = (TaskState.Active ActiveTaskState.WaitingForAnswer)
                   } as task) ->
                requireOpen task.session
                |> Result.map (fun _ ->
                    store.SetTaskState(id, TaskState.Done outcome, now ()) |> ignore
                    runtime.RecordToolOutcome(task.session, outcome)
                    task)
            | _ -> Error "No question is open for that task.")
        |> Result.map (fun task ->
            publishTask id
            this.Wake task.session)

    member this.StopTask(id: TaskId) =
        runtime.AdmitLifecycle((), fun () -> this.StopTaskCore id)

    member private this.CloseSubtree(id: SessionId, ?condition: Session -> bool, ?seal) =
        runtime.AdmitLifecycle(
            [],
            fun () ->
                let seals, notices, groups =
                    runtime.Run(fun () ->
                        match store.Session id with
                        | Some current when defaultArg condition (fun _ -> true) current ->
                            let active = subtree current |> List.filter openOrActive
                            let closed = active |> List.filter (fun child -> not child.closed) |> List.map _.id

                            let notices =
                                if closed.IsEmpty then
                                    []
                                else
                                    store.CloseSessions(closed, now ())

                            let seal = defaultArg seal (this.SealStopped true)
                            let seals = active |> List.map (fun s -> s.id, seal s.id)
                            clearClosed closed
                            seals, notices, closed |> List.choose store.GroupOf |> List.distinct
                        | _ -> [], [], [])

                notices |> List.iter (Event.GroupMessage >> publish)
                groups |> List.iter (fun group -> publish (Event.GroupUpdated(group, [])))
                seals |> List.iter (fst >> this.StopClosed)
                seals
        )

    member this.Close(id) = this.CloseSubtree(id) |> ignore

    member this.Delete(id: SessionId, force: bool) : Task<Result<SessionId list, DeleteSessionError>> =
        let stopping =
            runtime.AdmitLifecycle(
                Error DeleteSessionError.Stopping,
                fun () ->
                    let target = runtime.Run(fun () -> store.Session id |> Option.map subtree)

                    match target with
                    | None -> Error DeleteSessionError.NotFound
                    | Some sessions ->
                        let rewind =
                            sessions |> List.tryPick (fun session -> runtime.RewindCompletion session.id)

                        match rewind with
                        | Some completion -> Ok(Choice1Of2 completion)
                        | None when sessions |> List.exists (fun session -> runtime.IsDeleting session.id) ->
                            Error DeleteSessionError.Stopping
                        | None when not force && List.exists openOrActive sessions ->
                            Error DeleteSessionError.ActiveSubtree
                        | None ->
                            worktrees.CheckDeleteBorrowers sessions
                            |> Result.mapError DeleteSessionError.StorageFailure
                            |> Result.map (fun () ->
                                let ids =
                                    if force then
                                        this.CloseSubtree id |> ignore
                                        // Closing can capture a child created after the initial subtree read.
                                        id :: (store.Descendants id |> List.map _.id)
                                    else
                                        sessions |> List.map _.id

                                let finished =
                                    TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                                runtime.BeginLifecycle(ids, finished.Task, false)
                                Choice2Of2(ids, finished))
            )

        task {
            match stopping with
            | Error refusal -> return Error refusal
            | Ok(Choice1Of2 rewind) ->
                do! rewind
                return! this.Delete(id, force)
            | Ok(Choice2Of2(ids, finished)) ->
                let pending () = runtime.PendingWorkSnapshot ids

                try
                    do! Task.Yield()

                    let! idle = SessionCoordinator.WaitForIdle(Some(TimeSpan.FromSeconds 5.), pending)

                    if not idle then
                        return Error DeleteSessionError.Stopping
                    else
                        let marked = Set.ofList ids

                        let checkIdle () =
                            match store.Session id with
                            | None -> Error DeleteSessionError.NotFound
                            | Some current when
                                subtree current
                                |> List.exists (fun child ->
                                    not (marked.Contains child.id)
                                    || openOrActive child
                                    || runtime.HasPendingWork(child.id))
                                ->
                                Error DeleteSessionError.Stopping
                            | Some _ -> Ok()

                        let finalize action =
                            runtime.AdmitLifecycle(
                                Error DeleteSessionError.Stopping,
                                fun () -> runtime.Run(fun () -> checkIdle () |> Result.map action)
                            )

                        match finalize (fun () -> store.OwnedWorktrees ids) with
                        | Error refusal -> return Error refusal
                        | Ok trees ->
                            match! worktrees.ReclaimForDelete(trees, marked, shutdown.Token) with
                            | Error reason -> return Error(DeleteSessionError.StorageFailure reason)
                            | Ok reclaimed ->
                                return
                                    finalize (fun () -> ())
                                    |> Result.bind (fun () ->
                                        store.DeleteDirectories ids
                                        |> Result.mapError (fun failure ->
                                            DeleteSessionError.StorageFailure failure.Message))
                                    |> Result.bind (fun () ->
                                        finalize (fun () ->
                                            let deleted = store.DeleteRows(id, now (), reclaimed = reclaimed)
                                            clearClosed deleted
                                            deleted))
                finally
                    runtime.EndLifecycle(ids, finished)
        }

    member this.Rewind(id: SessionId, head: MessageId option, ?expectedHead: MessageId option) =
        let failures = ResizeArray<exn>()

        let attempt action =
            try
                action ()
            // boundary: After the rewind commits, each settlement must run before returning the first failure.
            with failure ->
                failures.Add failure

        let prepared =
            runtime.AdmitLifecycle(fun () ->
                runtime.Run(fun () ->
                    requireOpen id
                    |> Result.bind (fun session ->
                        let subtree = subtree session

                        if
                            subtree
                            |> List.exists (fun member_ -> (runtime.RewindCompletion member_.id).IsSome)
                        then
                            Error "The Session subtree has a rewind in progress."
                        elif subtree |> List.exists (fun member_ -> runtime.IsDeleting member_.id) then
                            Error "The Session subtree has a deletion in progress."
                        elif not (runtime.IsIdle id) then
                            Error "Stop the Session before rewinding it."
                        elif expectedHead |> Option.exists ((<>) session.head) then
                            Error "The active conversation changed. Open rewind again."
                        else
                            store.RewindInputs(id, head)
                            |> Result.map (fun (branch, detached) ->
                                let kept = Set.ofList branch

                                let abandonedChildren =
                                    store.DirectChildren id
                                    |> List.filter (fun child ->
                                        match child.lineage with
                                        | SessionLineage.Child(_, turn) ->
                                            not (kept.Contains turn)
                                            || (store.AgentInputs child.id
                                                |> List.exists (fun (_, origin) ->
                                                    origin |> Option.exists (kept.Contains >> not)))
                                        | SessionLineage.Root _ -> false)

                                let closed =
                                    abandonedChildren
                                    |> List.filter (fun child -> not child.closed)
                                    |> List.map _.id

                                let notices =
                                    store.CloseSessions(
                                        closed,
                                        now (),
                                        rewind = (id, head, detached, abandonedChildren |> List.map _.id)
                                    )

                                let finished =
                                    TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                                runtime.BeginLifecycle(id :: closed, finished.Task, true)

                                for session in closed do
                                    attempt (fun () -> (this.SealStopped true) session |> ignore)

                                attempt (fun () -> runtime.ClearSessionProgress id)
                                attempt (fun () -> publish (Event.SessionCleared id))
                                attempt (fun () -> clearClosed closed)

                                let stops = ResizeArray<unit -> Task>()

                                let mutable unfinished = []
                                attempt (fun () -> unfinished <- store.UnfinishedTasks id)

                                for task in unfinished do
                                    if not (kept.Contains task.turn) then
                                        attempt (fun () ->
                                            stops.Add(this.PrepareStop (TaskRecord.toTask task) false))

                                let mutable group = None
                                attempt (fun () -> group <- store.GroupOf id)
                                closed, stops, notices, group, finished))))

        task {
            match prepared with
            | Error reason -> return Error reason
            | Ok(closed, stops, notices, group, finished) ->
                try
                    for notice in notices do
                        attempt (fun () -> publish (Event.GroupMessage notice))

                    group
                    |> Option.iter (fun id -> attempt (fun () -> publish (Event.GroupUpdated(id, []))))

                    // Cancellation callbacks can call the host. The completion fences deletion without either host gate.
                    for stop in stops do
                        try
                            do! stop ()
                        // boundary: Collect cancellation failures and finish the remaining stops.
                        with failure ->
                            failures.Add failure

                    for session in closed do
                        attempt (fun () -> this.StopClosed session)

                    attempt (fun () -> runtime.Run(fun () -> store.TryMarkClean(id, Recovery.plan)))
                    attempt (fun () -> publish (Event.SessionChanged id))

                    if failures.Count > 0 then
                        let primary = failures[0]

                        if failures.Count > 1 then
                            primary.Data["Rewind settlement"] <- AggregateException(Seq.skip 1 failures)

                        ExceptionDispatchInfo.Throw primary

                    return Ok()
                finally
                    runtime.EndLifecycle(id :: closed, finished)
        }

    member this.SideQuestion(id: SessionId, question: string, cancellation: CancellationToken) =
        let run (current: Session) view assemble path (token: OperationCancellation) =
            token.Run(
                (fun () ->
                    task {
                        try
                            try
                                token.Token.ThrowIfCancellationRequested()

                                let charge invoke =
                                    runtime.ChargeTurn(store, id, token.Token, invoke)

                                return!
                                    HostModel.sideQuestion
                                        charge
                                        config
                                        current
                                        question
                                        view
                                        (assemble path)
                                        token.Token
                            with :? OperationCanceledException when token.IsCancellationRequested ->
                                return Error "The side question was cancelled or timed out."
                        finally
                            this.PublishStepRelease id ignore (fun _ ->
                                if runtime.EndStep(id, not shutdown.IsCancellationRequested && isOpen id, false) then
                                    this.ScheduleLoop id false None)
                    }),
                preserveCancelledResult = Result.isError
            )

        runtime.Admit(
            Task.FromResult(Error "The host is stopping."),
            fun () ->
                let admitted =
                    requireOpen id
                    |> Result.bind (fun current ->
                        if shutdown.IsCancellationRequested then
                            Error "The host is stopping."
                        elif (store.GroupOf id).IsSome then
                            Error "This Session belongs to a Group; post in the Group instead."
                        elif budgetSpent current then
                            Error "The Session budget is spent."
                        elif
                            not (runtime.IsIdle id)
                            || store.HasQueued id
                            || not (store.UnfinishedTasks id).IsEmpty
                        then
                            Error "Side questions require an idle Session."
                        else
                            let path = store.Path id

                            let pendingInput =
                                match List.tryLast path with
                                | Some { body = MessageBody.Input _ } -> true
                                | _ -> false

                            if pendingInput || not (Loop.completeToolHistory path) then
                                Error "The Session has unfinished main work."
                            else
                                let view, _, assemble = context.CaptureRequest current (catalog.Adapters current)

                                let source =
                                    CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token, cancellation)

                                source.CancelAfter(TimeSpan.FromSeconds 60.)
                                let token = OperationCancellation source
                                runtime.TryStart(id, false) |> ignore
                                runtime.InstallStepCancellation(id, token)

                                let worker =
                                    Task.Run<Result<string, string>>(fun () ->
                                        run current view.ReportedInputAnchor assemble path token)

                                runtime.Track(id, worker)
                                Ok worker)

                match admitted with
                | Ok worker -> worker
                | Error reason -> Task.FromResult(Error reason)
        )

    /// Summarizes the active path now, as the loop does near the context limit. It occupies the Session
    /// like a step, so Interrupt stops it and input waits for it; a busy Session is refused.
    member this.Compact(id: SessionId, ?focus: string) =
        runtime.Admit(fun () ->
            match requireOpen id with
            | Error message -> Error message
            | Ok current when budgetSpent current -> Error "The Session budget is spent."
            | Ok _ when not (runtime.IsIdle id) || not (runtime.TryStart(id, false)) ->
                Error "The Session is busy; interrupt it or wait before compacting."
            | Ok current ->
                let token =
                    OperationCancellation(CancellationTokenSource.CreateLinkedTokenSource shutdown.Token)

                runtime.InstallStepCancellation(id, token)

                let run () =
                    token.Run(fun () ->
                        task {
                            try
                                try
                                    token.Token.ThrowIfCancellationRequested()

                                    match store.Path id with
                                    | [] -> ()
                                    | path ->
                                        let view, _, assemble =
                                            runtime.Run(fun () ->
                                                context.CaptureRequest current (catalog.Adapters current))

                                        let request = assemble path

                                        let prompt =
                                            HostModel.compactionPrompt
                                                config
                                                current
                                                (HostModel.withFocus focus Loop.compactionInstructions)

                                        let candidate =
                                            { request with
                                                messages = request.messages @ [ prompt ]
                                            }

                                        let window = config.contextWindow current.settings
                                        let reserved = config.reservedOutput current.settings

                                        let prefixRequest =
                                            if
                                                Context.needsCompaction
                                                    window
                                                    reserved
                                                    (Context.estimate view.ReportedInputAnchor candidate)
                                            then
                                                None
                                            else
                                                token.Token.ThrowIfCancellationRequested()
                                                context.FreezeInstructions current request
                                                Some candidate

                                        let! _ =
                                            this.CompactHistory
                                                current
                                                focus
                                                prefixRequest
                                                request.messages
                                                view.Compaction
                                                token.Token

                                        ()
                                with
                                | :? OperationCanceledException when token.IsCancellationRequested ->
                                    if not shutdown.IsCancellationRequested then
                                        append id (MessageBody.Notice "Compaction interrupted.") |> ignore
                                // boundary: A failed compaction stops with a visible notice; other Sessions continue.
                                | failure ->
                                    append id (MessageBody.Notice("Compaction failed: " + failure.Message))
                                    |> ignore
                            finally
                                this.FinishStep id token false true
                        })

                runtime.Track(id, Task.Run(fun () -> run () :> Task))
                Ok())

    static member Start
        (store: Store, config: HostConfig, ?shutdownDrainWait: TimeSpan, ?cancellation: CancellationToken)
        =
        let host =
            new Host(
                store,
                config,
                defaultArg shutdownDrainWait (TimeSpan.FromSeconds 5.),
                defaultArg cancellation CancellationToken.None
            )

        try
            host.StartScheduling()
            host
        with failure ->
            try
                host.ShutdownAsync().GetAwaiter().GetResult()
            // boundary: Keep the startup failure and retain any cleanup failure for diagnostics.
            with cleanup ->
                failure.Data["Host shutdown"] <- cleanup

            reraise ()

    member private this.StartScheduling() = runtime.Run this.WakeReady

    static member BuiltInTools = HostTools.builtins
    static member AutomaticToolNames = BuiltInTool.automatic

    member internal _.Runtime = runtime

    member this.CreateGroup(id, title, members: GroupMemberEdit list) =
        this.CreatePreparedGroup(id, title, fun () -> members)

    member internal _.CreatePreparedGroup(id, title, prepare: unit -> GroupMemberEdit list) =
        runtime.Admit(fun () ->
            let members = prepare ()

            checkAttach members (fun () ->
                store.CreateGroup(id, title, members, now ())
                |> Result.map (fun row ->
                    for m in row.members do
                        runtime.InvalidateBinding m.sessionId

                    row)))
        |> Result.map (fun (row: GroupRecord) ->
            publish (
                Event.GroupUpdated(id, List.map (fun (member_: GroupMemberRecord) -> member_.sessionId) row.members)
            )

            row)

    member private this.RevokeGroupTurns(group, revoked) =
        for id, turn in runtime.GroupTurns() do
            if turn.wake.groupId = group && revoked turn.wake.inputId then
                this.Interrupt(id, input = turn.wake.inputId)
                runtime.ReleaseGroupTurn id |> ignore

    member this.EditGroup(id, edit: GroupEdit) =
        this.EditPreparedGroup(id, fun () -> edit)

    member internal this.EditPreparedGroup(id, prepare: unit -> GroupEdit) =
        runtime.AdmitLifecycle(fun () ->
            runtime.Run(fun () ->
                let edit = prepare ()

                checkAttach edit.members (fun () ->
                    let eligible (group: GroupRecord) =
                        group.members
                        |> Seq.choose (fun m ->
                            if not group.archived && not m.muted then
                                Some m.sessionId
                            else
                                None)
                        |> Set.ofSeq

                    let before = store.GetGroup id
                    let beforeEligible = before |> Option.map eligible |> Option.defaultValue Set.empty

                    let members (group: GroupRecord) =
                        group.members |> Seq.map _.sessionId |> Set.ofSeq

                    store.EditGroup(id, edit, now ())
                    |> Result.map (fun (row, notices) ->
                        let afterEligible = eligible row

                        Set.union (beforeEligible - afterEligible) (afterEligible - beforeEligible)
                        |> Set.iter runtime.InvalidateBinding

                        this.RevokeGroupTurns(id, store.OwnsGroupWake >> not)

                        for change in edit.members do
                            match change with
                            | GroupMemberEdit.Remove sid -> runtime.PreferOrdinary(sid, false)
                            | _ -> ()

                        let oldMembers = before |> Option.map members |> Option.defaultValue Set.empty
                        let newMembers = members row
                        let changed = Set.union (oldMembers - newMembers) (newMembers - oldMembers)
                        row, notices, Set.toList changed)))
            |> Result.map (fun (row, notices, changed) ->
                notices |> List.iter (Event.GroupMessage >> publish)
                publish (Event.GroupUpdated(id, changed))
                row))

    member this.DeleteGroup(id) =
        runtime.AdmitLifecycle(fun () ->
            runtime.Run(fun () ->
                let members = store.GetGroup id |> Option.map _.members |> Option.defaultValue []

                store.DeleteGroup(id, now ())
                |> Result.map (fun () ->
                    for m in members do
                        runtime.InvalidateBinding m.sessionId
                        runtime.PreferOrdinary(m.sessionId, false)

                    this.RevokeGroupTurns(id, fun _ -> true)
                    members |> List.map _.sessionId))
            |> Result.map (fun members -> publish (Event.GroupDeleted(id, members))))

    member this.PostGroupMessage(id, content, dispatch, ?postId) =
        runtime.Admit(fun () -> store.PostGroupMessage(id, None, content, dispatch, now (), ?postId = postId))
        |> Result.map this.AnnouncePost

    member this.ContinueGroup(id) =
        runtime.Admit(fun () -> store.ContinueGroup(id, now ()))
        |> Result.map (fun sid ->
            try
                publish (Event.GroupUpdated(id, []))
            finally
                this.Wake sid)

    member _.GroupHistory(id, after, limit) = store.GroupHistory(id, after, limit)
    member _.GroupPendingWakes(id) = store.GroupPendingWakes id
    member _.GetGroup(id) = store.GetGroup id
    member _.ListGroups() = store.ListGroups()

    member _.GroupSummariesFrom(cursor, query, limit) =
        store.GroupSummariesFrom(cursor, query, limit)

    member _.GroupOf(id) = store.GroupOf id

    member internal _.GroupActivity() =
        runtime.Run(fun () ->
            runtime.Stepping,
            runtime.GroupTurns()
            |> Array.choose (fun (_, turn) ->
                if turn.post = GroupTurnPost.Settled then
                    None
                else
                    Some turn.wake.inputId)
            |> Set.ofArray)

    member _.IsGroupTurnActive(id) =
        runtime.Run(fun () ->
            runtime.GroupTurn id
            |> Option.exists (fun turn -> turn.post <> GroupTurnPost.Settled))

    member _.NewRootAdapters(settings) =
        catalog.RootAdapters settings |> Map.values |> List.ofSeq

    member _.NewRootTools(settings, activatedTools) =
        HostTools.offered config false None (catalog.RootAdapters settings) settings activatedTools

    member _.SessionAdapters(session) =
        catalog.Adapters session |> Map.values |> Seq.toList

    member _.UnavailableBuiltInTools(?session: Session) =
        let member_ = session |> Option.bind (fun s -> store.GroupMember s.id)

        [
            yield BuiltInTool.ToolSearch
            for spec in HostTools.builtins do
                if not (HostTools.available member_ spec.name) then
                    yield spec.name
            if session |> Option.exists (fun s -> s.parent.IsSome) then
                yield! BuiltInTool.delegation
        ]

    member _.RuntimeMetrics() =
        let running, pending = taskRunner.Counts
        startedAt, running, pending, config.maxTasks

    member _.SessionMetrics(id: SessionId) : int * int = runtime.Metrics id

    member _.InstructionLength(current: Session) = context.InstructionLength current

    member _.EstimateContext(current: Session, path: Message list, ?preparedInstructionLength: int) =
        context.EstimateContext preparedInstructionLength current path

    member _.EstimateCachedContext(current: Session, path: Message list) =
        context.EstimateCachedContext current path

    /// Observe the committed Session and scheduling state together, using the cached instruction length by default.
    member _.ObserveSession(id: SessionId, ?liveInstructions: bool) =
        context.ObserveSession id (defaultArg liveInstructions false)

    member internal _.CachedObservationCount = context.CachedObservationCount

    member _.ContextBreakdown(id: SessionId) =
        context.InspectHead id
        |> Option.map (fun (preview, adapters) ->
            Context.breakdown
                (fun name ->
                    adapters.TryFind name
                    |> Option.bind (fun adapter ->
                        if adapter.kind = ToolKind.External then
                            Some(ToolSearch.server adapter)
                        else
                            adapter.source.Group))
                preview)

    member _.PreviewRequest(id: SessionId) =
        context.InspectHead id |> Option.map fst

    member internal _.BusyWorktrees = worktrees.BusyIds

    member internal _.SteppingSessions = runtime.Stepping

    member _.IsStepping(id: SessionId) : bool = isStepping id

    /// The derived display state of a Session, or None when it does not exist.
    member _.State(id: SessionId, ?rootOnly: bool) =
        store.Session id
        |> Option.filter (fun current -> not (defaultArg rootOnly false) || current.parent.IsNone)
        |> Option.map (fun current -> SessionState.derive current (store.UnfinishedTasks id) (isStepping id))

    /// Whether a Session is running or waiting for the user. A supervisor stays alive while true.
    member _.Busy() =
        runtime.Run(fun () ->
            runtime.IsBusy
            || worktrees.HasPending()
            || store.HasGroupWakes()
            || store.HasUnfinishedTasks())

    member _.SetBudget(id, budget) =
        runtime.RequireAdmission(fun () -> store.SetBudget(id, budget) |> Option.iter runtime.BudgetChanged)

    member _.AwaitClosedWorktree(id) =
        runtime.Admit(
            Task.FromResult(Error "The host is stopping."),
            fun () ->
                match store.Session id with
                | Some {
                           closed = true
                           settings = {
                                          workspace = Workspace.Worktree(wt, WorkspaceAccess.ReadWrite)
                                      }
                       } ->
                    task {
                        let! result = worktrees.Seal(wt, runtime.PendingWorkSnapshot [ id ])
                        return Result.map Some result
                    }
                | Some { closed = true } -> Task.FromResult(Ok None)
                | _ -> Task.FromResult(Error "The Session must be closed before sealing.")
        )

    member internal _.AcquireWorktree id path (ct: CancellationToken) =
        runtime.Admit(
            Task.FromResult(Error "The host is stopping."),
            fun () ->
                task {
                    use linked = CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token, ct)
                    return! worktrees.Acquire(id, path, linked.Token)
                }
        )

    member _.ListWorktrees() = store.ListWorktrees()
    member _.OpenWorktreeBorrowerCount(id) = store.OpenWorktreeBorrowerCount id

    member _.ApplyWorktree
        (id: string, targetDir: string, reclaim: bool, cancellation: CancellationToken)
        : Task<Result<WorktreeRecord * string, string>> =
        runtime.AdmitLifecycle(
            Task.FromResult(Error "The host is stopping."),
            fun () ->
                worktrees.Apply(
                    id,
                    targetDir,
                    reclaim,
                    cancellation,
                    onReclaimed = fun row -> row.ownerSession |> Option.iter (Event.SessionChanged >> publish)
                )
        )

    member _.ReclaimWorktree(id, ct, ?verify, ?onRefused) =
        let completed (row: WorktreeRecord) =
            row.ownerSession |> Option.iter (Event.SessionChanged >> publish)

        runtime.AdmitLifecycle(
            Task.FromResult(Error "The host is stopping."),
            fun () -> worktrees.Reclaim(id, ct, ?verify = verify, ?onRefused = onRefused, onCompleted = completed)
        )

    /// Drains accepted steps, including approved calls, until only background work or user prompts remain.
    member _.WhenStepsIdle(timeout: TimeSpan) =
        SessionCoordinator.WaitForIdle(
            Some timeout,
            fun () ->
                runtime.Run(fun () ->
                    if runtime.Stepping.IsEmpty then
                        [|
                            for published in runtime.Publications() do
                                yield published.Task :> Task

                            for id, turn in runtime.Suspensions() do
                                let pending =
                                    turn.replies
                                    |> List.choose (function
                                        | _, CallReply.Waiting(record, _, _) ->
                                            match runtime.PromptNotification record.id with
                                            | Some announced -> Some(announced.Task :> Task)
                                            | _ ->
                                                match taskRunner.TryGet record.id with
                                                | true, (_, completed) -> Some completed
                                                | _ -> None
                                        | _ -> None)

                                if not pending.IsEmpty then
                                    yield! pending
                                elif
                                    not turn.settled.Task.IsCompleted
                                    && (store.UnfinishedTasks id
                                        |> List.exists (_.state >> ActiveTaskState.isWaiting)
                                        |> not)
                                then
                                    yield turn.settled.Task :> Task
                        |]
                    else
                        [| runtime.StepsIdle.Task :> Task |])
        )

    /// Waits until no Session loop or task of this host is running.
    member _.WhenIdle(timeout: TimeSpan) =
        SessionCoordinator.WaitForIdle(Some timeout, pendingWork)

    /// Stops the host and joins its workers before the caller releases their dependencies.
    member internal _.ShutdownAsync() : Task =
        runtime.TrySeal() |> ignore
        shutdownCompleted.Value

    interface IAsyncDisposable with
        member this.DisposeAsync() = ValueTask(this.ShutdownAsync())

    interface IDisposable with
        member this.Dispose() =
            let completed = this.ShutdownAsync()

            if completed.IsCompleted then
                completed.GetAwaiter().GetResult()
            elif shutdownDrainWait > TimeSpan.Zero then
                use deadline = new CancellationTokenSource()
                let expired = Task.Delay(shutdownDrainWait, deadline.Token)
                let first = Task.WhenAny(completed, expired).GetAwaiter().GetResult()
                deadline.Cancel()

                if Object.ReferenceEquals(first, completed) then
                    completed.GetAwaiter().GetResult()
