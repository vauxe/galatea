namespace Galatea.Agent

open System
open System.Collections.Generic
open System.IO
open System.Text.Json
open System.Threading
open System.Threading.Tasks

[<RequireQualifiedAccess>]
type private CallReply =
    | Answered of TaskReply
    | Waiting of TaskRecord * reviewedPath: string option * adapter: ToolAdapter option

type private SuspendedTurn =
    { replies: (string * CallReply) list
      interrupted: bool
      settled: TaskCompletionSource<unit> }

[<RequireQualifiedAccess>]
type private InstructionSnapshot =
    | PreparedLength of int
    | Rendered of string

[<RequireQualifiedAccess>]
type DeleteSessionError =
    | NotFound
    | ActiveSubtree
    | Stopping

[<RequireQualifiedAccess>]
type IsolatedSendError =
    | Busy
    | Unavailable of string

/// Stateless compute over a shared store. Scheduling facts live in one immutable `HostState` value updated by
/// pure transitions; the remaining fields are live resources (cancellation, completion signals, running work). Every fact needed to continue a Session is in the store.
type Host(store: Store, config: HostConfig) as this =
    static let maxStopHookBlocks = 3

    let startedAt = config.clock ()

    do
        store.DiscardIsolatedInputs()
        Recovery.recover store (store.RecoveryCandidates()) startedAt

    let gate = obj ()
    let mutable state = HostState.empty
    let suspended = Dictionary<SessionId, SuspendedTurn>()

    let activeToolSteps =
        Dictionary<SessionId, Map<string, ToolAdapter> * TaskCompletionSource<unit>>()

    let activeAdapterTasks = Dictionary<TaskId, ToolSpec * Task>()

    let toolChanges = Dictionary<SessionId, Set<string> -> Set<string>>()
    let promptNotifications = Dictionary<TaskId, TaskCompletionSource<unit>>()
    let instructionSnapshots = Dictionary<SessionId, string * InstructionSnapshot>()

    let mutable stepsIdle =
        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

    let shutdown = new CancellationTokenSource()
    let taskRunner = new HostTaskRunner(store, config, gate, shutdown.Token)
    let stepTokens = Dictionary<SessionId, CancellationTokenSource>()
    let isolatedInputs = Dictionary<SessionId, MessageId>()
    let stepPublications = Dictionary<SessionId, TaskCompletionSource<unit>>()
    let childWaiters = Dictionary<SessionId, TaskCompletionSource<Outcome>>()
    let work = Dictionary<SessionId, HashSet<Task>>()
    let closing = obj ()
    let deleting = HashSet<SessionId>()

    /// Applies a pure transition atomically and returns its result.
    let transition (change: HostState -> HostState * 'result) =
        lock gate (fun () ->
            let next, result = change state

            if state.stepping.IsEmpty && not next.stepping.IsEmpty then
                stepsIdle <- TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
            elif not state.stepping.IsEmpty && next.stepping.IsEmpty then
                stepsIdle.SetResult()

            state <- next
            result)

    let updateState change =
        transition (fun current -> change current, ())

    let catalog = ToolCatalog(config)
    let classifier = config.classifier |> Option.map AutoClassifier.bounded

    let now () = config.clock ()
    let publish event = config.publish event

    let track id (running: Task) =
        lock gate (fun () ->
            match work.TryGetValue id with
            | true, tasks -> tasks.Add running |> ignore
            | false, _ -> work.Add(id, HashSet([ running ])))

        running.ContinueWith(
            (fun (_: Task) ->
                lock gate (fun () ->
                    let tasks = work[id]
                    tasks.Remove running |> ignore

                    if tasks.Count = 0 then
                        work.Remove id |> ignore)),
            TaskScheduler.Default
        )
        |> ignore

    let waitForIdle (timeout: TimeSpan) (pending: unit -> Task array) =
        task {
            let mutable active = pending ()

            if active.Length > 0 && timeout > TimeSpan.Zero then
                use deadline = new CancellationTokenSource()
                let expired = Task.Delay(timeout, deadline.Token)
                let mutable waiting = true

                while active.Length > 0 && waiting do
                    let! finished = Task.WhenAny(Task.WhenAll active, expired)
                    waiting <- finished <> expired
                    active <- pending ()

                deadline.Cancel()

            return active.Length = 0
        }

    let session id =
        store.Session id
        |> Option.defaultWith (fun () -> invalidArg (nameof id) "The Session does not exist.")

    let isOpen id =
        store.Session id |> Option.exists (fun current -> not current.closed)

    let append id body =
        lock gate (fun () ->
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

    let offeredTools (adapters: Map<string, ToolAdapter>) (current: Session) =
        Loop.offered
            config.maxDepth
            (depth current)
            HostTools.builtins
            (adapters |> Map.values |> Seq.map _.spec |> Seq.toList)
            current.settings

    let cachedInstructions (current: Session) =
        match instructionSnapshots.TryGetValue current.id with
        | true, (directory, snapshot) when directory = current.settings.directory -> Some snapshot
        | _ -> None

    let frozenInstructions current =
        match cachedInstructions current with
        | Some(InstructionSnapshot.Rendered rendered) -> Some rendered
        | _ -> None

    let cacheInstructions (current: Session) snapshot =
        if
            instructionSnapshots.Count >= 256
            && not (instructionSnapshots.ContainsKey current.id)
        then
            let idle =
                instructionSnapshots.Keys
                |> Seq.filter (fun id -> not (state.stepping.Contains id))
                |> Seq.toArray

            for id in idle do
                instructionSnapshots.Remove id |> ignore

        instructionSnapshots[current.id] <- current.settings.directory, snapshot

    let freezeInstructions current rendered =
        lock gate (fun () ->
            if (frozenInstructions current).IsNone then
                match store.Session current.id with
                | Some latest when not latest.closed && latest.settings = current.settings ->
                    cacheInstructions current (InstructionSnapshot.Rendered rendered)
                | _ -> ())

    let contextView id =
        lock gate (fun () -> HostState.contextView id state)

    let renderPrefix current (tools: ToolSpec list) frozen =
        frozen
        |> Option.defaultWith (fun () -> config.instructions current (tools |> List.map _.name |> Set.ofList))

    let captureRequest (current: Session) adapters =
        let view = HostState.contextView current.id state
        let frozen = frozenInstructions current
        let tools = offeredTools adapters current

        let assemble path =
            let rendered = renderPrefix current tools frozen

            Context.build current.settings rendered tools (Context.applyMicrocompact view.Compaction path)

        view, frozen.IsSome, assemble

    let inspectHead id =
        lock gate (fun () ->
            store.PreviewInputs id
            |> Option.map (fun (current, queued) ->
                let adapters = catalog.Adapters current
                current, queued, suspended.ContainsKey id, adapters, captureRequest current adapters))
        |> Option.bind (fun (current, queued, suspendedTurn, adapters, (view, frozen, assemble)) ->
            let path, audit = store.PreviewHistory current

            if current.head.IsSome && path.IsEmpty then
                None
            else
                let preview =
                    Context.preview
                        current
                        (assemble path)
                        path
                        view
                        frozen
                        queued
                        suspendedTurn
                        (config.contextWindow current.settings)
                        (config.reservedOutput current.settings)
                        audit

                Some(preview, adapters))

    let instructionLength current =
        let frozen = lock gate (fun () -> frozenInstructions current)

        frozen
        |> Option.map String.length
        |> Option.defaultWith (fun () ->
            (renderPrefix current (offeredTools (catalog.Adapters current) current) None).Length)

    let estimateContext preparedInstructionLength (current: Session) path =
        let view = contextView current.id
        let messages = Context.applyMicrocompact view.Compaction path
        let tools = offeredTools (catalog.Adapters current) current

        let length =
            preparedInstructionLength
            |> Option.defaultWith (fun () ->
                (renderPrefix current tools (lock gate (fun () -> frozenInstructions current))).Length)

        Context.estimateInput view.ReportedInputAnchor length tools messages

    let clearContext id =
        match instructionSnapshots.TryGetValue id with
        | true, (directory, InstructionSnapshot.Rendered rendered) ->
            instructionSnapshots[id] <- directory, InstructionSnapshot.PreparedLength rendered.Length
        | _ -> ()

        updateState (HostState.clearContext id)

    let clearClosed ids =
        for id in ids do
            instructionSnapshots.Remove id |> ignore

            match suspended.TryGetValue id with
            | true, turn ->
                suspended.Remove id |> ignore
                turn.settled.SetResult()
            | _ -> ()

            updateState (HostState.clearSession id)
            config.onSessionCleared id

    let isStepping id =
        lock gate (fun () -> state.stepping.Contains id)

    let publishTask id =
        store.Task id |> Option.iter (Event.TaskChanged >> publish)

    let scheduleLoop id progressed =
        let token = CancellationTokenSource.CreateLinkedTokenSource shutdown.Token
        stepTokens.Add(id, token)

        // Publishing can call back into the host. Wait for the event without holding the host gate.
        let previousPublication =
            match stepPublications.TryGetValue id with
            | true, published -> published.Task :> Task
            | _ -> Task.CompletedTask

        track
            id
            (Task.Run(
                Func<Task>(fun () ->
                    task {
                        do! previousPublication
                        do! this.RunLoop(id, token, progressed)
                    })
            ))

    let wake id =
        lock gate (fun () ->
            if
                not shutdown.IsCancellationRequested
                && isOpen id
                && transition (HostState.wake id)
            then
                scheduleLoop id false)

    /// Queues input and wakes the Session. Input waits for a boundary, so call pairing stays intact.
    let deliver id body =
        lock gate (fun () ->
            if isOpen id then
                store.Queue(id, body, now ()) |> Result.defaultWith invalidOp |> ignore
                wake id)

    let onBranch id origin =
        isOpen id && store.IsOnBranch(id, origin)

    let report (task: TaskRecord) outcome =
        lock gate (fun () ->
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
                elif notify then
                    report task Outcome.Cancelled
        | TaskState.Running, _ -> ignore

    let interruptSuspended id =
        lock gate (fun () ->
            match suspended.TryGetValue id with
            | false, _ -> None
            | true, turn ->
                suspended[id] <- { turn with interrupted = true }

                turn.replies
                |> List.choose (function
                    | _, CallReply.Waiting(record, _, _) ->
                        store.Task record.id |> Option.map (fun task -> prepareStopTask task false)
                    | _ -> None)
                |> Some)

    let stopTask (id: TaskId) =
        let finish =
            lock gate (fun () -> store.Task id |> Option.map (fun task -> prepareStopTask task true))

        finish |> Option.iter (fun stop -> stop ())

    let stopSession (id: SessionId) =
        let token, tasks =
            lock gate (fun () ->
                updateState (HostState.interrupt id)

                let token =
                    match stepTokens.TryGetValue id with
                    | true, token -> Some token
                    | _ -> None

                match suspended.TryGetValue id with
                | true, turn -> suspended[id] <- { turn with interrupted = true }
                | _ -> ()

                token, store.UnfinishedTasks id |> List.map (fun task -> prepareStopTask task true))

        token |> Option.iter cancel

        for stop in tasks do
            stop ()

    let runAgent (current: Session) origin arguments =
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
                            | Some path -> config.childDirectory current.settings.directory path

                        directory
                        |> Result.map (fun directory ->
                            let adapters = catalog.ChildAdapters writable
                            let available = Set.union HostTools.builtInNames (adapters |> Map.keys |> Set.ofSeq)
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
                        lock gate (fun () ->
                            cancellation.ThrowIfCancellationRequested()

                            if not (isOpen current.id) then
                                Error "The Session is closed."
                            elif not (store.IsOnBranch(current.id, origin)) then
                                Error "The calling turn is no longer active."
                            elif writable && (store.Session current.id).Value.settings.mode = PermissionMode.Plan then
                                Error "Plan mode is read-only and cannot spawn writable child Sessions."
                            elif
                                writable
                                && (store.Session current.id).Value.settings.directory
                                   <> current.settings.directory
                            then
                                Error "The parent working directory changed before delegation."
                            else
                                store.CreateAgentSession(settings, current.id, origin, prompt, now (), writable)
                                |> Result.map (fun child ->
                                    let waiter =
                                        TaskCompletionSource<Outcome>(
                                            TaskCreationOptions.RunContinuationsAsynchronously
                                        )

                                    childWaiters[child.id] <- waiter
                                    wake child.id
                                    child, waiter))

                    match started with
                    | Error message -> return Outcome.Failed message
                    | Ok(child, waiter) ->
                        try
                            use _ = cancellation.Register(fun () -> stopSession child.id)
                            let! outcome = waiter.Task.WaitAsync cancellation
                            let (SessionId childId) = child.id

                            return
                                match outcome with
                                | Outcome.Returned parts ->
                                    Outcome.Returned(Part.Text $"Child Session %s{childId}:\n" :: parts)
                                | other -> other
                        finally
                            lock gate (fun () -> childWaiters.Remove child.id |> ignore)
            }

    let sendToAgent (current: Session) origin arguments =
        fun (cancellation: CancellationToken) ->
            let parse root =
                ToolArguments.requiredText BuiltInTool.AgentSend root "session"
                |> Result.bind (fun target ->
                    ToolArguments.requiredText BuiltInTool.AgentSend root "message"
                    |> Result.map (fun message -> SessionId target, message))

            match ToolArguments.parse BuiltInTool.AgentSend parse arguments with
            | Error reason -> Task.FromResult(Outcome.Failed reason)
            | Ok(target, message) ->
                lock gate (fun () ->
                    cancellation.ThrowIfCancellationRequested()

                    match store.Session target with
                    | Some child when
                        child.parent = Some current.id
                        && child.workspaceWrite
                        && (store.Session current.id
                            |> Option.exists (fun parent -> parent.settings.mode = PermissionMode.Plan))
                        ->
                        Outcome.Failed "Plan mode cannot send work to a writable child Session."
                    | Some child when child.parent = Some current.id && not child.closed && onBranch current.id origin ->
                        store.QueueFromAgent(child.id, origin, current.id, message, now ()) |> ignore
                        wake child.id
                        Outcome.Returned [ Part.Text "Sent." ]
                    | _ -> Outcome.Failed "No open child Session has that ID.")
                |> Task.FromResult

    let stopFromTool (current: Session) arguments =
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
                    lock gate (fun () ->
                        store.Task(TaskId target)
                        |> Option.filter (fun task ->
                            store.Session task.session
                            |> Option.exists (fun owner -> not owner.closed && belongsTo current.id owner))
                        |> Option.map (fun task -> prepareStopTask task true))

                match stop with
                | Some stop ->
                    stop ()
                    Task.FromResult(Outcome.Returned [ Part.Text "Stop requested." ])
                | None ->
                    Task.FromResult(Outcome.Failed "No task with that ID belongs to this Session or its descendants.")

    let runTool
        (current: Session)
        origin
        (task: TaskRecord)
        adapter
        reviewedPath
        yieldTurn
        : (string -> unit) -> CancellationToken -> Task<Outcome> =
        match task.name with
        | BuiltInTool.Agent -> fun _ -> runAgent current origin task.arguments
        | BuiltInTool.AgentSend -> fun _ -> sendToAgent current origin task.arguments
        | BuiltInTool.TaskStop -> fun _ -> stopFromTool current task.arguments
        | BuiltInTool.SessionHistory ->
            fun _ cancellation ->
                cancellation.ThrowIfCancellationRequested()

                Task.FromResult(
                    HostHistory.run
                        store
                        config
                        (fun () -> lock gate (fun () -> state.stepping))
                        (estimateContext None)
                        current
                        task.arguments
                )
        | _ ->
            match adapter with
            | None -> fun _ _ -> Task.FromResult(Outcome.Failed "This tool is no longer available.")
            | Some adapter ->
                fun write cancellation ->
                    let commitObservation commit =
                        lock gate (fun () ->
                            if onBranch current.id origin then
                                commit ())

                    let context =
                        HostTools.context
                            current
                            task
                            (store.SessionDirectory current.id)
                            write
                            commitObservation
                            reviewedPath
                            yieldTurn

                    adapter.run context task.arguments cancellation

    let launch (current: Session) (record: TaskRecord) origin delivery adapter reviewedPath yieldTurn =
        if delivery <> TaskDelivery.Suspended then
            updateState (HostState.taskStarted record.id (delivery = TaskDelivery.Background))

        let canRun () = onBranch current.id origin

        let finished outcome =
            if canRun () then
                updateState (HostState.recordToolOutcome current.id outcome)

            if delivery = TaskDelivery.Suspended then
                wake current.id
                Report.None
            else
                transition (HostState.taskFinished record.id outcome)

        let completion, worker =
            taskRunner.Start(
                record,
                canRun,
                (runTool current origin record adapter reviewedPath yieldTurn),
                finished,
                report record
            )

        adapter
        |> Option.iter (fun adapter ->
            lock gate (fun () -> activeAdapterTasks.Add(record.id, (adapter.spec, completion)))

            completion.ContinueWith(
                (fun (_: Task) -> lock gate (fun () -> activeAdapterTasks.Remove record.id |> ignore)),
                TaskScheduler.Default
            )
            |> ignore)

        track current.id worker
        completion

    /// Charges a Session and, for a child, its root, so the root's spend covers the whole tree.
    let addSpend id usage = store.AddSpend(id, usage)

    let compact
        (current: Session)
        focus
        prefixRequest
        (summaryInput: Message list)
        plan
        (cancellation: CancellationToken)
        =
        task {
            let fullPath = store.Path current.id

            match!
                HostModel.summarize
                    config
                    current
                    focus
                    prefixRequest
                    summaryInput
                    plan
                    (addSpend current.id)
                    cancellation
            with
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

                let tools = offeredTools (catalog.Adapters current) current

                let capacity =
                    Context.summaryCapacity
                        (config.contextWindow current.settings)
                        (config.reservedOutput current.settings)
                        (renderPrefix current tools None)
                        tools
                        fullPath.Head
                        trailing

                let readPage head =
                    store.RecentBranch(current.id, head, 256)

                match SummaryRetention.compose config.loadedSkill readPage parent summary capacity cancellation with
                | Error reason ->
                    append current.id (MessageBody.Notice("Compaction failed: " + reason)) |> ignore
                    return false
                | Ok summary ->
                    let appended =
                        lock gate (fun () ->
                            if isOpen current.id then
                                cancellation.ThrowIfCancellationRequested()
                                let appended = store.AppendSummary(current.id, parent, summary, trailing, now ())

                                if not appended.IsEmpty then
                                    clearContext current.id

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

    let answerCall
        (current: Session)
        origin
        (call: ToolCall)
        tool
        hasNextBatch
        remember
        yieldTurn
        (cancellation: CancellationToken)
        =
        task {
            let! decision, usage, reviewedPath =
                HostTools.decide store config classifier (fun () -> depth current) current call tool cancellation

            usage |> Option.iter (addSpend current.id)

            let initial =
                match decision with
                | Decision.Deny reason ->
                    let outcome = Outcome.Denied reason

                    if call.name = SessionHistory.spec.name then
                        TaskState.Done(SessionHistory.boundOutcome config.inlineChars outcome)
                    else
                        TaskState.Done outcome
                | Decision.Ask
                | Decision.Classify -> TaskState.WaitingForPermission current.settings.directory
                | Decision.Allow when call.name = BuiltInTool.AskUser ->
                    match Loop.askUser call.arguments with
                    | Ok _ -> TaskState.WaitingForAnswer
                    | Error reason -> TaskState.Done(Outcome.Failed reason)
                | Decision.Allow -> TaskState.Pending

            let inlineWait =
                match initial, tool, call.name with
                | TaskState.Pending, Some(_, Some adapter), _ ->
                    let wait = adapter.inlineWait call.arguments

                    if
                        wait < TimeSpan.Zero && wait <> Timeout.InfiniteTimeSpan
                        || wait.TotalMilliseconds > float (UInt32.MaxValue - 1u)
                    then
                        invalidOp "The tool returned an invalid inline wait."

                    if wait <> TimeSpan.Zero && hasNextBatch then
                        Timeout.InfiniteTimeSpan
                    else
                        wait
                | TaskState.Pending, _, BuiltInTool.Agent -> TimeSpan.Zero
                | _ -> TimeSpan.FromSeconds 10.

            let background = inlineWait = TimeSpan.Zero
            let adapter = tool |> Option.bind snd

            let admitted =
                lock gate (fun () ->
                    if not cancellation.IsCancellationRequested && isOpen current.id then
                        let record = store.CreateTask(current.id, call, initial, origin)
                        remember record.id

                        match initial with
                        | TaskState.Done outcome -> updateState (HostState.recordToolOutcome current.id outcome)
                        | _ -> ()

                        let completed =
                            if initial = TaskState.Pending then
                                launch
                                    current
                                    record
                                    origin
                                    (if background then
                                         TaskDelivery.Background
                                     else
                                         TaskDelivery.Inline)
                                    adapter
                                    reviewedPath
                                    (if background then ignore else yieldTurn)
                            else
                                Task.CompletedTask

                        Some(record, completed)
                    else
                        None)

            match admitted with
            | None -> return CallReply.Answered(TaskReply.Finished Outcome.Cancelled)
            | Some(record, completed) ->
                match initial with
                | TaskState.Done outcome ->
                    publish (Event.TaskChanged record)
                    return CallReply.Answered(TaskReply.Finished outcome)
                | TaskState.WaitingForPermission _ ->
                    publish (Event.PermissionRequested record)
                    return CallReply.Waiting(record, reviewedPath, adapter)
                | TaskState.WaitingForAnswer ->
                    publish (Event.TaskChanged record)
                    return CallReply.Waiting(record, reviewedPath, adapter)
                | TaskState.Pending when background ->
                    return CallReply.Answered(TaskReply.Started(record.id, record.output))
                | _ ->
                    let! answer =
                        HostTools.reply (HostState.waitEnded >> transition) record completed inlineWait cancellation

                    return CallReply.Answered answer
        }

    let finishTurn (current: Session) (turn: AssistantTurn) (cancellation: CancellationToken) =
        task {
            cancellation.ThrowIfCancellationRequested()

            let canBlock =
                lock gate (fun () ->
                    current.parent.IsNone
                    && isOpen current.id
                    && HostState.stopBlockCount current.id state < maxStopHookBlocks)

            let! outcome =
                if canBlock then
                    config.stop current (Loop.textOf turn.parts) cancellation
                else
                    Task.FromResult(Ok())

            cancellation.ThrowIfCancellationRequested()

            match outcome with
            | Error reason ->
                let appended =
                    append current.id (MessageBody.Input(Source.Harness "hook:stop", [ Part.Text reason ]))

                if appended.IsSome then
                    lock gate (fun () ->
                        if isOpen current.id && not cancellation.IsCancellationRequested then
                            updateState (HostState.incrementStopBlocks current.id))

                return appended.IsSome
            | Ok() ->
                lock gate (fun () -> updateState (HostState.resetStopBlocks current.id))
                return false
        }

    let attachTools adapters id (turn: AssistantTurn) (assistant: StoredMessage) (cancellation: CancellationToken) =
        let origin = assistant.message.id
        let indexed = List.indexed turn.calls
        let replies = Array.create indexed.Length None
        let admitted = Array.create indexed.Length None
        let mutable committed = false
        let mutable yieldRequested = 0

        let yieldTurn () =
            Interlocked.Exchange(&yieldRequested, 1) |> ignore

        let settle failure =
            lock gate (fun () ->
                if not (isOpen id) then
                    [], []
                else
                    let cancelled = ResizeArray<TaskId>()

                    let results =
                        indexed
                        |> List.map (fun (index, call) ->
                            let answer =
                                match replies[index] with
                                | Some(CallReply.Answered answer) -> answer
                                | _ ->
                                    match admitted[index] |> Option.bind store.Task with
                                    | Some record when taskRunner.IsActive record.id ->
                                        match transition (HostState.waitEnded record.id) with
                                        | Report.Inline outcome -> TaskReply.Finished outcome
                                        | _ -> TaskReply.Started(record.id, record.output)
                                    | Some({ state = TaskState.Done outcome } as record) ->
                                        transition (HostState.waitEnded record.id) |> ignore
                                        TaskReply.Finished outcome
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
                    messages, cancelled)

        let publishSettlement (messages, cancelled) =
            cancelled |> List.iter publishTask
            messages |> List.iter (Event.MessageAppended >> publish)

        let answer (stopAdmission: CancellationTokenSource) current hasNextBatch (index, (call, tool)) =
            task {
                try
                    if stopAdmission.IsCancellationRequested then
                        return Ok(index, CallReply.Answered(TaskReply.Finished Outcome.Cancelled))
                    else
                        let! reply =
                            answerCall
                                current
                                origin
                                call
                                tool
                                hasNextBatch
                                (fun id -> admitted[index] <- Some id)
                                yieldTurn
                                stopAdmission.Token

                        return Ok(index, reply)
                // boundary: Keep successful sibling replies when another tool fails admission.
                with failure ->
                    stopAdmission.Cancel()
                    return Error failure
            }

        let collect (answers: Result<int * CallReply, exn> seq) =
            for result in answers do
                match result with
                | Ok(index, reply) -> replies[index] <- Some reply
                | Error _ -> ()

            answers
            |> Seq.tryPick (function
                | Error failure -> Some failure
                | Ok _ -> None)
            |> Option.iter (Runtime.ExceptionServices.ExceptionDispatchInfo.Throw)

        task {
            use stopAdmission = CancellationTokenSource.CreateLinkedTokenSource cancellation

            try
                publish (Event.MessageAppended assistant)
                updateState (HostState.resetStopBlocks id)
                let current = session id

                let batches =
                    indexed
                    |> List.map (fun (index, call) -> index, (call, ToolCatalog.Find(adapters, call.name)))
                    |> Loop.toolBatches (fun (_, (_, tool)) -> Option.exists (fst >> Loop.isConcurrencySafe) tool)
                    |> List.indexed

                let last = batches.Length - 1

                for index, (batch, concurrent) in batches do
                    let answer = answer stopAdmission current (index < last)

                    if concurrent then
                        let! answers = batch |> List.map answer |> Task.WhenAll
                        collect answers
                    else
                        for call in batch do
                            let! reply = answer call
                            collect [ reply ]

                let messages, cancelled, yielded =
                    lock gate (fun () ->
                        if not (isOpen id) then
                            [], [], false
                        elif cancellation.IsCancellationRequested then
                            let messages, cancelled = settle None
                            messages, cancelled, false
                        else
                            let ordered =
                                indexed |> List.map (fun (index, call) -> call.id, Option.get replies[index])

                            if
                                ordered
                                |> List.exists (function
                                    | _, CallReply.Waiting _ -> true
                                    | _ -> false)
                            then
                                suspended[id] <-
                                    { replies = ordered
                                      interrupted = false
                                      settled =
                                        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously) }

                                committed <- true
                                [], [], false
                            else
                                let results =
                                    ordered
                                    |> List.map (function
                                        | call, CallReply.Answered answer -> call, answer
                                        | _ -> invalidOp "A waiting call requires a suspended turn.")

                                let messages = store.AppendTurnResults(id, results, now ())
                                committed <- true

                                let yielded =
                                    Volatile.Read(&yieldRequested) <> 0
                                    && (results
                                        |> List.forall (function
                                            | _, TaskReply.Finished(Outcome.Returned _) -> true
                                            | _ -> false))

                                messages, [], yielded)

                publishSettlement (messages, cancelled)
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
                transition (fun state -> HostState.interrupt id state, ())
                return false
        }

    /// One model step and its tool calls. Returns whether the loop should continue.
    let stepWithTools adapters (current: Session) (cancellation: CancellationToken) =
        task {
            cancellation.ThrowIfCancellationRequested()

            let path = store.Path current.id
            let after = List.tryLast path |> Option.map _.id

            let buildRequest path =
                let view, _, assemble = lock gate (fun () -> captureRequest current adapters)
                let request = assemble path
                freezeInstructions current request.instructions
                view, request

            let view, request = buildRequest path
            let window = config.contextWindow current.settings
            let reserved = config.reservedOutput current.settings

            let! prepared =
                if Context.needsCompaction window reserved (Context.estimate view.ReportedInputAnchor request) then
                    task {
                        let candidate =
                            Context.selectMicrocompaction config.loadedSkill view.Compaction path

                        let candidateRequest =
                            match candidate with
                            | Some _ ->
                                { request with
                                    messages = Context.applyMicrocompact candidate path }
                            | None -> request

                        let fits =
                            let input = Context.estimate None candidateRequest

                            not (Context.needsCompaction window reserved input)
                            && decimal input + decimal reserved < decimal window
                                                                  * decimal Context.microcompactTargetPercent
                                                                  / 100M

                        match candidate with
                        | Some next when fits ->
                            let pinned =
                                lock gate (fun () ->
                                    cancellation.ThrowIfCancellationRequested()

                                    if isOpen current.id then
                                        updateState (HostState.setMicrocompaction current.id next)
                                        true
                                    else
                                        false)

                            return if pinned then Some(after, candidateRequest) else None
                        | _ ->
                            let plan = Option.orElse view.Compaction candidate
                            let! compacted = compact current None None candidateRequest.messages plan cancellation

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

                let! result =
                    task {
                        match! HostModel.stream config current after request cancellation with
                        | Error error when error.kind = ProviderErrorKind.ContextLimit && not error.started ->
                            let plan = (contextView current.id).Compaction
                            let! compacted = compact current None None request.messages plan cancellation

                            if compacted then
                                let path = store.Path current.id

                                return!
                                    HostModel.stream
                                        config
                                        current
                                        (List.tryLast path |> Option.map _.id)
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
                    addSpend current.id turn.usage

                    let assistant =
                        lock gate (fun () ->
                            match store.Session current.id with
                            | Some latest when not latest.closed ->
                                let stored = store.Append(current.id, MessageBody.Assistant turn, now ())

                                if
                                    turn.usage.input > 0L
                                    && latest.settings = current.settings
                                    && (frozenInstructions latest).IsSome
                                then
                                    updateState (HostState.recordReportedInput current.id stored.message.id)

                                Some stored
                            | _ -> None)

                    match assistant with
                    | None -> return false
                    | Some assistant when turn.calls.IsEmpty ->
                        publish (Event.MessageAppended assistant)
                        return! finishTurn current turn cancellation
                    | Some assistant -> return! attachTools adapters current.id turn assistant cancellation
        }

    let syncTools id change =
        match store.Session id with
        | Some current when not current.closed ->
            let tools = change current.settings.tools
            instructionSnapshots.Remove id |> ignore
            updateState (HostState.invalidateReportedInput id)

            if tools = current.settings.tools then
                true
            else
                store.Bind(id, fun settings -> { settings with tools = tools }) |> Result.isOk
        | _ -> false

    let step (current: Session) cancellation =
        match config.toolSnapshot with
        | None -> stepWithTools (catalog.Adapters current) current cancellation
        | Some _ ->
            task {
                let completion =
                    TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                let current, adapters =
                    lock gate (fun () ->
                        let latest = session current.id
                        let adapters = catalog.Adapters latest
                        activeToolSteps.Add(current.id, (adapters, completion))
                        latest, adapters)

                try
                    return! stepWithTools adapters current cancellation
                finally
                    try
                        let changed =
                            lock gate (fun () ->
                                activeToolSteps.Remove current.id |> ignore

                                match toolChanges.TryGetValue current.id with
                                | true, change ->
                                    toolChanges.Remove current.id |> ignore
                                    syncTools current.id change
                                | _ -> false)

                        if changed then
                            publish (Event.SessionChanged current.id)
                    finally
                        completion.SetResult()
            }

    let resumeTurn (current: Session) =
        let ready, messages =
            lock gate (fun () ->
                match suspended.TryGetValue current.id with
                | false, _ -> true, []
                | true, turn ->
                    let tasks =
                        turn.replies
                        |> List.choose (function
                            | _, CallReply.Waiting(record, path, adapter) ->
                                Some(store.Task record.id |> Option.get, path, adapter)
                            | _ -> None)

                    if
                        tasks
                        |> List.exists (fun (task, _, _) ->
                            taskRunner.IsActive task.id || promptNotifications.ContainsKey task.id)
                    then
                        false, []
                    else
                        match tasks |> List.tryFind (fun (task, _, _) -> task.state = TaskState.Approved) with
                        | Some(task, path, adapter) ->
                            launch current task task.turn TaskDelivery.Suspended adapter path ignore
                            |> ignore

                            false, []
                        | None when tasks |> List.exists (fun (task, _, _) -> TaskState.isWaiting task.state) ->
                            false, []
                        | None ->
                            let outcomes =
                                tasks
                                |> List.map (fun (task, _, _) ->
                                    match task.state with
                                    | TaskState.Done outcome -> task.id, outcome
                                    | _ -> invalidOp "The suspended tool has no outcome.")
                                |> Map.ofList

                            let replies =
                                turn.replies
                                |> List.map (fun (id, reply) ->
                                    id,
                                    (match reply with
                                     | CallReply.Answered answer -> answer
                                     | CallReply.Waiting(record, _, _) -> TaskReply.Finished outcomes[record.id]))

                            let notice = if turn.interrupted then Some "Interrupted." else None

                            let messages =
                                store.AppendTurnResults(current.id, replies, now (), ?notice = notice)

                            suspended.Remove current.id |> ignore
                            turn.settled.SetResult()

                            if turn.interrupted then
                                updateState (HostState.interrupt current.id)

                            not turn.interrupted, messages)

        messages |> List.iter (Event.MessageAppended >> publish)
        ready, not messages.IsEmpty

    let childFinished id =
        lock gate (fun () ->
            if
                isOpen id
                && not (isStepping id)
                && not (suspended.ContainsKey id)
                && (store.UnfinishedTasks id).IsEmpty
            then
                let outcome = Loop.childOutcome (store.Head id |> Option.map _.body)

                match childWaiters.TryGetValue id, (session id).parent, outcome with
                | (true, waiter), _, _ ->
                    childWaiters.Remove id |> ignore
                    waiter.TrySetResult outcome |> ignore
                // A follow-up finished after the spawning task: report to the parent directly.
                | _, Some parent, Outcome.Returned parts -> deliver parent (MessageBody.Input(Source.Agent id, parts))
                | _, Some parent, Outcome.Failed text ->
                    deliver parent (MessageBody.Input(Source.Agent id, [ Part.Text text ]))
                | _ -> ())

    let releaseIsolatedInput id =
        match isolatedInputs.TryGetValue id with
        | true, receipt ->
            store.DiscardIsolatedInputs(receipt)
            isolatedInputs.Remove id
        | _ -> false

    let publishStepRelease id (token: CancellationTokenSource) settle =
        let published =
            TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

        try
            lock gate (fun () ->
                stepTokens.Remove id |> ignore
                stepPublications.Add(id, published)
                settle ())

            publish (Event.SessionChanged id)
        finally
            lock gate (fun () ->
                stepPublications.Remove id |> ignore
                published.SetResult())

            token.Dispose()

    let finishStep id (token: CancellationTokenSource) progressed =
        publishStepRelease id token (fun () ->
            let released = not (suspended.ContainsKey id) && releaseIsolatedInput id

            let again =
                transition (fun current ->
                    let next, again = HostState.loopEnded id current

                    let again =
                        again
                        || (released
                            && not token.IsCancellationRequested
                            && store.HasQueued(id, requiringStep = true))

                    if again && not shutdown.IsCancellationRequested && isOpen id then
                        HostState.wake id next
                    else
                        HostState.resetTurnSteps id next, false)

            if again then
                scheduleLoop id progressed
            elif not shutdown.IsCancellationRequested && isOpen id then
                store.TryMarkClean(id, Recovery.plan)

                if progressed && (session id).parent.IsSome then
                    childFinished id)

    let runLoop id (token: CancellationTokenSource) previouslyProgressed =
        task {
            let mutable progressed = previouslyProgressed

            try
                try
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
                                lock gate (fun () ->
                                    token.Token.ThrowIfCancellationRequested()

                                    if isOpen id then
                                        let isolated =
                                            match isolatedInputs.TryGetValue id with
                                            | true, input -> Some input
                                            | _ -> None

                                        let attached = store.AttachQueued(id, ?isolated = isolated)
                                        updateState (HostState.clearRerun id)

                                        if
                                            attached
                                            |> List.exists (fun stored ->
                                                match stored.message.body with
                                                | MessageBody.Input(Source.User, _) -> true
                                                | _ -> false)
                                        then
                                            updateState (HostState.resetStopBlocks id)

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
                                lock gate (fun () ->
                                    if isOpen id then
                                        updateState (HostState.modelStepped id))

                                progressed <- true
                                let! more = step current token.Token
                                firstIteration <- false
                                continuing <- more
                with
                | :? OperationCanceledException when token.IsCancellationRequested ->
                    if not shutdown.IsCancellationRequested then
                        transition (fun s -> HostState.interrupt id s, ())

                        match interruptSuspended id with
                        | Some stops ->
                            stops |> List.iter (fun stop -> stop ())
                            wake id
                        | None -> append id (MessageBody.Notice "Interrupted.") |> ignore
                // boundary: A failed step stops this Session's loop with a visible notice; other Sessions continue.
                | failure ->
                    append id (MessageBody.Notice("The Session stopped after an internal error: " + failure.Message))
                    |> ignore

                    transition (fun s -> HostState.interrupt id s, ())
            finally
                finishStep id token progressed
        }

    let stopClosed id =
        let token, tasks, changed, messages =
            lock gate (fun () ->
                releaseIsolatedInput id |> ignore
                updateState (HostState.interrupt id)

                let token =
                    match stepTokens.TryGetValue id with
                    | true, token -> Some token
                    | _ -> None

                let tasks =
                    store.UnfinishedTasks id
                    |> List.choose (fun task ->
                        match taskRunner.TryGet task.id with
                        | true, (token, _) -> Some token
                        | _ -> None)

                let changed, messages = store.Recover(id, Recovery.close, now ())

                match childWaiters.TryGetValue id with
                | true, waiter ->
                    childWaiters.Remove id |> ignore
                    waiter.TrySetResult(Outcome.Unknown "The child Session was closed.") |> ignore
                | _ -> ()

                token, tasks, changed, messages)

        token |> Option.iter cancel
        tasks |> List.iter cancel
        changed |> List.iter publishTask
        messages |> List.iter (Event.MessageAppended >> publish)
        publish (Event.SessionChanged id)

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

    static member BuiltInTools = HostTools.builtins

    member private _.RunLoop(id, token, progressed) : Task = runLoop id token progressed :> Task

    member _.RuntimeMetrics() =
        let running, pending = taskRunner.Counts
        startedAt, running, pending, config.maxTasks

    member _.SessionMetrics(id: SessionId) : int * int =
        lock gate (fun () ->
            defaultArg (state.turnSteps.TryFind id) 0, defaultArg (state.consecutiveToolFailures.TryFind id) 0)

    member _.InstructionLength(current: Session) = instructionLength current

    member _.EstimateContext(current: Session, path: Message list, ?preparedInstructionLength: int) =
        estimateContext preparedInstructionLength current path

    member _.EstimateCachedContext(current: Session, path: Message list) =
        let length =
            match lock gate (fun () -> cachedInstructions current) with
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
            Context.breakdown (fun name -> adapters.TryFind name |> Option.bind ToolAdapter.mcpPrefix) preview)

    member _.PreviewRequest(id: SessionId) = inspectHead id |> Option.map fst

    member _.IsStepping(id: SessionId) : bool = isStepping id

    /// The derived display state of a Session, or None when it does not exist.
    member _.State(id: SessionId, ?rootOnly: bool) =
        store.Session id
        |> Option.filter (fun current -> not (defaultArg rootOnly false) || current.parent.IsNone)
        |> Option.map (fun current -> Loop.sessionState current (store.UnfinishedTasks id) (isStepping id))

    /// Whether a Session is running or waiting for the user. A supervisor stays alive while true.
    member _.Busy() =
        lock gate (fun () -> not state.stepping.IsEmpty || store.HasUnfinishedTasks())

    member _.CreateSession
        (
            settings: Settings,
            ?title: string,
            ?id: SessionId,
            ?selector: string,
            ?preparedInstructionLength: int,
            ?budget: int64
        ) =
        lock gate (fun () ->
            store.CreateSession(settings, None, title, now (), ?id = id, ?selector = selector, ?budget = budget)
            |> Result.map (fun current ->
                preparedInstructionLength
                |> Option.iter (InstructionSnapshot.PreparedLength >> cacheInstructions current)

                current))

    /// Rolls back creation while the caller still holds exclusive access to the new Session.
    member _.DiscardNewSession(id: SessionId) =
        lock gate (fun () ->
            instructionSnapshots.Remove id |> ignore
            store.Delete id |> ignore)

    member _.Send(id, parts: Part list, ?client: ClientRequest) =
        lock gate (fun () ->
            requireOpen id
            |> Result.bind (fun _ -> store.Queue(id, MessageBody.Input(Source.User, parts), now (), ?client = client))
            |> Result.map (fun stored ->
                if stored.queued then
                    updateState (HostState.resetStopBlocks id)
                    wake id

                stored))

    /// Starts a channel turn once ordinary work has drained.
    member _.SendIsolated(id, parts: Part list) =
        lock gate (fun () ->
            requireOpen id
            |> Result.mapError IsolatedSendError.Unavailable
            |> Result.bind (fun _ ->
                if shutdown.IsCancellationRequested then
                    Error(IsolatedSendError.Unavailable "The host is stopping.")
                elif isStepping id || suspended.ContainsKey id then
                    Error IsolatedSendError.Busy
                elif store.HasQueued(id, requiringStep = true) then
                    wake id
                    Error IsolatedSendError.Busy
                else
                    let stored = store.QueueIsolated(id, parts, now ())
                    isolatedInputs.Add(id, stored.message.id)
                    updateState (HostState.resetStopBlocks id)
                    wake id
                    Ok stored))

    member _.IsolatedInput(id: SessionId) =
        lock gate (fun () ->
            match isolatedInputs.TryGetValue id with
            | true, input -> Some input
            | _ -> None)

    member _.SendContext(id, parts: Part list, ?client: ClientRequest) =
        lock gate (fun () ->
            requireOpen id
            |> Result.bind (fun _ ->
                store.Queue(id, MessageBody.Input(Source.Harness "user-shell", parts), now (), ?client = client)))

    member _.Interrupt(id: SessionId) =
        let token, stops =
            lock gate (fun () ->
                updateState (HostState.interrupt id)

                let token =
                    match stepTokens.TryGetValue id with
                    | true, token -> Some token
                    | _ -> None

                token, interruptSuspended id)

        match stops with
        | Some stops ->
            stops |> List.iter (fun stop -> stop ())
            wake id
        | None -> token |> Option.iter cancel

    /// Swaps the catalog and returns a drain for work that still owns retired adapters.
    member _.ReplaceToolSnapshot(retired: ToolSpec list, replace: unit -> unit) =
        let isRetired spec =
            retired |> List.exists (fun previous -> obj.ReferenceEquals(previous, spec))

        let draining () =
            lock gate (fun () ->
                [| for adapters, completion in activeToolSteps.Values do
                       if adapters |> Map.exists (fun _ adapter -> isRetired adapter.spec) then
                           yield completion.Task :> Task

                   for turn in suspended.Values do
                       if
                           turn.replies
                           |> List.exists (function
                               | _, CallReply.Waiting(_, _, Some adapter) -> isRetired adapter.spec
                               | _ -> false)
                       then
                           yield turn.settled.Task :> Task

                   for spec, completion in activeAdapterTasks.Values do
                       if isRetired spec && not completion.IsCompleted then
                           yield completion |])

        lock gate replace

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
        lock gate (fun () ->
            if activeToolSteps.ContainsKey id && isOpen id then
                match toolChanges.TryGetValue id with
                | true, prior -> toolChanges[id] <- prior >> change
                | _ -> toolChanges.Add(id, change)

                true
            else
                syncTools id change)

    member _.Bind(id: SessionId, change: Settings -> Result<Settings, string>) =
        lock gate (fun () ->
            requireOpen id
            |> Result.bind (fun current ->
                change current.settings
                |> Result.bind (fun next ->
                    let directoryChanged = next.directory <> current.settings.directory
                    let modeChanged = next.mode <> current.settings.mode

                    let instructionsChanged =
                        directoryChanged
                        || next.tools <> current.settings.tools
                        || modeChanged
                        || next.instructions <> current.settings.instructions

                    let enteringPlan = modeChanged && next.mode = PermissionMode.Plan

                    if enteringPlan && (isStepping id || suspended.ContainsKey id) then
                        Error "Stop the current turn before entering Plan mode."
                    elif directoryChanged && suspended.ContainsKey id then
                        Error "Finish the waiting turn before changing the working directory."
                    else
                        store.Bind(id, fun _ -> next)
                        |> Result.map (fun () ->
                            if next <> current.settings then
                                updateState (HostState.invalidateReportedInput id)

                            if instructionsChanged then
                                instructionSnapshots.Remove id |> ignore))))

    member _.Answer(id: TaskId, allow: bool, ?beforeApprove: unit -> Result<unit, string>) =
        let outcome = Outcome.Denied "The user denied this call."

        lock gate (fun () ->
            let answer =
                match store.Task id with
                | Some({ state = TaskState.WaitingForPermission directory } as task) ->
                    requireOpen task.session
                    |> Result.bind (fun current ->
                        if allow && current.settings.directory <> directory then
                            Error "The working directory changed after this permission prompt opened."
                        elif allow && not (onBranch task.session task.turn) then
                            Error "The calling turn is no longer active."
                        elif allow then
                            (match beforeApprove with
                             | Some persist -> persist ()
                             | None -> Ok())
                            |> Result.map (fun () ->
                                store.SetTaskState(id, TaskState.Approved, now ()) |> ignore
                                task)
                        else
                            store.SetTaskState(id, TaskState.Done outcome, now ()) |> ignore
                            Ok task)
                | _ -> Error "No permission prompt is open for that task."

            answer
            |> Result.map (fun task ->
                let announced =
                    TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                promptNotifications.Add(id, announced)
                task, announced))
        |> Result.map (fun (task, announced) ->
            try
                publishTask id
            finally
                lock gate (fun () ->
                    promptNotifications.Remove id |> ignore

                    try
                        wake task.session
                    finally
                        announced.SetResult()))

    /// Answers an open `ask_user` question and wakes its issuing turn.
    member _.Respond(id: TaskId, text: string) =
        let outcome = Outcome.Returned [ Part.Text("The user answered: " + text) ]

        lock gate (fun () ->
            match store.Task id with
            | Some({ state = TaskState.WaitingForAnswer } as task) ->
                requireOpen task.session
                |> Result.map (fun _ ->
                    store.SetTaskState(id, TaskState.Done outcome, now ()) |> ignore
                    updateState (HostState.recordToolOutcome task.session outcome)
                    task)
            | _ -> Error "No question is open for that task.")
        |> Result.map (fun task ->
            publishTask id
            wake task.session)

    member _.StopTask(id: TaskId) = stopTask id

    member _.Close(id: SessionId) =
        lock closing (fun () ->
            let stopping =
                lock gate (fun () ->
                    match store.Session id with
                    | Some current ->
                        let active = subtree current |> List.filter openOrActive

                        let closed = active |> List.filter (fun child -> not child.closed) |> List.map _.id

                        if not closed.IsEmpty then
                            store.CloseSessions closed
                            clearClosed closed

                        active |> List.map (fun (current: Session) -> current.id)
                    | None -> [])

            stopping |> List.iter stopClosed)

    member this.Delete
        (
            id: SessionId,
            force: bool,
            ?finalizeDeletion:
                (unit -> Result<SessionId list, DeleteSessionError>) -> Result<SessionId list, DeleteSessionError>
        ) : Task<Result<SessionId list, DeleteSessionError>> =
        let stopping =
            lock closing (fun () ->
                let target = lock gate (fun () -> store.Session id |> Option.map subtree)

                match target with
                | None -> Error DeleteSessionError.NotFound
                | Some sessions when sessions |> List.exists (fun session -> deleting.Contains session.id) ->
                    Error DeleteSessionError.Stopping
                | Some sessions when not force && List.exists openOrActive sessions ->
                    Error DeleteSessionError.ActiveSubtree
                | Some sessions ->
                    let ids =
                        if force then
                            this.Close id
                            // Closing can capture a child created after the initial subtree read.
                            id :: (store.Descendants id |> List.map _.id)
                        else
                            sessions |> List.map _.id

                    for session in ids do
                        deleting.Add session |> ignore

                    Ok ids)

        task {
            match stopping with
            | Error refusal -> return Error refusal
            | Ok ids ->
                let activeWork session =
                    match work.TryGetValue session with
                    | true, tasks -> tasks |> Seq.filter (fun task -> not task.IsCompleted)
                    | false, _ -> Seq.empty

                let pending () =
                    lock gate (fun () -> ids |> Seq.collect activeWork |> Seq.toArray)

                try
                    do! Task.Yield()
                    let! idle = waitForIdle (TimeSpan.FromSeconds 5.) pending

                    if not idle then
                        return Error DeleteSessionError.Stopping
                    else
                        let mutable deleted = []

                        let remove () =
                            lock closing (fun () ->
                                lock gate (fun () ->
                                    match store.Session id with
                                    | None -> Error DeleteSessionError.NotFound
                                    | Some current when
                                        subtree current
                                        |> List.exists (fun child ->
                                            openOrActive child || not (Seq.isEmpty (activeWork child.id)))
                                        ->
                                        Error DeleteSessionError.Stopping
                                    | Some _ ->
                                        deleted <- store.DeleteRows id
                                        clearClosed deleted
                                        Ok deleted))

                        try
                            return defaultArg finalizeDeletion (fun remove -> remove ()) remove
                        finally
                            store.DeleteDirectories deleted
                finally
                    lock closing (fun () ->
                        for session in ids do
                            deleting.Remove session |> ignore)
        }

    member _.SideQuestion(id: SessionId, question: string, cancellation: CancellationToken) =
        let run (current: Session) view assemble path (token: CancellationTokenSource) =
            task {
                try
                    try
                        token.Token.ThrowIfCancellationRequested()

                        return!
                            HostModel.sideQuestion
                                config
                                current
                                question
                                view
                                (assemble path)
                                (addSpend id)
                                token.Token
                    with :? OperationCanceledException when token.IsCancellationRequested ->
                        return Error "The side question was cancelled or timed out."
                finally
                    publishStepRelease id token (fun () ->
                        let again = transition (HostState.loopEnded id)

                        if again && not shutdown.IsCancellationRequested && isOpen id then
                            wake id)
            }

        lock gate (fun () ->
            let admitted =
                requireOpen id
                |> Result.bind (fun current ->
                    if shutdown.IsCancellationRequested then
                        Error "The host is stopping."
                    elif budgetSpent current then
                        Error "The Session budget is spent."
                    elif
                        isStepping id
                        || suspended.ContainsKey id
                        || stepPublications.ContainsKey id
                        || isolatedInputs.ContainsKey id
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
                            let view, _, assemble = captureRequest current (catalog.Adapters current)

                            let token =
                                CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token, cancellation)

                            token.CancelAfter(TimeSpan.FromSeconds 60.)
                            transition (HostState.tryBegin id) |> ignore
                            stepTokens.Add(id, token)

                            let worker =
                                Task.Run<Result<string, string>>(fun () ->
                                    run current view.ReportedInputAnchor assemble path token)

                            track id worker
                            Ok worker)

            match admitted with
            | Ok worker -> worker
            | Error reason -> Task.FromResult(Error reason))

    /// Summarizes the active path now, as the loop does near the context limit. It occupies the Session
    /// like a step, so Interrupt stops it and input waits for it; a busy Session is refused.
    member _.Compact(id: SessionId, ?focus: string) =
        lock gate (fun () ->
            match requireOpen id with
            | Error message -> Error message
            | Ok current when budgetSpent current -> Error "The Session budget is spent."
            | Ok _ when
                suspended.ContainsKey id
                || stepPublications.ContainsKey id
                || not (transition (HostState.tryBegin id))
                ->
                Error "The Session is busy; interrupt it or wait before compacting."
            | Ok current ->
                let token = CancellationTokenSource.CreateLinkedTokenSource shutdown.Token
                stepTokens[id] <- token

                let run () =
                    task {
                        try
                            try
                                token.Token.ThrowIfCancellationRequested()

                                match store.Path id with
                                | [] -> ()
                                | path ->
                                    let view, _, assemble =
                                        lock gate (fun () -> captureRequest current (catalog.Adapters current))

                                    let request = assemble path

                                    let prompt =
                                        HostModel.compactionPrompt
                                            config
                                            current
                                            (HostModel.withFocus focus Loop.compactionInstructions)

                                    let candidate =
                                        { request with
                                            messages = request.messages @ [ prompt ] }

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
                                            freezeInstructions current request.instructions
                                            Some candidate

                                    let! _ =
                                        compact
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
                            finishStep id token false
                    }

                track id (Task.Run(fun () -> run () :> Task))
                Ok())

    member _.Rewind(id: SessionId, head: MessageId option, ?expectedHead: MessageId option) =
        lock gate (fun () ->
            requireOpen id
            |> Result.bind (fun session ->
                if isStepping id || suspended.ContainsKey id then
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
                                store.AgentInputs child.id
                                |> List.exists (fun (stored, origin) ->
                                    match stored.message.body with
                                    | MessageBody.Input(Source.Agent parent, _) when parent = id ->
                                        match origin with
                                        | Some turn -> not (kept.Contains turn)
                                        | None ->
                                            invalidOp
                                                "An input from a parent Session must have an initiating turn."
                                    | _ -> false))

                        let closed =
                            abandonedChildren
                            |> List.collect (fun child -> child :: store.Descendants child.id)
                            |> List.filter (fun child -> not child.closed)
                            |> List.map _.id

                        store.CloseSessions(closed, rewind = (id, head, detached))
                        clearContext id
                        updateState (HostState.resetSessionMetrics id)
                        config.onSessionCleared id
                        clearClosed closed

                        let stops =
                            store.UnfinishedTasks id
                            |> List.filter (fun task -> not (kept.Contains task.turn))
                            |> List.map (fun task -> prepareStopTask task false)

                        closed, stops)))
        |> Result.map (fun (closed, stops) ->
            for stop in stops do
                stop ()

            closed |> List.iter stopClosed
            store.TryMarkClean(id, Recovery.plan)
            publish (Event.SessionChanged id))

    /// Drains accepted steps, including approved calls, until only background work or user prompts remain.
    member _.WhenStepsIdle(timeout: TimeSpan) =
        waitForIdle timeout (fun () ->
            lock gate (fun () ->
                if state.stepping.IsEmpty then
                    [| for published in stepPublications.Values do
                           yield published.Task :> Task

                       for KeyValue(id, turn) in suspended do
                           let pending =
                               turn.replies
                               |> List.choose (function
                                   | _, CallReply.Waiting(record, _, _) ->
                                       match promptNotifications.TryGetValue record.id with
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
                    [| stepsIdle.Task :> Task |]))

    /// Waits until no Session loop or task of this host is running.
    member _.WhenIdle(timeout: TimeSpan) =
        waitForIdle timeout (fun () ->
            lock gate (fun () ->
                work.Values
                |> Seq.collect id
                |> Seq.filter (fun task -> not task.IsCompleted)
                |> Seq.toArray))

    interface IDisposable with
        member this.Dispose() =
            try
                try
                    shutdown.Cancel()
                finally
                    this.WhenIdle(TimeSpan.FromSeconds 5.).Wait()

                    lock gate (fun () ->
                        for turn in suspended.Values do
                            turn.settled.TrySetResult() |> ignore

                        suspended.Clear())
            finally
                shutdown.Dispose()
                (taskRunner :> IDisposable).Dispose()
