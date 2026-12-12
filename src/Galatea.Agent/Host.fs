namespace Galatea.Agent

open Galatea.Core
open System
open System.Collections.Generic
open System.Diagnostics
open System.Runtime.ExceptionServices
open System.Threading
open System.Threading.Tasks

/// Owns Session scheduling, live resources, and publication boundaries over the persistent store.
type Host
    private (store: Store, configuration: HostConfig, shutdownDrainWait: TimeSpan, cancellation: CancellationToken) as this
    =
    let startedAt = configuration.clock ()

    let runtime = SessionCoordinator configuration.publish

    let config =
        { configuration with
            publish = runtime.Publish
        }

    let shutdown, taskRunner =
        let shutdown = CancellationTokenSource.CreateLinkedTokenSource cancellation

        try
            shutdown, new HostTaskRunner(store, config, shutdown.Token, runtime.Owner)
        // boundary: Release the scheduling owner if task runner construction fails.
        with _ ->
            shutdown.Dispose()
            runtime.Complete()
            reraise ()

    let worktrees = HostWorktrees(store, config, runtime)

    let catalog = ToolCatalog(config, worktrees.CanWrite)

    let classifier = config.classifier |> Option.map AutoClassifier.bounded

    let builtIns: Lazy<HostBuiltIns.Context> =
        lazy
            {
                runtime = runtime
                store = store
                config = config
                worktrees = worktrees
                catalog = catalog
                wake = this.Wake
                stopSession = this.StopSession
                closeChild = this.CloseChild
                applyWorktree = this.ApplyWorktree
                prepareStopTask = fun task -> this.PrepareStopTask task true
            }

    let now () = config.clock ()
    let publish event = config.publish event

    let runSessionHook hook id =
        try
            hook id
        // boundary: A failed hook cannot undo the committed Session transition.
        with failure ->
            publish (Event.SessionFault(id, $"Session lifecycle hook failed: {failure.Message}"))

    let trackSessionEnd id =
        // Snapshot under the admission gate before tracking this continuation, so it cannot wait for itself.
        let drained = Task.WhenAll(runtime.PendingWorkSnapshot [ id ])

        let ended =
            drained.ContinueWith((fun _ -> runSessionHook config.onSessionEnded id), TaskScheduler.Default)

        runtime.Track(id, ended)

    let append id body =
        runtime.Run(fun () ->
            if store.IsOpen id then
                Some(store.Append(id, body, now ()))
            else
                None)
        |> Option.map (fun message ->
            publish (Event.MessageAppended message)
            message)

    let budgetSpent = Loop.sessionBudgetSpent store.Session

    let cancel (operation: OperationCancellation) = operation.Cancel() |> ignore

    let context = HostContext(store, config, runtime, catalog)

    let isStepping id = runtime.IsStepping id
    let publishTask = taskRunner.PublishTask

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

    let requireRunnable id =
        match store.ExecutionBlocker id with
        | Some reason -> Error reason
        | None -> requireOpen id

    let privateSession id =
        if (store.GroupOf id).IsSome then
            Error "This Session belongs to a Group; post in the Group instead."
        else
            Ok()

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

                        // Join any external cancellation callback before closing the settlement lane.
                        (taskRunner :> IDisposable).Dispose()

                        runtime.Run(fun () ->
                            for id, _ in runtime.Suspensions() do
                                runtime.FinishSuspension id

                            runtime.Complete())

                        cancellationError |> Option.iter (fun failure -> failure.Throw())
                    finally
                        (taskRunner :> IDisposable).Dispose()
                        shutdown.Dispose()
                }
                :> Task

             // A synchronous disposer can reach its deadline before shutdown reports a fault.
             Galatea.Sync.observeFault completed

             completed)

    member private _.LaunchStep(id, run: OperationCancellation -> Task<'T>, ?source, ?preserveCancelledResult) =
        let token =
            source
            |> Option.defaultWith (fun () -> CancellationTokenSource.CreateLinkedTokenSource shutdown.Token)
            |> OperationCancellation

        runtime.InstallStepCancellation(id, token)

        let worker =
            Task.Run<'T>(fun () -> token.Run((fun () -> run token), ?preserveCancelledResult = preserveCancelledResult))

        runtime.Track(id, worker)
        worker

    member private this.ScheduleLoop id progressed input =
        // Publishing can call back into the host. Wait for the event without holding the host gate.
        let previousPublication =
            runtime.Publication id
            |> Option.map (fun published -> published.Task :> Task)
            |> Option.defaultValue Task.CompletedTask

        this.LaunchStep(id, fun token -> this.RunLoop id token previousPublication progressed input)
        |> ignore

    member private this.Wake id =
        runtime.Run(fun () ->
            if
                not shutdown.IsCancellationRequested
                && store.IsOpen id
                && runtime.TryStart(id, true)
            then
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
        | GroupPostChange.Posted targets ->
            try
                publish (Event.GroupMessage message)
                publish (Event.GroupUpdated(message.groupId, []))
            finally
                runtime.Run(fun () ->
                    for id in targets do
                        if not (runtime.HasSuspendedTurn id) then
                            this.Wake id)

        message

    // Timer, stop and worker completion all pass through the same gate. Publish only after commit.
    member private this.SettleWorker (record: TaskRecord) outcome facts notify =
        runtime.Run(fun () ->
            let waiting = runtime.WaitingInline record.id

            let report =
                if notify && not waiting then
                    Some(Loop.describeOutcome record outcome)
                else
                    None

            let prior, queued = store.SettleWorker(record, outcome, facts, report, now ())

            if waiting then
                runtime.FinishTask(record.id, defaultArg prior outcome) |> ignore

            if queued then
                this.Wake record.session

            prior)

    member private this.PrepareStop (task: TaskRecord) notify =
        let noChange () = Task.CompletedTask

        match task.state, taskRunner.IsActive task.id with
        | TaskState.Done _, _ -> noChange
        | TaskState.Active(ActiveTaskState.Pending | ActiveTaskState.Approved), true ->
            // Serialize prevention with the durable grant, before signalling the worker.
            this.SettleWorker task Outcome.Cancelled None notify |> ignore

            fun () ->
                publishTask task.id
                taskRunner.Cancel task.id
        | _, true -> fun () -> taskRunner.Cancel task.id
        | ((TaskState.Active ActiveTaskState.Pending) | (TaskState.Active ActiveTaskState.Approved) | (TaskState.Active(ActiveTaskState.WaitingForPermission _)) | (TaskState.Active ActiveTaskState.WaitingForAnswer)),
          _ ->
            this.SettleWorker task Outcome.Cancelled None notify |> ignore

            fun () ->
                publishTask task.id

                if
                    notify
                    && (TaskState.isWaiting task.state
                        || task.state = (TaskState.Active ActiveTaskState.Approved))
                then
                    this.Wake task.session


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
                        | _, CallReply.Waiting(id, _, _) ->
                            store.Task id |> Option.map (fun task -> this.PrepareStopTask task false)
                        | _ -> None)
                )))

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
        offeredTools
        delivery
        adapter
        reviewedTarget
        yieldTurn
        =
        if delivery = TaskDelivery.Inline then
            runtime.BeginInlineWait record.id

        let canRun () =
            store.IsOpenOnBranch(current.id, record.turn)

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

                    runtime.AbandonInlineWait record.id
                | Some outcome ->
                    if canRun () then
                        runtime.RecordToolOutcome(current.id, outcome)

                    if delivery = TaskDelivery.Suspended then
                        this.Wake current.id)

        let turnCancellation =
            match record.name, runtime.StepCancellation current.id with
            | (BuiltInTool.AgentSpawn | BuiltInTool.AgentManage | BuiltInTool.AgentSend | BuiltInTool.ApplyPatch),
              Some turn -> turn.Token
            | _ -> CancellationToken.None

        let sameAdapter () =
            match adapter, catalog.Adapters current |> Map.tryFind record.name with
            | Some(original: ToolAdapter), Some latest -> obj.ReferenceEquals(original.spec, latest.spec)
            | _ -> false

        let grant (cancellation: CancellationToken) =
            let target =
                match reviewedTarget with
                | ReviewedTarget.Edit(path, expected, _, _) ->
                    match config.editRevision path with
                    | Ok actual when actual = expected -> Ok(WriteTarget.Edit path)
                    | _ -> Error(Outcome.Denied "The file changed after review. Read it again.")
                | ReviewedTarget.Other _ ->
                    match adapter with
                    | Some(tool: ToolAdapter) when
                        tool.effect = ToolEffect.IsolatedWrite
                        || tool.effect = ToolEffect.HostOrExternal
                        ->
                        Ok WriteTarget.Opaque
                    | _ -> Ok WriteTarget.None

            runtime.Run(fun () ->
                if cancellation.IsCancellationRequested || not (canRun ()) then
                    Error Outcome.Cancelled
                else
                    match reviewedTarget with
                    | ReviewedTarget.Edit _ when
                        runtime.ClientTurn current.id
                        |> Option.exists (fun turn -> turn.interrupt.IsSome)
                        ->
                        Error Outcome.Cancelled
                    | ReviewedTarget.Edit(_, _, settings, rules) when
                        settings <> (store.RequireSession current.id).settings
                        || not (Permissions.preservesReview rules (config.rules ()))
                        || not (sameAdapter ())
                        ->
                        Error(Outcome.Denied "Edit authority changed after review. Submit a new request.")
                    | _ ->
                        target
                        |> Result.bind (fun resource -> store.GrantTask(record.id, resource, config.clock ())))

        let admission =
            taskRunner.Start(
                record,
                turnCancellation,
                grant,
                (this.RunTool current offeredTools record adapter reviewedTarget delivery yieldTurn),
                (fun result ->
                    this.SettleWorker record result.outcome result.facts (delivery <> TaskDelivery.Suspended)),
                finished
            )

        match admission with
        | Error refusal ->
            runtime.AbandonInlineWait record.id
            store.SetTaskState(record.id, TaskState.Done refusal, now ()) |> ignore
            runtime.RecordToolOutcome(current.id, refusal)
            Error refusal
        | Ok(completion, worker) ->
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
            Ok completion

    member private this.RunStep (current: Session) cancellation =
        task {
            let completion = TaskSignal.create<unit>()

            let current, adapters =
                runtime.Run(fun () ->
                    let latest = store.RequireSession current.id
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
        let current = store.RequireSession id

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
                    this.CloseSubtree(id, autoCloseWhen = canClose, seal = this.SealStopped false)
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
        let published = TaskSignal.create<unit>()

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
            settled |> Option.iter (fun group -> publish (Event.GroupUpdated(group, [])))

        this.PublishStepRelease id announce (fun release ->
            let suspended = runtime.HasSuspendedTurn id

            match (if suspended then None else runtime.ReleaseGroupTurn id) with
            | Some active ->
                let wake = active.wake

                if active.post <> GroupTurnPost.Settled then
                    store.CancelGroupWake wake.inputId

                settled <- Some wake.groupId
            | _ -> ()

            let released = if suspended then None else release ()

            try
                released
                |> Option.iter (fun turn ->
                    store.FinishUnanswered(turn.receipt, turn.interrupt.IsSome || token.IsCancellationRequested))
            // boundary: Release the live step even when durable settlement must wait for startup recovery.
            with _ ->
                runtime.EndStep(id, false, false) |> ignore
                reraise ()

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

            if not suspended && released.IsNone then
                store.FinishPrivate id

            let queued = store.HasQueued(id, requiringStep = true)

            let groupWork =
                retryGroup
                && not suspended
                && ((released.IsNone && queued && not token.IsCancellationRequested)
                    || store.HasReadyGroupWake id)

            let open_ =
                not shutdown.IsCancellationRequested
                && store.IsOpen id
                && (store.ExecutionBlocker id).IsNone

            let again = runtime.EndStep(id, open_, groupWork || (handoff && queued))

            if again then
                this.ScheduleLoop id progressed None
            elif not shutdown.IsCancellationRequested && store.IsOpen id then
                store.TryMarkClean(id, Recovery.plan))

    member private this.RunLoop
        id
        (token: OperationCancellation)
        (previousPublication: Task)
        previouslyProgressed
        input
        =
        task {
            do! previousPublication
            let mutable retryGroup = true
            let mutable progressed = previouslyProgressed || Option.isSome input

            try
                try
                    input |> Option.iter (Event.MessageAppended >> publish)
                    let mutable continuing = true
                    let mutable firstIteration = true

                    while continuing do
                        token.Token.ThrowIfCancellationRequested()
                        let current = store.RequireSession id

                        let ready, resumed =
                            if current.closed then
                                false, false
                            else
                                this.ResumeTurn current

                        progressed <- progressed || resumed

                        if not ready || (store.ExecutionBlocker id).IsSome then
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
                                        try
                                            let! readable =
                                                HostConfig.probeWake config candidate.reader candidate.trees token.Token

                                            return Some(candidate, readable)
                                        // boundary: Hold only this receipt if the workspace probe fails.
                                        with failure when not token.IsCancellationRequested ->
                                            store.HoldGroupWake candidate.wake.inputId
                                            ExceptionDispatchInfo.Throw failure
                                            return None
                                    | None -> return None
                                }

                            let attached =
                                runtime.Run(fun () ->
                                    token.Token.ThrowIfCancellationRequested()

                                    if store.IsOpen id then
                                        let attached =
                                            if runtime.HasTurn id then
                                                []
                                            elif (store.GroupOf id).IsNone then
                                                let rows, receipt = store.ActivateNext id

                                                receipt
                                                |> Option.iter (fun input ->
                                                    runtime.StartClientTurn(id, input, None, false))

                                                rows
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
                                                        runtime.StartGroupTurn(id, w)
                                                        [ stored ]
                                                    | None -> ordinary ()

                                        runtime.ClearRerun id

                                        if attached |> List.exists _.nonInteractive then
                                            runtime.ActivateNonInteractive id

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
                                    if store.IsOpen id then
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
                    let current = store.RequireSession id

                    if current.parent.IsSome && not current.closed then
                        this.DeliverChildReport current
            finally
                this.FinishStep id token progressed retryGroup
        }

    member private this.StopClosed id =
        let token, tasks, changed, messages, released =
            runtime.Run(fun () ->
                let token, released = runtime.StopClosed id
                let tasks = store.UnfinishedTasks id |> List.map _.id

                let changed, messages = store.Recover(id, Recovery.close, now ())

                token, tasks, changed, messages, released)

        try
            changed |> List.iter publishTask
            messages |> List.iter (Event.MessageAppended >> publish)
            publish (Event.SessionChanged id)
        finally
            // Inside a lifecycle operation the events above dispatch when it ends. Cancel after them so a
            // cancelled step cannot finish its receipt before clients see the recovery.
            runtime.Defer(fun () ->
                token |> Option.iter cancel

                for task in tasks do
                    taskRunner.Cancel task |> ignore)

        match released with
        | Some turn -> publish (Event.TurnFinished(id, turn.receipt))
        | _ -> ()

    member private this.RunTool
        (current: Session)
        offeredTools
        (task: TaskRecord)
        adapter
        reviewedTarget
        delivery
        (yieldTurn: YieldSignal)
        : (string -> unit) -> CancellationToken -> Task<ToolResult> =
        let runAdapter write cancellation =
            match adapter with
            | None -> Task.FromResult(ToolResult.ofOutcome (Outcome.Failed "This tool is no longer available."))
            | Some adapter ->
                let commitObservation commit =
                    runtime.Run(fun () ->
                        if store.IsOpenOnBranch(current.id, task.turn) then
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
                        (fun () -> offeredTools)
                        (store.SessionDirectory current.id)
                        write
                        commitObservation
                        reviewedTarget
                        (if delivery = TaskDelivery.Background then
                             ignore
                         else
                             yieldTurn.Request)

                if
                    not (Workspace.isWritable workspace)
                    && adapter.effect = ToolEffect.IsolatedWrite
                    && adapter.spec.name <> "shell"
                then
                    Task.FromResult(ToolResult.ofOutcome (Outcome.Denied "The workspace is read-only."))
                elif
                    not (Workspace.isWritable workspace)
                    && (match reviewedTarget.Target with
                        | Target.Scope(CommandScope.NetworkSandbox | CommandScope.Unsandboxed) -> true
                        | _ -> false)
                then
                    Task.FromResult(
                        ToolResult.ofOutcome (Outcome.Denied "Read-only workspaces require an offline sandbox.")
                    )
                elif HostTools.hostScopeDisabled config reviewedTarget.Target then
                    Task.FromResult(ToolResult.ofOutcome (Outcome.Denied HostTools.hostScopeDisabledReason))
                else
                    adapter.run context task.arguments cancellation

        HostBuiltIns.run builtIns.Value current task.turn task reviewedTarget.Target yieldTurn runAdapter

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
                        current.settings.workspace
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
                        (config.contextLimits current.settings).usableInput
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
                    let appended, noUnfinishedTasks =
                        runtime.Run(fun () ->
                            if store.IsOpen current.id then
                                cancellation.ThrowIfCancellationRequested()

                                let appended =
                                    store.AppendSummary(current.id, parent, summary, trailing, config.clock ())

                                if not appended.IsEmpty then
                                    runtime.ClearContext current.id

                                appended, store.UnfinishedTasks current.id |> List.isEmpty
                            else
                                [], false)

                    if not appended.IsEmpty && noUnfinishedTasks then
                        runSessionHook config.onSessionCompacted current.id

                    for message in appended do
                        publish (Event.MessageAppended message)

                    return not appended.IsEmpty
            | Error error ->
                append current.id (MessageBody.Notice("Compaction failed: " + error)) |> ignore

                return false
        }

    member private this.AnswerCall
        adapters
        offeredTools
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
            let! decision, reviewedTarget =
                HostTools.decide
                    store
                    config
                    classifier
                    (fun token -> runtime.AcquireCharge(store, current.id, token))
                    (fun pending -> runtime.Track(current.id, pending))
                    (runtime.NonInteractive current.id)
                    current
                    call
                    adapters
                    tool
                    cancellation

            let initial =
                match decision with
                | Decision.Deny reason ->
                    let outcome = Outcome.Denied reason

                    TaskState.Done(
                        if call.name = BuiltInTool.SessionQuery then
                            SessionQuery.boundOutcome config.inlineChars outcome
                        else
                            outcome
                    )
                | Decision.Ask
                | Decision.Classify ->
                    (TaskState.Active(ActiveTaskState.WaitingForPermission current.settings.directory))
                | Decision.Allow when call.name = BuiltInTool.AskUser ->
                    match Loop.askUser call.arguments with
                    | Ok _ -> (TaskState.Active ActiveTaskState.WaitingForAnswer)
                    | Error reason -> TaskState.Done(Outcome.Failed reason)
                | Decision.Allow when deferMutation -> (TaskState.Active ActiveTaskState.Approved)
                | Decision.Allow -> (TaskState.Active ActiveTaskState.Pending)

            let pending = initial = TaskState.Active ActiveTaskState.Pending

            let inBatch = pending && HostBuiltIns.inBatch call.name

            let inlineWait =
                match initial, tool, call.name with
                | _, _, BuiltInTool.ApplyPatch -> ToolInlineWait.Infinite
                | (TaskState.Active ActiveTaskState.Pending), Some(_, Some adapter), _ ->
                    match adapter.inlineWait call.arguments with
                    | ToolInlineWait.Bounded _ when Option.isNone finalBatchStart -> ToolInlineWait.Infinite
                    | wait -> wait
                | (TaskState.Active ActiveTaskState.Pending),
                  _,
                  (BuiltInTool.ToolSearch | BuiltInTool.GroupPost | BuiltInTool.GroupRead | BuiltInTool.AgentSpawn | BuiltInTool.AgentSend | BuiltInTool.AgentManage) ->
                    ToolInlineWait.Infinite
                | _ -> ToolInlineWait.milliseconds 10000u

            let adapter = tool |> Option.bind snd

            let admitted =
                runtime.Run(fun () ->
                    if not cancellation.IsCancellationRequested && store.IsOpen current.id then
                        let worker = pending && not inBatch

                        let record, reserved =
                            if worker then
                                store.CreateWorkerTask(
                                    current,
                                    call,
                                    origin,
                                    call.name <> BuiltInTool.ApplyPatch
                                    && (adapter.IsSome || inlineWait <> ToolInlineWait.Infinite)
                                )
                            else
                                store.CreateTask(current.id, call, initial, origin), false

                        let background = reserved && inlineWait = ToolInlineWait.Background
                        remember record.id

                        match initial with
                        | TaskState.Done outcome -> runtime.RecordToolOutcome(current.id, outcome)
                        | _ -> ()

                        let completed =
                            if worker then
                                this.Launch
                                    current
                                    record
                                    offeredTools
                                    (if background then
                                         TaskDelivery.Background
                                     else
                                         TaskDelivery.Inline)
                                    adapter
                                    reviewedTarget
                                    yieldTurn
                            else
                                Ok Task.CompletedTask

                        match completed with
                        | Ok worker -> Some(record, worker, reserved)
                        | Error refusal ->
                            Some(
                                { record with
                                    state = TaskState.Done refusal
                                },
                                Task.CompletedTask,
                                false
                            )
                    else
                        None)

            match admitted with
            | None -> return CallReply.Settled(BatchReply.Answered(TaskReply.Finished Outcome.Cancelled))
            | Some(record, _, _) when inBatch -> return CallReply.Settled(HostBuiltIns.batchReply yieldTurn record)
            | Some(record, completed, reserved) ->
                match record.state with
                | TaskState.Done outcome ->
                    publish (Event.TaskChanged record)
                    return CallReply.Settled(BatchReply.Answered(TaskReply.Finished outcome))
                | (TaskState.Active(ActiveTaskState.WaitingForPermission _))
                | (TaskState.Active ActiveTaskState.Approved)
                | (TaskState.Active ActiveTaskState.WaitingForAnswer) ->
                    publish (Event.TaskChanged record)
                    return CallReply.Waiting(record.id, reviewedTarget, adapter)
                | (TaskState.Active ActiveTaskState.Pending) when reserved && inlineWait = ToolInlineWait.Background ->
                    return CallReply.Settled(BatchReply.Answered(TaskReply.Started(record.id, record.output)))
                | _ ->
                    let remaining =
                        match inlineWait, finalBatchStart with
                        | ToolInlineWait.Bounded duration, Some start when adapter.IsSome ->
                            max TimeSpan.Zero (PositiveMs.duration duration - Stopwatch.GetElapsedTime start)
                        | ToolInlineWait.Bounded duration, _ -> PositiveMs.duration duration
                        | ToolInlineWait.Infinite, _ -> Timeout.InfiniteTimeSpan
                        | ToolInlineWait.Background, _ -> TimeSpan.Zero

                    let! answer =
                        if not reserved then
                            task {
                                use _stop = cancellation.Register(fun () -> taskRunner.Cancel record.id |> ignore)

                                return!
                                    HostTools.reply
                                        runtime.EndInlineWait
                                        record
                                        completed
                                        Timeout.InfiniteTimeSpan
                                        CancellationToken.None
                            }
                        else
                            HostTools.reply runtime.EndInlineWait record completed remaining cancellation

                    return CallReply.Settled(BatchReply.Answered answer)
        }


    member private this.AppendReplies session replies (notice: string option) (requested: YieldSignal) =
        let wake = runtime.GroupTurn session |> Option.map _.wake

        let messages, completed, posts, yielded =
            store.CommitToolBatch(
                session,
                replies,
                now (),
                notice,
                requested.IsRequested,
                wake,
                config.maxGroupAutoHops
            )

        if wake.IsSome && yielded then
            runtime.SetGroupPost(session, GroupTurnPost.Settled)
        elif not posts.IsEmpty then
            runtime.SetGroupPost(session, GroupTurnPost.Published)

        for _, outcome in completed do
            runtime.RecordToolOutcome(session, outcome)

        for post in posts do
            this.AnnouncePost post |> ignore

        messages, List.map fst completed, yielded

    member private this.AttachTools
        adapters
        offeredTools
        id
        (turn: AssistantTurn)
        (assistant: StoredMessage)
        (cancellation: CancellationToken)
        =
        let origin = assistant.message.id
        let indexed = List.indexed turn.calls

        let cancelled =
            CallReply.Settled(BatchReply.Answered(TaskReply.Finished Outcome.Cancelled))

        let replies = Array.create indexed.Length None
        let admitted = Array.create indexed.Length None
        let admissionErrors = Array.create indexed.Length None
        let mutable committed = false

        let lastOrdered =
            turn.calls
            |> List.tryFindBack (fun call -> HostTools.isOrderedMutation call.name)
            |> Option.map _.id

        let yieldRequested = YieldSignal(lastOrdered)

        let settle failure =
            runtime.Close(fun () ->
                runtime.Run(fun () ->
                    if not (store.IsOpen id) then
                        [], []
                    else
                        let interrupted index =
                            match admitted[index] |> Option.bind store.Task with
                            | Some record when taskRunner.IsActive record.id ->
                                match runtime.EndInlineWait record.id with
                                | Some outcome -> BatchReply.Answered(TaskReply.Finished outcome)
                                | None -> BatchReply.Answered(TaskReply.Started(record.id, record.output))
                            | Some({ state = TaskState.Done outcome } as record) ->
                                runtime.EndInlineWait record.id |> ignore
                                BatchReply.Answered(TaskReply.Finished outcome)
                            | Some({
                                       state = TaskState.Active ActiveTaskState.Running
                                   } as record) ->
                                // Recovery owns a released worker's uncommitted result.
                                BatchReply.Answered(TaskReply.Started(record.id, record.output))
                            | Some record -> BatchReply.Inline(record.id, Outcome.Cancelled)
                            | None ->
                                let outcome =
                                    failure |> Option.map Outcome.Failed |> Option.defaultValue Outcome.Cancelled

                                BatchReply.Answered(TaskReply.Finished outcome)

                        let results =
                            indexed
                            |> List.map (fun (index, call) ->
                                match replies[index] with
                                | Some(CallReply.Settled(BatchReply.Answered _ as reply)) -> call.id, reply
                                | _ -> call.id, interrupted index)

                        let messages, completed, _, _ =
                            store.CommitToolBatch(id, results, now (), failure, false, None, config.maxGroupAutoHops)

                        committed <- true
                        messages, List.map fst completed))

        let publishSettlement (messages, changed) =
            changed |> List.iter publishTask
            messages |> List.iter (Event.MessageAppended >> publish)

        let mutable waitingMutation = false
        let mutable editBlocked = false

        let answer (stopAdmission: CancellationTokenSource) current finalBatchStart (index, (call: ToolCall, tool)) =
            task {
                try
                    if stopAdmission.IsCancellationRequested then
                        replies[index] <- Some cancelled
                    elif editBlocked then
                        let refusal =
                            Outcome.Denied
                                "The preceding edit has not succeeded. Review its result before requesting further tools."

                        replies[index] <- Some(CallReply.Settled(BatchReply.Answered(TaskReply.Finished refusal)))
                    else
                        let ordered = HostTools.isOrderedMutation call.name

                        let! reply =
                            this.AnswerCall
                                adapters
                                offeredTools
                                current
                                origin
                                call
                                tool
                                finalBatchStart
                                (ordered && waitingMutation)
                                (fun id -> admitted[index] <- Some id)
                                yieldRequested
                                stopAdmission.Token

                        replies[index] <- Some reply

                        if call.name = BuiltInTool.ApplyPatch then
                            // An edit is a serial batch. Do not run tests against an unapproved or failed edit.
                            match reply with
                            | CallReply.Settled(BatchReply.Answered(TaskReply.Finished(Outcome.Returned _))) -> ()
                            | _ -> editBlocked <- true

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
                let current = store.RequireSession id

                let batches =
                    indexed
                    |> List.map (fun (index, call) -> index, (call, HostTools.find adapters call.name))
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
                        let deferred = ResizeArray<_>()
                        let mutable slots = taskRunner.MaxTasks

                        // Controls can stop a running leaf or start children even when every leaf waiter is occupied.
                        let started =
                            [
                                for (_, (call, _) as item) in batch do
                                    let leaf = HostTools.usesLeafSlot call.name

                                    if leaf && slots = 0 then
                                        deferred.Add item
                                    else
                                        if leaf then
                                            slots <- slots - 1

                                        yield leaf, answer item
                            ]

                        let mutable next = -1

                        let drain (first: Task<unit>) =
                            task {
                                do! first
                                let mutable index = Interlocked.Increment(&next)

                                while index < deferred.Count do
                                    do! answer deferred[index]
                                    index <- Interlocked.Increment(&next)
                            }

                        do!
                            started
                            |> Seq.map (fun (leaf, first) ->
                                (if leaf && deferred.Count > 0 then drain first else first) :> Task)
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
                            if not (store.IsOpen id) then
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
                                            offeredTools = offeredTools
                                            yieldRequested = yieldRequested
                                            interrupted = false
                                            settled = TaskSignal.create ()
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
                            | _, CallReply.Waiting(id, target, adapter) ->
                                store.Task id |> Option.map (fun task -> task, target, adapter)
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
                                | TaskState.Active ActiveTaskState.Approved when HostBuiltIns.inBatch record.name ->
                                    None
                                | TaskState.Active _ when HostTools.isOrderedMutation record.name -> Some record.id
                                | _ -> None)

                        let allowed (task: TaskRecord) =
                            not (HostTools.isOrderedMutation task.name) || firstMutation = Some task.id

                        match
                            tasks
                            |> List.tryFind (fun (task, _, _) ->
                                task.state = TaskState.Active ActiveTaskState.Approved
                                && not (HostBuiltIns.inBatch task.name)
                                && allowed task)
                        with
                        | Some(task, target, adapter) ->
                            this.Launch
                                current
                                task
                                turn.offeredTools
                                TaskDelivery.Suspended
                                adapter
                                target
                                turn.yieldRequested
                            |> function
                                | Ok _ -> ()
                                | Error _ ->
                                    publishTask task.id
                                    this.Wake current.id

                            false, [], []
                        | None ->
                            let tasksById = tasks |> List.map (fun (task, _, _) -> task.id, task) |> Map.ofList

                            let finished outcome =
                                Some(BatchReply.Answered(TaskReply.Finished outcome))

                            let settleReply =
                                function
                                | CallReply.Settled answer -> Some answer
                                | CallReply.Waiting(id, _, _) ->
                                    match tasksById.TryFind id with
                                    | Some { state = TaskState.Done outcome } -> finished outcome
                                    | Some({
                                               state = TaskState.Active ActiveTaskState.Approved
                                           } as record) when HostBuiltIns.inBatch record.name ->
                                        Some(HostBuiltIns.batchReply turn.yieldRequested record)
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

    member private this.FinishNaturalTurn
        (current: Session)
        (turn: AssistantTurn)
        answerId
        (cancellation: CancellationToken)
        =
        task {
            cancellation.ThrowIfCancellationRequested()

            let canBlock =
                runtime.Run(fun () ->
                    not ((runtime.GroupTurn current.id).IsSome)
                    && current.parent.IsNone
                    && store.IsOpen current.id
                    && runtime.StopBlocks current.id < this.MaxStopHookBlocks)

            let! outcome =
                if canBlock then
                    config.stop current (Part.text turn.parts) cancellation
                else
                    Task.FromResult(Ok())

            cancellation.ThrowIfCancellationRequested()

            match outcome with
            | Error reason ->
                let appended =
                    append current.id (MessageBody.Input(Source.System "hook:stop", [ Part.Text reason ]))

                if appended.IsSome then
                    runtime.Run(fun () ->
                        if store.IsOpen current.id && not cancellation.IsCancellationRequested then
                            runtime.IncrementStopBlocks current.id)

                return appended.IsSome
            | Ok() ->
                runtime.Run(fun () ->
                    cancellation.ThrowIfCancellationRequested()

                    match runtime.ClientTurn current.id with
                    | Some client when client.interrupt.IsNone ->
                        if not (store.AnswerRun(client.receipt, answerId)) then
                            invalidOp "The active submission no longer owns this answer."
                    | _ -> ()

                    runtime.ResetStopBlocks current.id)

                return false
        }

    member private this.CommitModelTurn
        adapters
        (current: Session)
        (request: ModelRequest)
        turn
        (cancellation: CancellationToken)
        =
        task {
            let responseSchema = request.responseSchema
            let turn, completion = AssistantTurn.prepare turn

            let validation =
                match responseSchema, completion with
                | Some schema, TurnCompletion.Natural ->
                    let text = Part.text turn.parts
                    JsonSchema.validateOutput schema text |> Result.map (fun _ -> Some text)
                | _ -> Ok None

            match responseSchema, completion, validation with
            | _, _, Error reason ->
                cancellation.ThrowIfCancellationRequested()
                let failure = "The model returned invalid structured output: " + reason

                if budgetSpent (store.RequireSession current.id) then
                    append current.id (MessageBody.Notice(failure + " The Session budget is spent."))
                    |> ignore

                    return false
                else
                    let prompt =
                        "Your previous reply did not satisfy the response schema. Return one JSON value that satisfies it. "
                        + reason

                    let correction =
                        runtime.Run(fun () ->
                            cancellation.ThrowIfCancellationRequested()

                            if store.IsOpen current.id && runtime.TryCorrectSchema current.id then
                                let body = MessageBody.Input(Source.System "json-schema", [ Part.Text prompt ])
                                Some(store.Append(current.id, body, now ()))
                            else
                                None)

                    match correction with
                    | Some stored ->
                        publish (Event.MessageAppended stored)
                        return true
                    | None ->
                        cancellation.ThrowIfCancellationRequested()
                        append current.id (MessageBody.Notice failure) |> ignore
                        return false
            | Some _, TurnCompletion.Incomplete reason, _ ->
                append current.id (MessageBody.Notice(AssistantTurn.incompleteNotice reason))
                |> ignore

                return false
            | _, _, Ok structured ->
                let assistant =
                    runtime.Run(fun () ->
                        match store.Session current.id with
                        | Some latest when not latest.closed ->
                            let now = config.clock ()

                            let stored, groupPost =
                                match completion, runtime.GroupTurn current.id with
                                | TurnCompletion.Natural, Some active when not cancellation.IsCancellationRequested ->
                                    let posted = active.post <> GroupTurnPost.Unposted

                                    let committed =
                                        store.AppendGroupReply(current.id, active.wake.inputId, posted, turn, now)

                                    runtime.SetGroupPost(current.id, GroupTurnPost.Settled)
                                    committed
                                | _ -> store.Append(current.id, MessageBody.Assistant turn, now), None

                            if
                                Option.isNone responseSchema
                                && turn.usage.input > 0L
                                && latest.settings = current.settings
                                && (context.FrozenInstructions latest).IsSome
                            then
                                runtime.RecordReportedInput(current.id, stored.message.id, request.tools)

                            Some(stored, groupPost)
                        | _ -> None)

                match assistant with
                | None -> return false
                | Some(assistant, groupPost) ->
                    match completion with
                    | TurnCompletion.ToolBatch ->
                        // A running tool must not count its own task when reporting what the model saw.
                        let offered = request.tools |> List.map _.name
                        return! this.AttachTools adapters offered current.id turn assistant cancellation
                    | TurnCompletion.Natural ->
                        structured
                        |> Option.iter (HostModel.publishStructuredReply config current.id assistant.message.parent)

                        publish (Event.MessageAppended assistant)
                        groupPost |> Option.iter (Event.GroupMessage >> publish)
                        return! this.FinishNaturalTurn current turn assistant.message.id cancellation
                    | TurnCompletion.Incomplete reason ->
                        publish (Event.MessageAppended assistant)

                        append current.id (MessageBody.Notice(AssistantTurn.incompleteNotice reason))
                        |> ignore

                        return false
        }

    member private this.StepWithTools adapters (current: Session) (cancellation: CancellationToken) =
        task {
            cancellation.ThrowIfCancellationRequested()

            let path = store.Path current.id
            let after = List.tryLast path |> Option.map _.id
            let responseSchema = runtime.ResponseSchema current.id

            let buildRequest path =
                let view, _, assemble =
                    runtime.Run(fun () -> context.CaptureRequest current adapters)

                let request = assemble path
                context.FreezeInstructions current request

                view,
                { request with
                    responseSchema = responseSchema
                }

            let view, request = buildRequest path
            let limits = config.contextLimits current.settings

            let! prepared =
                if Context.estimate view.ReportedInputAnchor request >= limits.usableInput then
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

                            input < limits.usableInput
                            && decimal input + decimal limits.reservedOutput <
                                decimal limits.window * decimal Context.microcompactTargetPercent / 100M

                        match candidate with
                        | Some next when fits ->
                            let pinned =
                                runtime.Run(fun () ->
                                    cancellation.ThrowIfCancellationRequested()

                                    if store.IsOpen current.id then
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
                    runtime.ChargeTurn(
                        store,
                        current.id,
                        cancellation,
                        fun () ->
                            runtime.Run(fun () ->
                                cancellation.ThrowIfCancellationRequested()

                                match runtime.ClientTurn current.id with
                                | Some client when client.interrupt.IsSome || not (store.BeginAttempt client.receipt) ->
                                    raise (OperationCanceledException(cancellation))
                                | _ -> ())

                            invoke ()
                    )

                let! result, sent =
                    task {
                        match! HostModel.stream charge config current.id after request cancellation with
                        | Error error when error.kind = ProviderErrorKind.ContextLimit && not error.started ->
                            let plan = (context.ContextView current.id).Compaction

                            let! compacted =
                                this.CompactHistory current None None request.messages plan cancellation

                            if compacted then
                                let path = store.Path current.id
                                let after = List.tryLast path |> Option.map _.id
                                let _, retry = buildRequest path
                                let! result = HostModel.stream charge config current.id after retry cancellation
                                return result, retry
                            else
                                return Error error, request
                        | other -> return other, request
                    }

                match result with
                | Error error ->
                    append current.id (MessageBody.Notice("The model request failed: " + error.message))
                    |> ignore

                    return false
                | Ok turn -> return! this.CommitModelTurn adapters current sent turn cancellation
        }

    member private this.RefreshBinding id (previous: Settings) (next: Settings) =
        if next <> previous then
            runtime.InvalidateBinding id

    member private this.StartClientTurn(stored: StoredMessage, responseSchema: string option) =
        let id = stored.message.session
        runtime.StartClientTurn(id, stored.message.id, responseSchema, stored.nonInteractive)
        this.ScheduleLoop id false (Some stored)

    member internal this.CreateRootInput
        (
            settings,
            id,
            selector,
            title,
            budget,
            stage: SessionStaging,
            source,
            parts,
            client,
            requireIdle,
            length,
            ?responseSchema: string
        ) =
        let attached = requireIdle && source = Source.User

        if responseSchema.IsSome && not attached then
            Error "A response schema requires an isolated user turn."
        else
            stage.Flush()

            runtime.Admit(fun () ->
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
                |> Result.map (fun (session, stored, created) ->
                    if created then
                        context.CacheInstructions session (InstructionSnapshot.PreparedLength length)

                        if attached then
                            this.StartClientTurn(stored, responseSchema)
                        elif source = Source.User then
                            this.Wake id

                    stored))

    member internal this.CreateRootFork(settings, id, selector, title, activated, source, messages, ?length) =
        use stage = store.StageSession()
        stage.CopyForkFiles(store.SessionDirectory source, messages)

        runtime.Admit(fun () ->
            store.CreateRootFork(settings, id, selector, title, activated, now (), stage, source, messages)
            |> Result.map (fun session ->
                let snapshot =
                    length
                    |> Option.map InstructionSnapshot.PreparedLength
                    |> Option.defaultValue InstructionSnapshot.Deferred

                context.CacheInstructions session snapshot
                session))

    member this.Send(id, parts: Part list, ?client: ClientRequest) =
        runtime.Admit(fun () ->
            privateSession id
            |> Result.bind (fun () -> requireOpen id)
            |> Result.bind (fun _ -> store.Queue(id, MessageBody.Input(Source.User, parts), now (), ?client = client))
            |> Result.map (fun stored ->
                if stored.queued then
                    if not (runtime.HasClientTurn id) then
                        runtime.ResetStopBlocks id

                    this.Wake id

                stored))

    member this.SendWhenIdle(id, source, parts, client, binding, budget, ?responseSchema: string) =
        let validate () =
            match responseSchema with
            | None -> Ok()
            | Some _ when source <> Source.User -> Error "A response schema requires an isolated user turn."
            | Some schema -> JsonSchema.validateSchema schema

        runtime.Admit(fun () ->
            let busy = shutdown.IsCancellationRequested || not (runtime.IsIdle id)

            privateSession id
            |> Result.bind (fun _ ->
                store.QueueWhenIdle(
                    id,
                    MessageBody.Input(source, parts),
                    now (),
                    client,
                    binding,
                    validate,
                    budget,
                    busy
                ))
            |> Result.map (fun (stored, admitted) ->
                admitted
                |> Option.iter (fun (previous, next) ->
                    this.RefreshBinding id previous.settings next

                    if budget.IsSome then
                        runtime.BudgetChanged previous.root

                    match source with
                    | Source.System _ -> ()
                    | Source.User -> this.StartClientTurn(stored, responseSchema)
                    | _ ->
                        runtime.ResetStopBlocks id
                        this.Wake id)

                stored))

    member _.SendContext(id, source: Source, parts: Part list, ?client: ClientRequest) =
        runtime.Admit(fun () ->
            privateSession id
            |> Result.bind (fun () -> requireOpen id)
            |> Result.bind (fun _ -> store.Queue(id, MessageBody.Input(source, parts), now (), ?client = client)))

    member internal this.ResumeRun(input: MessageId) =
        runtime.Admit(fun () -> store.ResumeRun input |> Result.map this.Wake)

    member this.Interrupt(id: SessionId, ?input: MessageId) =
        runtime.AdmitLifecycle(
            (),
            fun () ->
                let pending =
                    runtime.Run(fun () ->
                        match runtime.BeginInterrupt(id, input) with
                        | Some token -> Some(token, this.InterruptSuspended id)
                        | None ->
                            input |> Option.iter (fun key -> store.CancelQueued(id, key) |> ignore)
                            None)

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
                if store.IsOpen id && runtime.DeferToolChange(id, change) then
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

    member this.Bind(id: SessionId, change: Settings -> Result<Settings, string>, ?requiresIdle: bool) =
        runtime.AdmitLifecycle(fun () ->
            runtime.Run(fun () ->
                requireOpen id
                |> Result.bind (fun current ->
                    change current.settings
                    |> Result.bind (fun next ->
                        let directoryChanged = next.workspace <> current.settings.workspace
                        let modeChanged = next.mode <> current.settings.mode
                        let extrasChanged = next.extraDirs <> current.settings.extraDirs

                        let enteringPlan = modeChanged && next.mode = PermissionMode.Plan

                        let enteringDeny =
                            next.escalation = EscalationPolicy.Deny
                            && current.settings.escalation <> EscalationPolicy.Deny

                        if (extrasChanged || defaultArg requiresIdle false) && not (runtime.IsIdle id) then
                            Error "The Session must be idle before changing extra directories."
                        elif enteringPlan && (isStepping id || runtime.HasSuspendedTurn id) then
                            Error "Stop the current turn before entering Plan mode."
                        elif enteringDeny && (isStepping id || runtime.HasSuspendedTurn id) then
                            Error "Stop the current turn before switching escalation to Deny."
                        elif directoryChanged && runtime.HasSuspendedTurn id then
                            Error "Finish the waiting turn before changing the working directory."
                        else
                            store.Bind(id, (fun _ -> next), ?requiresIdle = requiresIdle)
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
                                elif allow && not (store.IsOpenOnBranch(task.session, task.turn)) then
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

                            let announced = TaskSignal.create ()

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

    member private this.CloseSubtree(id: SessionId, ?autoCloseWhen: Session -> bool, ?seal) =
        runtime.AdmitLifecycle(
            [],
            fun () ->
                let seals, groups =
                    runtime.Run(fun () ->
                        match store.Session id with
                        | Some current when defaultArg autoCloseWhen (fun _ -> true) current ->
                            let active = subtree current |> List.filter openOrActive
                            let closed = active |> List.filter (fun child -> not child.closed) |> List.map _.id

                            if not closed.IsEmpty then
                                store.CloseSessions(
                                    closed,
                                    now (),
                                    ?reporting = (autoCloseWhen |> Option.map (fun _ -> id))
                                )

                                List.iter trackSessionEnd closed

                            let seal = defaultArg seal (this.SealStopped true)
                            let seals = active |> List.map (fun s -> s.id, seal s.id)
                            runtime.ClearClosed closed
                            seals, closed |> List.choose store.GroupOf |> List.distinct
                        | _ -> [], [])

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
                                        id :: (store.DirectChildren id |> List.map _.id)
                                    else
                                        sessions |> List.map _.id

                                let finished = TaskSignal.createCompletion ()

                                runtime.BeginLifecycle(ids, SessionLifecycle.Deleting finished.Task)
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
                                let committed =
                                    finalize (fun () ->
                                        let deleted = store.DeleteRows(id, reclaimed = reclaimed)
                                        runtime.ClearClosed deleted
                                        deleted)

                                match committed with
                                | Error _ -> ()
                                | Ok deleted ->
                                    List.iter (runSessionHook config.onSessionEnded) deleted

                                    try
                                        store.ReclaimDeletedDirectories()
                                    // boundary: Deletion is committed and startup can retry directory reclamation.
                                    with :? Microsoft.Data.Sqlite.SqliteException as failure ->
                                        Trace.TraceWarning(
                                            $"Could not reclaim deleted Session directories: {failure.Message}"
                                        )

                                return committed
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

                                store.CloseSessions(
                                    closed,
                                    now (),
                                    rewind = (id, head, detached, abandonedChildren |> List.map _.id)
                                )

                                let finished = TaskSignal.createCompletion ()

                                runtime.BeginLifecycle(id :: closed, SessionLifecycle.Rewinding finished.Task)

                                for session in closed do
                                    attempt (fun () -> trackSessionEnd session)
                                    attempt (fun () -> (this.SealStopped true) session |> ignore)

                                attempt (fun () -> runtime.ClearSessionProgress id)
                                attempt (fun () -> runtime.ClearClosed closed)

                                let stops = ResizeArray<unit -> Task>()

                                let mutable unfinished = []
                                attempt (fun () -> unfinished <- store.UnfinishedTasks id)

                                for task in unfinished do
                                    if not (kept.Contains task.turn) then
                                        attempt (fun () ->
                                            stops.Add(this.PrepareStop (TaskRecord.toTask task) false))

                                let mutable group = None
                                attempt (fun () -> group <- store.GroupOf id)
                                closed, stops, group, finished))))

        task {
            match prepared with
            | Error reason -> return Error reason
            | Ok(closed, stops, group, finished) ->
                try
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
            task {
                try
                    try
                        token.Token.ThrowIfCancellationRequested()

                        let charge invoke =
                            runtime.ChargeTurn(store, id, token.Token, invoke)

                        return! HostModel.sideQuestion charge config current question view (assemble path) token.Token
                    with :? OperationCanceledException when token.IsCancellationRequested ->
                        return Error "The side question was cancelled or timed out."
                finally
                    this.PublishStepRelease id ignore (fun _ ->
                        if runtime.EndStep(id, not shutdown.IsCancellationRequested && store.IsOpen id, false) then
                            this.ScheduleLoop id false None)
            }

        runtime.Admit(
            Task.FromResult(Error "The host is stopping."),
            fun () ->
                let admitted =
                    requireRunnable id
                    |> Result.bind (fun current ->
                        if shutdown.IsCancellationRequested then
                            Error "The host is stopping."
                        else
                            privateSession id |> Result.map (fun () -> current))

                match admitted with
                | Error reason -> Task.FromResult(Error reason)
                | Ok current when budgetSpent current -> Task.FromResult(Error "The Session budget is spent.")
                | Ok _ when
                    not (runtime.IsIdle id)
                    || store.HasQueued id
                    || not (store.UnfinishedTasks id).IsEmpty
                    ->
                    Task.FromResult(Error "Side questions require an idle Session.")
                | Ok current ->
                    let path = store.Path id

                    let pendingInput =
                        match List.tryLast path with
                        | Some { body = MessageBody.Input _ } -> true
                        | _ -> false

                    if pendingInput || not (Loop.completeToolHistory path) then
                        Task.FromResult(Error "The Session has unfinished main work.")
                    else
                        let view, _, assemble = context.CaptureRequest current (catalog.Adapters current)

                        let source =
                            CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token, cancellation)

                        source.CancelAfter(TimeSpan.FromSeconds 60.)
                        runtime.TryStart(id, false) |> ignore

                        this.LaunchStep(
                            id,
                            run current view.ReportedInputAnchor assemble path,
                            source = source,
                            preserveCancelledResult = Result.isError
                        )
        )

    /// Summarizes the active path now, as the loop does near the context limit. It occupies the Session
    /// like a step, so Interrupt stops it and input waits for it; a busy Session is refused.
    member this.Compact(id: SessionId, ?focus: string) =
        runtime.Admit(fun () ->
            match requireRunnable id with
            | Error message -> Error message
            | Ok current when budgetSpent current -> Error "The Session budget is spent."
            | Ok _ when not (runtime.IsIdle id) || not (runtime.TryStart(id, false)) ->
                Error "The Session is busy; interrupt it or wait before compacting."
            | Ok current ->
                let run (token: OperationCancellation) =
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

                                    let limits = config.contextLimits current.settings

                                    let prefixRequest =
                                        if
                                            Context.estimate view.ReportedInputAnchor candidate >= limits.usableInput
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
                    }

                this.LaunchStep(id, run) |> ignore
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
                    |> Result.map (fun row ->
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
                        row, Set.toList changed)))
            |> Result.map (fun (row, changed) ->
                publish (Event.GroupUpdated(id, changed))
                row))

    member this.DeleteGroup(id) =
        runtime.AdmitLifecycle(fun () ->
            runtime.Run(fun () ->
                let members = store.GetGroup id |> Option.map _.members |> Option.defaultValue []

                store.DeleteGroup id
                |> Result.map (fun () ->
                    for m in members do
                        runtime.InvalidateBinding m.sessionId
                        runtime.PreferOrdinary(m.sessionId, false)

                    this.RevokeGroupTurns(id, fun _ -> true)
                    members |> List.map _.sessionId))
            |> Result.map (fun members -> publish (Event.GroupDeleted(id, members))))

    member this.PostGroupMessage(id, content, dispatch, ?postId) =
        runtime.Admit(fun () -> store.PostGroupMessage(id, content, dispatch, now (), ?postId = postId))
        |> Result.map this.AnnouncePost

    member this.ContinueGroup(id) =
        runtime.Admit(fun () -> store.ContinueGroup(id, now ()))
        |> Result.map (fun sid ->
            try
                publish (Event.GroupUpdated(id, []))
            finally
                this.Wake sid)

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

    member _.NewRootTools(settings, activatedTools) =
        HostTools.offered config false false None (catalog.RootAdapters settings) settings activatedTools false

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
        startedAt, running, pending, taskRunner.MaxTasks

    member _.SessionMetrics(id: SessionId) : int * int = runtime.Metrics id

    /// Observe the committed Session and scheduling state together, using the cached instruction length by default.
    member _.ObserveSession(id: SessionId, ?liveInstructions: bool) =
        context.ObserveSession id (defaultArg liveInstructions false)

    member _.ContextBreakdown(id: SessionId) =
        context.InspectHead id
        |> Option.map (fun (preview, adapters) ->
            Context.breakdown
                (fun name ->
                    adapters.TryFind name
                    |> Option.bind (fun adapter ->
                        if adapter.source.Group.IsSome then
                            Some(ToolSearch.server adapter)
                        else
                            adapter.source.Group))
                preview)

    member _.PreviewRequest(id: SessionId) =
        context.InspectHead id |> Option.map fst

    member internal _.SteppingSessions = runtime.Stepping

    member _.IsStepping(id: SessionId) : bool = isStepping id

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

    member internal _.WithWorktreeCheckout(id, path, ct: CancellationToken, finish) =
        runtime.Admit(
            Task.FromResult(Error "The host is stopping."),
            fun () ->
                task {
                    use linked = CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token, ct)
                    return! worktrees.WithCheckout(id, path, linked.Token, finish)
                }
        )

    member internal this.AcquireWorktree id path ct =
        this.WithWorktreeCheckout(id, path, ct, fun wt _ -> Task.FromResult(Ok wt))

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
