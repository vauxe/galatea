namespace Galatea.Agent

open System
open System.Threading
open System.Threading.Tasks

/// Owns Session scheduling, live resources, and publication boundaries over the persistent store.
type Host internal (store: Store, config: HostConfig, shutdownDrainWait: TimeSpan, ?deferStart: bool) as this =
    let startedAt = config.clock ()

    do
        Recovery.recover store (store.RecoveryCandidates()) startedAt
        store.RecoverGroupWakes startedAt
        store.RecoverPrivateChildren startedAt

    let runtime =
        HostRuntime(fun id failure -> config.publish (Event.SessionFault(id, failure.Message)))

    let shutdown, taskRunner =
        let shutdown = new CancellationTokenSource()

        try
            shutdown, new HostTaskRunner(store, config, shutdown.Token, runtime.Owner)
        with _ ->
            shutdown.Dispose()
            runtime.Complete()
            reraise ()

    let worktrees = HostWorktrees(store, config, runtime.Owner)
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
            runtime.RemoveOrdinaryPreference id |> ignore
            runtime.RemoveGroupTurn id |> ignore
            context.ForgetSession id

            match runtime.FindSuspendedTurn id with
            | true, turn ->
                runtime.RemoveSuspendedTurn id |> ignore
                turn.settled.TrySetResult() |> ignore
            | _ -> ()

            runtime.Update(HostState.clearSession id)
            config.onSessionCleared id

    let isStepping id = runtime.State.stepping.Contains id

    let publishTask id =
        store.Task id |> Option.iter (Event.TaskChanged >> publish)

    let loopEntry =
        TaskCompletionSource<SessionId -> OperationCancellation -> bool -> StoredMessage option -> Task>(
            TaskCreationOptions.RunContinuationsAsynchronously
        )

    let scheduleLoop id progressed input =
        let token =
            OperationCancellation(CancellationTokenSource.CreateLinkedTokenSource shutdown.Token)

        runtime.AddStepToken(id, token)

        // Publishing can call back into the host. Wait for the event without holding the host gate.
        let previousPublication =
            match runtime.FindStepPublication id with
            | true, published -> published.Task :> Task
            | _ -> Task.CompletedTask

        runtime.Track(
            id,
            Task.Run(
                Func<Task>(fun () ->
                    token.Run(fun () ->
                        task {
                            do! previousPublication
                            let! run = loopEntry.Task
                            do! run id token progressed input
                        }))
            )
        )

    let wake id =
        runtime.Run(fun () ->
            if
                not shutdown.IsCancellationRequested
                && isOpen id
                && runtime.Transition(HostState.wake id)
            then
                scheduleLoop id false None)

    let wakeReady () =
        for id in store.ReadyGroupSessions() do
            if not (runtime.HasSuspendedTurn id) then
                wake id

    let announcePost (message: GroupMessageRecord, change) =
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
                runtime.Run wakeReady

        message

    let startInput (stored: StoredMessage) =
        let id = stored.message.session
        runtime.Transition(HostState.wake id) |> ignore
        scheduleLoop id false (Some stored)

    /// Queues input and wakes the Session. Input waits for a boundary, so call pairing stays intact.
    let deliver id body =
        runtime.Run(fun () ->
            if isOpen id then
                store.Queue(id, body, now ()) |> Result.defaultWith invalidOp |> ignore
                wake id)

    let onBranch id origin =
        isOpen id && store.IsOnBranch(id, origin)

    let report (task: TaskRecord) outcome =
        runtime.Run(fun () ->
            if onBranch task.session task.turn then
                deliver task.session (MessageBody.Input(Source.Task task.id, Loop.describeOutcome task outcome)))

    let prepareStop (task: TaskRecord) notify =
        let noChange () = Task.CompletedTask

        match task.state, taskRunner.TryGet task.id with
        | TaskState.Done _, _ -> noChange
        | _, (true, (operation, _)) -> operation.Cancel
        | (TaskState.Pending | TaskState.Approved | TaskState.WaitingForPermission _ | TaskState.WaitingForAnswer), _ ->
            store.SetTaskState(task.id, TaskState.Done Outcome.Cancelled, now ()) |> ignore

            fun () ->
                publishTask task.id

                if notify && (TaskState.isWaiting task.state || task.state = TaskState.Approved) then
                    wake task.session
                elif notify && task.name <> BuiltInTool.Todo then
                    report task Outcome.Cancelled

                Task.CompletedTask
        | TaskState.Running, _ -> noChange

    let prepareStopTask record notify =
        let stop = prepareStop record notify
        fun () -> stop () |> ignore

    let interruptSuspended id =
        runtime.Close(fun () ->
            runtime.Run(fun () ->
                runtime.InterruptSuspended id
                |> Option.map (
                    List.choose (function
                        | _, CallReply.Waiting(record, _, _) ->
                            store.Task record.id |> Option.map (fun task -> prepareStopTask task false)
                        | _ -> None)
                )))

    let stopTask (id: TaskId) =
        runtime.Close(fun () ->
            let finish =
                runtime.Run(fun () -> store.Task id |> Option.map (fun task -> prepareStopTask task true))

            finish |> Option.iter (fun stop -> stop ()))

    let stopSession (id: SessionId) =
        runtime.Close(fun () ->
            let token, tasks =
                runtime.Run(fun () ->
                    let token = runtime.BeginInterrupt(id, None) |> Option.flatten
                    runtime.InterruptSuspended id |> ignore
                    token, store.UnfinishedTasks id |> List.map (fun task -> prepareStopTask task true))

            token |> Option.iter cancel

            for stop in tasks do
                stop ())

    let closeChild authorized child =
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

    let runTool =
        HostBuiltIns.runTool
            {
                store = store
                config = config
                runtime = runtime
                catalog = catalog
                worktrees = worktrees
                announcePost = announcePost
                applyChildWorktree = fun id dir reclaim token -> this.ApplyWorktree(id, dir, reclaim, token)
                closeChild = closeChild
                bindChild =
                    fun authorized child request ->
                        runtime.Run(fun () ->
                            if
                                not (authorized ())
                                || not (isOpen child)
                                || not (store.UnfinishedTasks child).IsEmpty
                                || isStepping child
                                || runtime.HasSuspendedTurn child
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
                                        context.ForgetInstructions child
                                        next)))
                        |> Result.map (fun next ->
                            publish (Event.SessionChanged child)
                            next)
                wake = wake
                stopSession = stopSession
                prepareStopTask = prepareStopTask
                belongsTo = belongsTo
                onBranch = onBranch
                isOpen = isOpen
            }

    let launch (current: Session) (record: TaskRecord) origin delivery adapter reviewedTarget yieldTurn =
        if delivery <> TaskDelivery.Suspended then
            runtime.Update(HostState.taskStarted record.id (delivery = TaskDelivery.Background))

        let canRun () = onBranch current.id origin

        let finished outcome release =
            runtime.Run(fun () ->
                release ()

                match outcome with
                | None ->
                    if delivery = TaskDelivery.Suspended then
                        match runtime.FindSuspendedTurn current.id with
                        | true, turn ->
                            // Release adapter waiters and wake the parked loop to finish its client or Group turn.
                            turn.settled.TrySetResult() |> ignore
                            wake current.id
                        | _ -> ()

                    runtime.Update(fun state ->
                        { state with
                            tasks = state.tasks.Remove record.id
                        })

                    Report.None
                | Some outcome ->
                    if canRun () then
                        runtime.Update(HostState.recordToolOutcome current.id outcome)

                    if delivery = TaskDelivery.Suspended then
                        wake current.id
                        Report.None
                    else
                        runtime.Transition(HostState.taskFinished record.id outcome))

        let turnCancellation =
            match record.name, runtime.FindStepToken current.id with
            | (BuiltInTool.AgentSpawn | BuiltInTool.AgentManage | BuiltInTool.AgentSend), (true, turn) -> turn.Token
            | _ -> CancellationToken.None

        let completion, worker =
            taskRunner.Start(
                record,
                turnCancellation,
                (fun cancellation ->
                    runtime.Run(fun () ->
                        if not cancellation.IsCancellationRequested && canRun () then
                            store.SetTaskState(record.id, TaskState.Running, config.clock ()) |> ignore
                            true
                        else
                            false)),
                (runTool current origin record adapter reviewedTarget yieldTurn),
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
                report record
            )

        let tracked =
            match adapter with
            | None -> worker
            | Some adapter ->
                runtime.AddAdapterTask(record.id, (adapter.spec, completion))

                task {
                    try
                        do! worker
                    finally
                        runtime.RemoveAdapterTask record.id |> ignore
                }
                :> Task

        runtime.Track(current.id, tracked, taskId = record.id)
        completion

    let compact =
        HostCompaction.compact
            {
                store = store
                config = config
                runtime = runtime
                catalog = catalog
                append = append
                clearContext = context.ClearContext
                offeredTools = context.OfferedTools
                renderPrefix = context.RenderPrefix
                isOpen = isOpen
            }

    let toolturn =
        HostToolTurn(
            {
                store = store
                config = config
                runtime = runtime
                classifier = classifier
                isOpen = isOpen
                launch = launch
                session = session
                publishTask = publishTask
                taskRunner = taskRunner
            }
        )

    let stepWithTools =
        HostModelTurn.stepWithTools
            {
                store = store
                config = config
                runtime = runtime
                isOpen = isOpen
                append = append
                captureRequest = context.CaptureRequest
                freezeInstructions = context.FreezeInstructions
                contextView = context.ContextView
                frozenInstructions = context.FrozenInstructions
                compact = compact
                attachTools = toolturn.AttachTools
            }

    let syncTools id change =
        match store.Session id with
        | Some current when not current.closed ->
            let tools = change current.settings.tools
            context.ForgetInstructions id
            runtime.Update(HostState.invalidateReportedInput id)

            if tools = current.settings.tools then
                true
            else
                store.Bind(id, fun settings -> { settings with tools = tools }) |> Result.isOk
        | _ -> false

    let step (current: Session) cancellation =
        task {
            let completion =
                TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

            let current, adapters =
                runtime.Run(fun () ->
                    let latest = session current.id
                    let adapters = catalog.Adapters latest
                    runtime.AddToolStep(current.id, (adapters, completion))
                    latest, adapters)

            try
                return! stepWithTools adapters current cancellation
            finally
                runtime.Owner.DuringSettlement(fun () ->
                    try
                        let changed =
                            runtime.Run(fun () ->
                                runtime.RemoveToolStep current.id |> ignore

                                match runtime.FindToolChange current.id with
                                | true, change ->
                                    runtime.RemoveToolChange current.id |> ignore
                                    syncTools current.id change
                                | _ -> false)

                        if changed then
                            publish (Event.SessionChanged current.id)
                    finally
                        completion.SetResult())
        }


    let sealStopped recordFailure id =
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

    let deliverChildReport (child: Session) =
        let id = child.id

        let canClose (current: Session) =
            not current.closed
            && not (runtime.HasSuspendedTurn id)
            && not (store.HasPendingChildWork id)
            && (store.Head id |> Option.bind (fun head -> ChildReport.parts head.body)).IsSome

        runtime.Close(fun () ->
            let seal =
                if child.autoClose then
                    this.CloseSubtree(id, condition = canClose, seal = sealStopped false)
                    |> List.tryHead
                else
                    None

            match seal with
            | None -> store.DeliverChildReport(id, now ()) |> Option.iter wake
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
                            parent |> Option.iter wake
                    }
                ))

    let releaseClientTurn id =
        match runtime.FindClientTurn id with
        | true, turn ->
            runtime.RemoveClientTurn id |> ignore
            Some turn
        | _ -> None

    let publishStepRelease id afterRelease settle =
        runtime.Owner.DuringSettlement(fun () ->
            let published =
                TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

            let mutable released = None

            let release () =
                released <- releaseClientTurn id
                released

            try
                try
                    // A concurrent close must publish its recovery records before this turn completes.
                    runtime.Close(fun () ->
                        runtime.Run(fun () ->
                            runtime.RemoveStepToken id |> ignore
                            runtime.AddStepPublication(id, published)
                            settle release))

                    afterRelease ()
                    publish (Event.SessionChanged id)
                finally
                    released
                    |> Option.iter (fun turn -> publish (Event.TurnFinished(id, turn.receipt)))
            finally
                runtime.Run(fun () ->
                    runtime.RemoveStepPublication id |> ignore
                    published.SetResult()))

    let finishStep id (token: OperationCancellation) progressed retryGroup =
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
                                wake ready))

        publishStepRelease id announce (fun release ->
            let suspended = runtime.HasSuspendedTurn id

            match runtime.FindGroupTurn id with
            | true, active when not suspended ->
                let wake = active.wake
                runtime.RemoveGroupTurn id |> ignore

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

            let again =
                runtime.Transition(fun current ->
                    let next, again = HostState.loopEnded id current

                    if open_ && (again || groupWork || (handoff && queued)) then
                        HostState.wake id next
                    else
                        HostState.resetTurnSteps id next, false)

            if again then
                scheduleLoop id progressed None
            elif not shutdown.IsCancellationRequested && isOpen id then
                store.TryMarkClean(id, Recovery.plan))

    let runLoop id (token: OperationCancellation) previouslyProgressed input =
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
                                toolturn.ResumeTurn current

                        progressed <- progressed || resumed

                        if not ready then
                            continuing <- false
                        else
                            let ordinaryFirst () =
                                runtime.HasOrdinaryPreference id && store.HasQueued(id, requiringStep = true)

                            let candidate =
                                if firstIteration && not resumed then
                                    runtime.Run(fun () ->
                                        if runtime.HasClientTurn id || runtime.HasGroupTurn id || ordinaryFirst () then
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
                                            if runtime.HasClientTurn id || runtime.HasGroupTurn id then
                                                []
                                            elif (store.GroupOf id).IsNone then
                                                store.AttachQueued id
                                            elif not firstIteration || resumed then
                                                []
                                            else
                                                let ordinary () =
                                                    let rows = store.AttachQueued id

                                                    if not rows.IsEmpty then
                                                        runtime.RemoveOrdinaryPreference id |> ignore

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
                                                        runtime.SetGroupTurn
                                                            id
                                                            {
                                                                wake = w
                                                                post = GroupTurnPost.Unposted
                                                            }

                                                        runtime.AddOrdinaryPreference id |> ignore
                                                        [ stored ]
                                                    | None -> ordinary ()

                                        runtime.Update(HostState.clearRerun id)

                                        if
                                            attached
                                            |> List.exists (fun stored ->
                                                match stored.message.body with
                                                | MessageBody.Input(Source.User, _) -> true
                                                | _ -> false)
                                        then
                                            runtime.Update(HostState.resetStopBlocks id)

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
                                        runtime.Update(HostState.modelStepped id))

                                progressed <- true
                                let! more = step current token.Token
                                firstIteration <- false
                                continuing <- more
                with
                | :? OperationCanceledException when token.IsCancellationRequested ->
                    retryGroup <- true

                    if not shutdown.IsCancellationRequested then
                        runtime.Transition(fun s -> HostState.interrupt id s, ())

                        match interruptSuspended id with
                        | Some stops ->
                            stops |> List.iter (fun stop -> stop ())
                            wake id
                        | None -> append id (MessageBody.Notice "Interrupted.") |> ignore
                // boundary: A failed step stops this Session's loop with a visible notice; other Sessions continue.
                | failure ->
                    runtime.Transition(fun s -> HostState.interrupt id s, ())

                    append id (MessageBody.Notice("The Session stopped after an internal error: " + failure.Message))
                    |> ignore

                if not shutdown.IsCancellationRequested then
                    let current = session id

                    if current.parent.IsSome && not current.closed then
                        deliverChildReport current
            finally
                finishStep id token progressed retryGroup
        }

    let stopClosed id =
        let token, tasks, changed, messages, released =
            runtime.Run(fun () ->
                let released = if isStepping id then None else releaseClientTurn id
                runtime.Update(HostState.interrupt id)

                let token =
                    match runtime.FindStepToken id with
                    | true, token -> Some token
                    | _ -> None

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

    let control =
        HostControl(
            {
                config = config
                store = store
                worktrees = worktrees
                runtime = runtime
                shutdown = shutdown
                publishTask = publishTask
                cacheInstructions = context.CacheInstructions
                forgetInstructions = context.ForgetInstructions
                requireOpen = requireOpen
                wake = wake
                startInput = startInput
                syncTools = syncTools
                isStepping = isStepping
                clearClosed = clearClosed
                subtree = subtree
                openOrActive = openOrActive
                sealStopped = sealStopped true
                stopClosed = stopClosed
                waitForIdle = fun timeout pending -> HostRuntime.WaitForIdle(Some timeout, pending)
                cancel = cancel
                stopTask = stopTask
                interruptSuspended = interruptSuspended
                isOpen = isOpen
                onBranch = onBranch
                prepareStopTask = prepareStop
                clearContext = context.ClearContext
            }
        )

    let queries =
        HostQueries(
            {
                config = config
                store = store
                runtime = runtime
                shutdown = shutdown
                catalog = catalog
                requireOpen = requireOpen
                wake = wake
                isStepping = isStepping
                isOpen = isOpen
                track = fun id running -> runtime.Track(id, running)
                publishStepRelease = fun id settle -> publishStepRelease id ignore (fun _ -> settle ())
                budgetSpent = budgetSpent
                captureRequest = context.CaptureRequest
                finishStep = fun id token progressed -> finishStep id token progressed true
                freezeInstructions = context.FreezeInstructions
                compact = compact
                append = append
            }
        )

    let checkAttach edits action =
        if
            edits
            |> List.exists (function
                | GroupMemberEdit.Add(GroupMemberSession.Existing id, _, _) ->
                    isStepping id || runtime.HasSuspendedTurn id
                | _ -> false)
        then
            Error "Attaching a Session requires an idle Root."
        else
            action ()


    let invalidateGroupInstructions sid =
        context.ForgetInstructions sid
        runtime.Update(HostState.invalidateReportedInput sid)

    let pendingWork () =
        runtime.Run(fun () ->
            if runtime.Stopped then
                [||]
            else
                Array.concat
                    [
                        runtime.PendingWorkSnapshot()
                        worktrees.Pending()
                        control.PendingLifecycle()
                    ])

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

                        let! _ = HostRuntime.WaitForIdle(None, pendingWork)

                        runtime.Run(fun () ->
                            for turn in runtime.SuspendedTurnValues() do
                                turn.settled.TrySetResult() |> ignore

                            runtime.ClearSuspendedTurns()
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

    let start () =
        try
            runtime.Run wakeReady
            loopEntry.SetResult(fun id token progressed input -> runLoop id token progressed input :> Task)
        with _ ->
            loopEntry.TrySetCanceled() |> ignore
            reraise ()

    do
        if not (defaultArg deferStart false) then
            try
                start ()
            with failure ->
                try
                    runtime.TrySeal() |> ignore
                    shutdownCompleted.Value.GetAwaiter().GetResult()
                // boundary: Keep the constructor failure while recording any error from resource cleanup.
                with cleanup ->
                    failure.Data["Host shutdown"] <- cleanup

                reraise ()

    new(store, config) = new Host(store, config, TimeSpan.FromSeconds 5.)

    member internal _.Start() = start ()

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
                        invalidateGroupInstructions m.sessionId

                    row)))
        |> Result.map (fun (row: GroupRecord) ->
            publish (
                Event.GroupUpdated(id, List.map (fun (member_: GroupMemberRecord) -> member_.sessionId) row.members)
            )

            row)

    member this.EditGroup(id, edit: GroupEdit) =
        this.EditPreparedGroup(id, fun () -> edit)

    member internal _.EditPreparedGroup(id, prepare: unit -> GroupEdit) =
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
                        |> Set.iter invalidateGroupInstructions

                        let revoked =
                            [
                                for KeyValue(sid, { wake = wake }) in runtime.GroupTurnEntries() do
                                    if wake.groupId = id && not (store.OwnsGroupWake wake.inputId) then
                                        yield sid, wake.inputId
                            ]

                        for change in edit.members do
                            match change with
                            | GroupMemberEdit.Remove sid -> runtime.RemoveOrdinaryPreference sid |> ignore
                            | _ -> ()

                        let oldMembers = before |> Option.map members |> Option.defaultValue Set.empty
                        let newMembers = members row
                        let changed = Set.union (oldMembers - newMembers) (newMembers - oldMembers)
                        row, notices, revoked, Set.toList changed)))
            |> Result.map (fun (row, notices, revoked, changed) ->
                for sid, input in revoked do
                    control.Interrupt(sid, Some input)

                notices |> List.iter (Event.GroupMessage >> publish)
                publish (Event.GroupUpdated(id, changed))
                row))

    member _.DeleteGroup(id) =
        runtime.AdmitLifecycle(fun () ->
            runtime.Run(fun () ->
                let members = store.GetGroup id |> Option.map _.members |> Option.defaultValue []

                store.DeleteGroup(id, now ())
                |> Result.map (fun () ->
                    for m in members do
                        invalidateGroupInstructions m.sessionId
                        runtime.RemoveOrdinaryPreference m.sessionId |> ignore

                    (members |> List.map _.sessionId),
                    [
                        for KeyValue(sid, { wake = wake }) in runtime.GroupTurnEntries() do
                            if wake.groupId = id then
                                yield sid, wake.inputId
                    ]))
            |> Result.map (fun (members, revoked) ->
                for sid, input in revoked do
                    control.Interrupt(sid, Some input)

                publish (Event.GroupDeleted(id, members))))

    member _.PostGroupMessage(id, content, dispatch, ?postId) =
        runtime.Admit(fun () -> store.PostGroupMessage(id, None, content, dispatch, now (), ?postId = postId))
        |> Result.map announcePost

    member _.ContinueGroup(id) =
        runtime.Admit(fun () -> store.ContinueGroup(id, now ()))
        |> Result.map (fun sid ->
            try
                publish (Event.GroupUpdated(id, []))
            finally
                wake sid)

    member _.GroupHistory(id, after, limit) = store.GroupHistory(id, after, limit)
    member _.GroupPendingWakes(id) = store.GroupPendingWakes id
    member _.GetGroup(id) = store.GetGroup id
    member _.ListGroups() = store.ListGroups()

    member _.GroupSummariesFrom(cursor, query, limit) =
        store.GroupSummariesFrom(cursor, query, limit)

    member _.GroupOf(id) = store.GroupOf id

    member internal _.GroupActivity() = runtime.GroupActivity()

    member _.IsGroupTurnActive(id) =
        runtime.Run(fun () ->
            match runtime.FindGroupTurn id with
            | true, { wake = wake } -> store.OwnsGroupWake wake.inputId
            | _ -> false)

    static member BuiltInTools = HostTools.builtins
    static member AutomaticToolNames = BuiltInTool.automatic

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

    member _.SessionMetrics(id: SessionId) : int * int =
        let snapshot = runtime.State
        defaultArg (snapshot.turnSteps.TryFind id) 0, defaultArg (snapshot.consecutiveToolFailures.TryFind id) 0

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

    member internal _.SteppingSessions = runtime.State.stepping

    member _.IsStepping(id: SessionId) : bool = isStepping id

    /// The derived display state of a Session, or None when it does not exist.
    member _.State(id: SessionId, ?rootOnly: bool) =
        store.Session id
        |> Option.filter (fun current -> not (defaultArg rootOnly false) || current.parent.IsNone)
        |> Option.map (fun current -> Loop.sessionState current (store.UnfinishedTasks id) (isStepping id))

    /// Whether a Session is running or waiting for the user. A supervisor stays alive while true.
    member _.Busy() =
        runtime.Run(fun () ->
            not runtime.State.stepping.IsEmpty
            || runtime.StepPublicationCount() > 0
            || runtime.HasPendingWork()
            || worktrees.HasPending()
            || store.HasGroupWakes()
            || store.HasUnfinishedTasks())

    member _.CreateSession(settings, ?title, ?id, ?selector, ?preparedInstructionLength, ?budget, ?activatedTools) =
        control.CreateSession(
            settings,
            ?title = title,
            ?id = id,
            ?selector = selector,
            ?preparedInstructionLength = preparedInstructionLength,
            ?activatedTools = activatedTools,
            ?budget = budget
        )

    member internal _.CreateRootInput
        (settings, id, selector, title, budget, stage, source, parts, client, requireIdle, length)
        =
        control.CreateRootInput(
            settings,
            id,
            selector,
            title,
            budget,
            stage,
            source,
            parts,
            client,
            requireIdle,
            length
        )

    member internal _.CreateRootFork(settings, id, selector, title, activated, source, messages, length) =
        control.CreateRootFork(settings, id, selector, title, activated, source, messages, length)

    member _.Send(id, parts, ?client) =
        control.Send(id, parts, ?client = client)

    member _.SendWhenIdle(id, source, parts, client, binding, budget) =
        control.SendWhenIdle(id, source, parts, client, binding, budget)

    member _.SendContext(id, source, parts, ?client) =
        control.SendContext(id, source, parts, ?client = client)

    member _.Interrupt(id, ?input: MessageId) = control.Interrupt(id, input)

    member _.ReplaceToolSnapshot(retired, replace) =
        control.ReplaceToolSnapshot(retired, replace)

    member _.SyncTools(id, change) = control.SyncTools(id, change)
    member _.Bind(id, change) = control.Bind(id, change)

    member _.SetBudget(id, budget) =
        runtime.RequireAdmission(fun () -> store.SetBudget(id, budget) |> Option.iter runtime.BudgetChanged)

    member _.Answer(id, allow, ?beforeApprove) =
        control.Answer(id, allow, ?beforeApprove = beforeApprove)

    member _.Respond(id, text) = control.Respond(id, text)

    member _.StopTask(id) = control.StopTask(id)

    member private _.CloseSubtree(id, ?condition, ?seal) =
        control.Close(id, ?condition = condition, ?seal = seal)

    member _.Close(id) = control.Close(id) |> ignore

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

    member _.ApplyWorktree(id: string, targetDir: string, reclaim: bool, cancellation: CancellationToken) =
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

    member _.Delete(id, force, ?finalizeDeletion) =
        control.Delete(id, force, ?finalizeDeletion = finalizeDeletion)

    member _.SideQuestion(id, question, cancellation) =
        queries.SideQuestion(id, question, cancellation)

    member _.Compact(id, ?focus) = queries.Compact(id, ?focus = focus)

    member _.Rewind(id, head, ?expectedHead) =
        control.Rewind(id, head, ?expectedHead = expectedHead)

    /// Drains accepted steps, including approved calls, until only background work or user prompts remain.
    member _.WhenStepsIdle(timeout: TimeSpan) =
        HostRuntime.WaitForIdle(
            Some timeout,
            fun () ->
                runtime.Run(fun () ->
                    if runtime.State.stepping.IsEmpty then
                        [|
                            for published in runtime.StepPublicationValues() do
                                yield published.Task :> Task

                            for KeyValue(id, turn) in runtime.SuspendedTurnEntries() do
                                let pending =
                                    turn.replies
                                    |> List.choose (function
                                        | _, CallReply.Waiting(record, _, _) ->
                                            match runtime.FindPromptNotification record.id with
                                            | true, announced -> Some(announced.Task :> Task)
                                            | _ ->
                                                match taskRunner.TryGet record.id with
                                                | true, (_, completed) -> Some completed
                                                | _ -> None
                                        | _ -> None)

                                if not pending.IsEmpty then
                                    yield! pending
                                elif
                                    not turn.settled.Task.IsCompleted
                                    && (store.UnfinishedTasks id |> List.exists (_.state >> TaskState.isWaiting) |> not)
                                then
                                    yield turn.settled.Task :> Task
                        |]
                    else
                        [| runtime.StepsIdle.Task :> Task |])
        )

    /// Waits until no Session loop or task of this host is running.
    member _.WhenIdle(timeout: TimeSpan) =
        HostRuntime.WaitForIdle(Some timeout, pendingWork)

    /// Stops the host and joins its workers before the caller releases their dependencies.
    member internal _.ShutdownAsync() =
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
