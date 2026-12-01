namespace Galatea.Agent

open System
open System.Threading
open System.Threading.Tasks

/// Owns Session scheduling, live resources, and publication boundaries over the persistent store.
type Host(store: Store, config: HostConfig) as this =
    let startedAt = config.clock ()

    do
        store.DiscardIsolatedInputs()
        Recovery.recover store (store.RecoveryCandidates()) startedAt

    let runtime = HostRuntime()
    let shutdown = new CancellationTokenSource()
    let taskRunner = new HostTaskRunner(store, config, shutdown.Token)
    let mutable disposed = 0

    let catalog = ToolCatalog(config)
    let classifier = config.classifier |> Option.map AutoClassifier.bounded

    let now () = config.clock ()
    let publish event = config.publish event

    let track id running = runtime.Track(id, running)

    let waitForIdle timeout pending =
        HostRuntime.WaitForIdle(timeout, pending)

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

    let rec belongsTo id (current: Session) =
        current.id = id
        || (current.parent |> Option.bind store.Session |> Option.exists (belongsTo id))

    let cancel (token: CancellationTokenSource) =
        try
            token.Cancel()
        // A completed operation can release its token before cancellation.
        with :? ObjectDisposedException ->
            ()

    let depth (current: Session) =
        let rec go (s: Session) count =
            match s.parent |> Option.bind store.Session with
            | Some parent -> go parent (count + 1)
            | None -> count

        go current 0

    let context = HostContext(store, config, runtime, catalog, depth)
    let renderPrefix = context.RenderPrefix
    let offeredTools = context.OfferedTools
    let cachedInstructions = context.CachedInstructions
    let frozenInstructions = context.FrozenInstructions
    let captureRequest = context.CaptureRequest
    let freezeInstructions = context.FreezeInstructions
    let instructionLength = context.InstructionLength
    let estimateContext = context.EstimateContext
    let inspectHead = context.InspectHead
    let clearContext = context.ClearContext
    let cacheInstructions = context.CacheInstructions
    let contextView = context.ContextView

    let clearClosed ids =
        for id in ids do
            runtime.InstructionSnapshots.Remove id |> ignore

            match runtime.Suspended.TryGetValue id with
            | true, turn ->
                runtime.Suspended.Remove id |> ignore
                turn.settled.SetResult()
            | _ -> ()

            runtime.Update(HostState.clearSession id)
            config.onSessionCleared id

    let isStepping id =
        runtime.Run(fun () -> runtime.State.stepping.Contains id)

    let publishTask id =
        store.Task id |> Option.iter (Event.TaskChanged >> publish)

    let scheduleLoop id progressed input =
        let token = CancellationTokenSource.CreateLinkedTokenSource shutdown.Token
        runtime.StepTokens.Add(id, token)

        // Publishing can call back into the host. Wait for the event without holding the host gate.
        let previousPublication =
            match runtime.StepPublications.TryGetValue id with
            | true, published -> published.Task :> Task
            | _ -> Task.CompletedTask

        track
            id
            (Task.Run(
                Func<Task>(fun () ->
                    task {
                        do! previousPublication
                        do! this.RunLoop(id, token, progressed, input)
                    })
            ))

    let wake id =
        runtime.Run(fun () ->
            if
                not shutdown.IsCancellationRequested
                && isOpen id
                && runtime.Transition(HostState.wake id)
            then
                scheduleLoop id false None)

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

    let prepareStopTask (task: TaskRecord) notify =
        match task.state, taskRunner.TryGet task.id with
        | TaskState.Done _, _ -> ignore
        | _, (true, (token, _)) -> fun () -> cancel token
        | (TaskState.Pending | TaskState.Approved | TaskState.WaitingForPermission _ | TaskState.WaitingForAnswer), _ ->
            store.SetTaskState(task.id, TaskState.Done Outcome.Cancelled, now ()) |> ignore

            fun () ->
                publishTask task.id

                if notify && (TaskState.isWaiting task.state || task.state = TaskState.Approved) then
                    wake task.session
                elif notify && task.name <> BuiltInTool.Todo then
                    report task Outcome.Cancelled
        | TaskState.Running, _ -> ignore

    let interruptSuspended id =
        runtime.Close(fun () ->
            runtime.Run(fun () ->
                match runtime.Suspended.TryGetValue id with
                | false, _ -> None
                | true, turn ->
                    runtime.Suspended[id] <- { turn with interrupted = true }

                    turn.replies
                    |> List.choose (function
                        | _, CallReply.Waiting(record, _, _) ->
                            store.Task record.id |> Option.map (fun task -> prepareStopTask task false)
                        | _ -> None)
                    |> Some))

    let stopTask (id: TaskId) =
        runtime.Close(fun () ->
            let finish =
                runtime.Run(fun () -> store.Task id |> Option.map (fun task -> prepareStopTask task true))

            finish |> Option.iter (fun stop -> stop ()))

    let stopSession (id: SessionId) =
        runtime.Close(fun () ->
            let token, tasks =
                runtime.Run(fun () ->
                    runtime.RecordInterrupt(id, InterruptScope.Session)
                    runtime.Update(HostState.interrupt id)

                    let token =
                        match runtime.StepTokens.TryGetValue id with
                        | true, token -> Some token
                        | _ -> None

                    match runtime.Suspended.TryGetValue id with
                    | true, turn -> runtime.Suspended[id] <- { turn with interrupted = true }
                    | _ -> ()

                    token, store.UnfinishedTasks id |> List.map (fun task -> prepareStopTask task true))

            token |> Option.iter cancel

            for stop in tasks do
                stop ())

    let runTool =
        HostBuiltIns.runTool
            { store = store
              config = config
              runtime = runtime
              catalog = catalog
              depth = depth
              wake = wake
              stopSession = stopSession
              prepareStopTask = prepareStopTask
              belongsTo = belongsTo
              onBranch = onBranch
              isOpen = isOpen }

    let launch (current: Session) (record: TaskRecord) origin delivery adapter reviewedTarget yieldTurn =
        if delivery <> TaskDelivery.Suspended then
            runtime.Update(HostState.taskStarted record.id (delivery = TaskDelivery.Background))

        let canRun () = onBranch current.id origin

        let finished outcome release =
            runtime.Run(fun () ->
                release ()

                if canRun () then
                    runtime.Update(HostState.recordToolOutcome current.id outcome)

                if delivery = TaskDelivery.Suspended then
                    wake current.id
                    Report.None
                else
                    runtime.Transition(HostState.taskFinished record.id outcome))

        let completion, worker =
            taskRunner.Start(
                record,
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
                        match store.SetTaskState(record.id, TaskState.Done outcome, now ()) with
                        | Some(TaskState.Done _)
                        | None -> false
                        | Some _ -> true)),
                finished,
                report record
            )

        adapter
        |> Option.iter (fun adapter ->
            runtime.Run(fun () -> runtime.ActiveAdapterTasks.Add(record.id, (adapter.spec, completion)))

            completion.ContinueWith(
                (fun (_: Task) -> runtime.Run(fun () -> runtime.ActiveAdapterTasks.Remove record.id |> ignore)),
                TaskScheduler.Default
            )
            |> ignore)

        track current.id worker
        completion

    let compact =
        HostCompaction.compact
            { store = store
              config = config
              runtime = runtime
              catalog = catalog
              append = append
              clearContext = clearContext
              offeredTools = offeredTools
              renderPrefix = renderPrefix
              isOpen = isOpen }

    let toolturn =
        HostToolTurn(
            { store = store
              config = config
              runtime = runtime
              classifier = classifier
              depth = depth
              isOpen = isOpen
              launch = launch
              session = session
              publishTask = publishTask
              taskRunner = taskRunner }
        )

    let attachTools = toolturn.AttachTools

    let stepWithTools =
        HostModelTurn.stepWithTools
            { store = store
              config = config
              runtime = runtime
              isOpen = isOpen
              append = append
              captureRequest = captureRequest
              freezeInstructions = freezeInstructions
              contextView = contextView
              frozenInstructions = frozenInstructions
              compact = compact
              attachTools = attachTools }

    let syncTools id change =
        match store.Session id with
        | Some current when not current.closed ->
            let tools = change current.settings.tools
            runtime.InstructionSnapshots.Remove id |> ignore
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
                    runtime.ActiveToolSteps.Add(current.id, (adapters, completion))
                    latest, adapters)

            try
                return! stepWithTools adapters current cancellation
            finally
                try
                    let changed =
                        runtime.Run(fun () ->
                            runtime.ActiveToolSteps.Remove current.id |> ignore

                            match runtime.ToolChanges.TryGetValue current.id with
                            | true, change ->
                                runtime.ToolChanges.Remove current.id |> ignore
                                syncTools current.id change
                            | _ -> false)

                    if changed then
                        publish (Event.SessionChanged current.id)
                finally
                    completion.SetResult()
        }


    let resumeTurn = toolturn.ResumeTurn

    let childFinished id =
        runtime.Run(fun () ->
            if
                isOpen id
                && not (isStepping id)
                && not (runtime.Suspended.ContainsKey id)
                && (store.UnfinishedTasks id).IsEmpty
            then
                let outcome = Loop.childOutcome (store.Head id |> Option.map _.body)

                match runtime.ChildWaiters.TryGetValue id, (session id).parent, outcome with
                | (true, waiter), _, _ ->
                    runtime.ChildWaiters.Remove id |> ignore
                    waiter.TrySetResult outcome |> ignore
                // A follow-up finished after the spawning task: report to the parent directly.
                | _, Some parent, Outcome.Returned parts -> deliver parent (MessageBody.Input(Source.Agent id, parts))
                | _, Some parent, Outcome.Failed text ->
                    deliver parent (MessageBody.Input(Source.Agent id, [ Part.Text text ]))
                | _ -> ())

    let releaseIsolatedTurn id =
        match runtime.IsolatedTurns.TryGetValue id with
        | true, turn ->
            let attached =
                match turn.owner with
                | IsolatedTurnOwner.Client -> true
                | IsolatedTurnOwner.Room ->
                    let attached = store.HasAttachedInput(id, turn.receipt)
                    store.DiscardIsolatedInputs(turn.receipt)
                    attached

            runtime.IsolatedTurns.Remove id |> ignore
            Some(turn, attached)
        | _ -> None

    let publishStepRelease id (token: CancellationTokenSource) settle =
        let published =
            TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

        try
            // A concurrent close must publish its recovery records before this turn completes.
            let receipt =
                runtime.Close(fun () ->
                    runtime.Run(fun () ->
                        runtime.StepTokens.Remove id |> ignore
                        runtime.StepPublications.Add(id, published)
                        settle ()))

            publish (Event.SessionChanged id)

            receipt
            |> Option.iter (fun receipt -> publish (Event.TurnFinished(id, receipt)))
        finally
            runtime.Run(fun () ->
                runtime.StepPublications.Remove id |> ignore
                published.SetResult())

            token.Dispose()

    let finishStep id (token: CancellationTokenSource) progressed =
        publishStepRelease id token (fun () ->
            let released =
                if runtime.Suspended.ContainsKey id then
                    None
                else
                    releaseIsolatedTurn id

            let handoff =
                match released with
                | Some({ interrupt = Some InterruptScope.Receipt }, _) -> true
                | Some({ owner = IsolatedTurnOwner.Client
                         interrupt = Some InterruptScope.Session },
                       _) -> false
                | Some _ -> not token.IsCancellationRequested
                | None -> false

            let again =
                runtime.Transition(fun current ->
                    let next, again = HostState.loopEnded id current
                    let again = again || (handoff && store.HasQueued(id, requiringStep = true))

                    if again && not shutdown.IsCancellationRequested && isOpen id then
                        HostState.wake id next
                    else
                        HostState.resetTurnSteps id next, false)

            if again then
                scheduleLoop id progressed None
            elif not shutdown.IsCancellationRequested && isOpen id then
                store.TryMarkClean(id, Recovery.plan)

                if progressed && (session id).parent.IsSome then
                    childFinished id

            released
            |> Option.bind (fun (turn, attached) -> if attached then Some turn.receipt else None))

    let runLoop id (token: CancellationTokenSource) previouslyProgressed input =
        task {
            let mutable progressed = previouslyProgressed || Option.isSome input

            try
                try
                    input |> Option.iter (Event.MessageAppended >> publish)
                    let mutable continuing = true
                    let mutable firstIteration = true

                    while continuing do
                        token.Token.ThrowIfCancellationRequested()
                        let current = session id

                        let ready, resumed = if current.closed then false, false else resumeTurn current
                        progressed <- progressed || resumed

                        if not ready then
                            continuing <- false
                        else
                            let attached =
                                runtime.Run(fun () ->
                                    token.Token.ThrowIfCancellationRequested()

                                    if isOpen id then
                                        let attached =
                                            match runtime.IsolatedTurns.TryGetValue id with
                                            | true, { owner = IsolatedTurnOwner.Client } -> []
                                            | true, turn ->
                                                if
                                                    store.HasQueued(id, requiringStep = true)
                                                    && not (store.HasAttachedInput(id, turn.receipt))
                                                then
                                                    releaseIsolatedTurn id |> ignore
                                                    store.AttachQueued id
                                                else
                                                    store.AttachQueued(id, isolated = turn.receipt)
                                            | _ -> store.AttachQueued id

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

                            progressed <- progressed || not attached.IsEmpty

                            for message in attached do
                                publish (Event.MessageAppended message)

                            let needsStep =
                                match store.Head id |> Option.map _.body with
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
                    if not shutdown.IsCancellationRequested then
                        runtime.Transition(fun s -> HostState.interrupt id s, ())

                        match interruptSuspended id with
                        | Some stops ->
                            stops |> List.iter (fun stop -> stop ())
                            wake id
                        | None -> append id (MessageBody.Notice "Interrupted.") |> ignore
                // boundary: A failed step stops this Session's loop with a visible notice; other Sessions continue.
                | failure ->
                    append id (MessageBody.Notice("The Session stopped after an internal error: " + failure.Message))
                    |> ignore

                    runtime.Transition(fun s -> HostState.interrupt id s, ())
            finally
                finishStep id token progressed
        }

    let stopClosed id =
        let token, tasks, changed, messages, released =
            runtime.Run(fun () ->
                let released = if isStepping id then None else releaseIsolatedTurn id
                runtime.Update(HostState.interrupt id)

                let token =
                    match runtime.StepTokens.TryGetValue id with
                    | true, token -> Some token
                    | _ -> None

                let tasks =
                    store.UnfinishedTasks id
                    |> List.choose (fun task ->
                        match taskRunner.TryGet task.id with
                        | true, (token, _) -> Some token
                        | _ -> None)

                let changed, messages = store.Recover(id, Recovery.close, now ())

                match runtime.ChildWaiters.TryGetValue id with
                | true, waiter ->
                    runtime.ChildWaiters.Remove id |> ignore
                    waiter.TrySetResult(Outcome.Unknown "The child Session was closed.") |> ignore
                | _ -> ()

                token, tasks, changed, messages, released)

        try
            changed |> List.iter publishTask
            messages |> List.iter (Event.MessageAppended >> publish)
            publish (Event.SessionChanged id)
        finally
            token |> Option.iter cancel
            tasks |> List.iter cancel

        match released with
        | Some(turn, true) -> publish (Event.TurnFinished(id, turn.receipt))
        | _ -> ()

    let subtree (current: Session) = current :: store.Descendants current.id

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
            { config = config
              store = store
              runtime = runtime
              shutdown = shutdown
              publishTask = publishTask
              cacheInstructions = cacheInstructions
              requireOpen = requireOpen
              wake = wake
              startInput = startInput
              syncTools = syncTools
              isStepping = isStepping
              clearClosed = clearClosed
              subtree = subtree
              openOrActive = openOrActive
              stopClosed = stopClosed
              waitForIdle = waitForIdle
              cancel = cancel
              stopTask = stopTask
              interruptSuspended = interruptSuspended
              isOpen = isOpen
              onBranch = onBranch
              prepareStopTask = prepareStopTask
              clearContext = clearContext }
        )

    let queries =
        HostQueries(
            { config = config
              store = store
              runtime = runtime
              shutdown = shutdown
              catalog = catalog
              requireOpen = requireOpen
              wake = wake
              isStepping = isStepping
              isOpen = isOpen
              track = track
              publishStepRelease = publishStepRelease
              budgetSpent = budgetSpent
              captureRequest = captureRequest
              finishStep = finishStep
              freezeInstructions = freezeInstructions
              compact = compact
              append = append }
        )

    static member BuiltInTools = HostTools.builtins

    member _.UnavailableBuiltInTools(?session: Session) =
        let currentDepth = session |> Option.map depth |> Option.defaultValue 0

        if currentDepth < config.maxDepth then
            []
        else
            [ BuiltInTool.Agent; BuiltInTool.AgentSend ]

    member private _.RunLoop(id, token, progressed, input) : Task =
        runLoop id token progressed input :> Task

    member _.RuntimeMetrics() =
        let running, pending = taskRunner.Counts
        startedAt, running, pending, config.maxTasks

    member _.SessionMetrics(id: SessionId) : int * int =
        runtime.Run(fun () ->
            defaultArg (runtime.State.turnSteps.TryFind id) 0,
            defaultArg (runtime.State.consecutiveToolFailures.TryFind id) 0)

    member _.InstructionLength(current: Session) = instructionLength current

    member _.EstimateContext(current: Session, path: Message list, ?preparedInstructionLength: int) =
        estimateContext preparedInstructionLength current path

    member _.EstimateCachedContext(current: Session, path: Message list) =
        let length =
            match runtime.Run(fun () -> cachedInstructions current) with
            | Some(InstructionSnapshot.PreparedLength length) -> length
            | Some(InstructionSnapshot.Rendered rendered) -> rendered.Length
            | None ->
                current.settings.instructions
                |> Option.map String.length
                |> Option.defaultValue 0

        estimateContext (Some length) current path

    member _.ContextBreakdown(id: SessionId) =
        inspectHead id
        |> Option.map (fun (preview, adapters) ->
            Context.breakdown
                (fun name -> adapters.TryFind name |> Option.bind (fun adapter -> adapter.source.Group))
                preview)

    member _.PreviewRequest(id: SessionId) = inspectHead id |> Option.map fst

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
            || runtime.StepPublications.Count > 0
            || (runtime.Work.Values
                |> Seq.exists (Seq.exists (fun work -> not work.IsCompleted)))
            || store.HasUnfinishedTasks())

    member _.CreateSession(settings, ?title, ?id, ?selector, ?preparedInstructionLength, ?budget) =
        control.CreateSession(
            settings,
            ?title = title,
            ?id = id,
            ?selector = selector,
            ?preparedInstructionLength = preparedInstructionLength,
            ?budget = budget
        )

    member _.DiscardNewSession(id) = control.DiscardNewSession(id)

    member _.Send(id, parts, ?client) =
        control.Send(id, parts, ?client = client)

    member _.SendWhenIdle(id, source, parts, client, binding, budget) =
        control.SendWhenIdle(id, source, parts, client, binding, budget)

    member _.IsolatedAdmission(id) = control.IsolatedAdmission(id)

    member _.WakeOrdinaryInput(id) = control.WakeOrdinaryInput(id)

    member _.SendIsolated(id, parts, ?receipt) =
        control.SendIsolated(id, parts, receipt)

    member _.IsolatedInput(id) = control.IsolatedInput(id)

    member _.SendContext(id, source, parts, ?client) =
        control.SendContext(id, source, parts, ?client = client)

    member _.Interrupt(id, ?input: MessageId) = control.Interrupt(id, input)

    member _.ReplaceToolSnapshot(retired, replace) =
        control.ReplaceToolSnapshot(retired, replace)

    member _.SyncTools(id, change) = control.SyncTools(id, change)
    member _.Bind(id, change) = control.Bind(id, change)

    member _.SetBudget(id, budget) =
        runtime.Run(fun () ->
            store.UpdateSession(id, fun current -> { current with budget = budget })
            |> Option.iter (fun current -> runtime.BudgetChanged current.root))

    member _.Answer(id, allow, ?beforeApprove) =
        control.Answer(id, allow, ?beforeApprove = beforeApprove)

    member _.Respond(id, text) = control.Respond(id, text)

    member _.StopTask(id) = control.StopTask(id)
    member _.Close(id) = control.Close(id)

    member _.Delete(id, force, ?finalizeDeletion) =
        control.Delete(id, force, ?finalizeDeletion = finalizeDeletion)

    member _.SideQuestion(id, question, cancellation) =
        queries.SideQuestion(id, question, cancellation)

    member _.Compact(id, ?focus) = queries.Compact(id, ?focus = focus)

    member _.Rewind(id, head, ?expectedHead) =
        control.Rewind(id, head, ?expectedHead = expectedHead)

    /// Drains accepted steps, including approved calls, until only background work or user prompts remain.
    member _.WhenStepsIdle(timeout: TimeSpan) =
        waitForIdle timeout (fun () ->
            runtime.Run(fun () ->
                if runtime.State.stepping.IsEmpty then
                    [| for published in runtime.StepPublications.Values do
                           yield published.Task :> Task

                       for KeyValue(id, turn) in runtime.Suspended do
                           let pending =
                               turn.replies
                               |> List.choose (function
                                   | _, CallReply.Waiting(record, _, _) ->
                                       match runtime.PromptNotifications.TryGetValue record.id with
                                       | true, announced -> Some(announced.Task :> Task)
                                       | _ ->
                                           match taskRunner.TryGet record.id with
                                           | true, (_, completed) -> Some completed
                                           | _ -> None
                                   | _ -> None)

                           if not pending.IsEmpty then
                               yield! pending
                           elif store.UnfinishedTasks id |> List.exists (_.state >> TaskState.isWaiting) |> not then
                               yield turn.settled.Task :> Task |]
                else
                    [| runtime.StepsIdle.Task :> Task |]))

    /// Waits until no Session loop or task of this host is running.
    member _.WhenIdle(timeout: TimeSpan) =
        waitForIdle timeout (fun () ->
            runtime.Run(fun () ->
                runtime.Work.Values
                |> Seq.collect id
                |> Seq.filter (fun task -> not task.IsCompleted)
                |> Seq.toArray))

    interface IDisposable with
        member this.Dispose() =
            if Interlocked.Exchange(&disposed, 1) = 0 then
                try
                    runtime.Close shutdown.Cancel
                finally
                    let idle = this.WhenIdle(TimeSpan.FromSeconds 5.).GetAwaiter().GetResult()

                    let release () =
                        runtime.Run(fun () ->
                            for turn in runtime.Suspended.Values do
                                turn.settled.TrySetResult() |> ignore

                            runtime.Suspended.Clear())

                        shutdown.Dispose()
                        (taskRunner :> IDisposable).Dispose()

                    if idle then
                        release ()
                    else
                        Task.Run(
                            Func<Task>(fun () ->
                                task {
                                    let mutable idle = false

                                    while not idle do
                                        let! stopped = this.WhenIdle(TimeSpan.FromSeconds 5.)
                                        idle <- stopped

                                    release ()
                                }
                                :> Task)
                        )
                        |> ignore
