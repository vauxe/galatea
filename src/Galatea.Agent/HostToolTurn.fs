namespace Galatea.Agent

open System
open System.Collections.Generic
open System.Diagnostics
open System.Threading
open System.Threading.Tasks

type internal HostToolTurnPorts =
    {
        store: Store
        config: HostConfig
        runtime: HostRuntime
        classifier: Classifier option
        isOpen: SessionId -> bool
        launch:
            Session -> TaskRecord -> MessageId -> TaskDelivery -> ToolAdapter option -> Target -> (unit -> unit) -> Task
        session: SessionId -> Session
        publishTask: TaskId -> unit
        taskRunner: HostTaskRunner
    }

type internal HostToolTurn(ports: HostToolTurnPorts) =
    let store = ports.store
    let config = ports.config
    let runtime = ports.runtime
    let classifier = ports.classifier
    let isOpen = ports.isOpen
    let launch = ports.launch
    let publish event = config.publish event
    let session = ports.session
    let publishTask = ports.publishTask
    let taskRunner = ports.taskRunner
    let now () = config.clock ()

    let answerCall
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
                | Decision.Classify -> TaskState.WaitingForPermission current.settings.directory
                | Decision.Allow when call.name = BuiltInTool.AskUser ->
                    match Loop.askUser call.arguments with
                    | Ok _ -> TaskState.WaitingForAnswer
                    | Error reason -> TaskState.Done(Outcome.Failed reason)
                | Decision.Allow when deferMutation -> TaskState.Approved
                | Decision.Allow -> TaskState.Pending

            let inlineTodo =
                if initial = TaskState.Pending && call.name = BuiltInTool.Todo then
                    Some(HostBuiltIns.todo call.arguments)
                else
                    None

            let inlineWait =
                match initial, tool, call.name with
                | TaskState.Pending, Some(_, Some adapter), _ ->
                    let wait = adapter.inlineWait call.arguments

                    if
                        wait < TimeSpan.Zero && wait <> Timeout.InfiniteTimeSpan
                        || wait.TotalMilliseconds > float (UInt32.MaxValue - 1u)
                    then
                        invalidOp "The tool returned an invalid inline wait."

                    if wait <> TimeSpan.Zero && Option.isNone finalBatchStart then
                        Timeout.InfiniteTimeSpan
                    else
                        wait
                | TaskState.Pending,
                  _,
                  (BuiltInTool.ToolSearch | BuiltInTool.GroupPost | BuiltInTool.GroupRead | BuiltInTool.AgentSpawn | BuiltInTool.AgentSend | BuiltInTool.AgentManage) ->
                    Timeout.InfiniteTimeSpan
                | _ -> TimeSpan.FromSeconds 10.

            let background = inlineWait = TimeSpan.Zero
            let adapter = tool |> Option.bind snd

            let admitted =
                runtime.Run(fun () ->
                    if not cancellation.IsCancellationRequested && isOpen current.id then
                        let record = store.CreateTask(current.id, call, initial, origin)
                        remember record.id

                        match initial with
                        | TaskState.Done outcome -> runtime.Update(HostState.recordToolOutcome current.id outcome)
                        | _ -> ()

                        let completed =
                            if initial = TaskState.Pending && inlineTodo.IsNone then
                                launch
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

            match admitted with
            | None -> return CallReply.Answered(TaskReply.Finished Outcome.Cancelled)
            | Some(record, _) when inlineTodo.IsSome -> return CallReply.Inline(record.id, inlineTodo.Value)
            | Some(record, completed) ->
                match initial with
                | TaskState.Done outcome ->
                    publish (Event.TaskChanged record)
                    return CallReply.Answered(TaskReply.Finished outcome)
                | TaskState.WaitingForPermission _ ->
                    publish (Event.PermissionRequested record)
                    return CallReply.Waiting(record, reviewedTarget, adapter)
                | TaskState.Approved
                | TaskState.WaitingForAnswer ->
                    publish (Event.TaskChanged record)
                    return CallReply.Waiting(record, reviewedTarget, adapter)
                | TaskState.Pending when background ->
                    return CallReply.Answered(TaskReply.Started(record.id, record.output))
                | _ ->
                    let remaining =
                        match finalBatchStart with
                        | Some start when adapter.IsSome && inlineWait <> Timeout.InfiniteTimeSpan ->
                            max TimeSpan.Zero (inlineWait - Stopwatch.GetElapsedTime start)
                        | _ -> inlineWait

                    let! answer =
                        HostTools.reply
                            (HostState.waitEnded >> runtime.Transition)
                            record
                            completed
                            remaining
                            cancellation

                    return CallReply.Answered answer
        }


    let appendReplies session replies (notice: string option) (requested: int ref) =
        let replies =
            replies
            |> List.map (fun (call, reply) ->
                match reply with
                | CallReply.Inline(id, _) ->
                    match store.Task id with
                    | Some { state = TaskState.Done outcome } -> call, CallReply.Answered(TaskReply.Finished outcome)
                    | _ -> call, reply
                | _ -> call, reply)

        let completed =
            replies
            |> List.choose (function
                | _, CallReply.Inline(id, outcome) -> Some(id, outcome)
                | _ -> None)

        let results =
            replies
            |> List.map (fun (call, reply) ->
                call,
                (match reply with
                 | CallReply.Answered answer -> answer
                 | CallReply.Inline(_, outcome) -> TaskReply.Finished outcome
                 | CallReply.Waiting _ -> invalidOp "A waiting call requires a suspended turn."))

        let requested = notice.IsNone && Volatile.Read(&requested.contents) <> 0

        let groupYield =
            match runtime.FindGroupTurn session with
            | true,
              ({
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
            runtime.SetGroupTurn
                session
                { active with
                    post = GroupTurnPost.Settled
                })

        for _, outcome in completed do
            runtime.Update(HostState.recordToolOutcome session outcome)

        let yielded =
            groupYield.IsSome
            || (requested
                && (results
                    |> List.forall (function
                        | _, TaskReply.Finished(Outcome.Returned _) -> true
                        | _ -> false)))

        messages, List.map fst completed, yielded

    let requestYield (requested: int ref) () =
        Interlocked.Exchange(&requested.contents, 1) |> ignore

    let attachTools adapters id (turn: AssistantTurn) (assistant: StoredMessage) (cancellation: CancellationToken) =
        let origin = assistant.message.id
        let indexed = List.indexed turn.calls
        let replies = Array.create indexed.Length None
        let admitted = Array.create indexed.Length None
        let mutable committed = false
        let yieldRequested = ref 0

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
                                    | Some(CallReply.Answered answer) -> answer
                                    | _ ->
                                        match admitted[index] |> Option.bind store.Task with
                                        | Some record when taskRunner.IsActive record.id ->
                                            match runtime.Transition(HostState.waitEnded record.id) with
                                            | Report.Inline outcome -> TaskReply.Finished outcome
                                            | _ -> TaskReply.Started(record.id, record.output)
                                        | Some({ state = TaskState.Done outcome } as record) ->
                                            runtime.Transition(HostState.waitEnded record.id) |> ignore
                                            TaskReply.Finished outcome
                                        | Some({ state = TaskState.Running } as record) ->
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
        let mutable admissionError: (int * exn) option = None

        let answer (stopAdmission: CancellationTokenSource) current finalBatchStart (index, (call: ToolCall, tool)) =
            task {
                try
                    if stopAdmission.IsCancellationRequested then
                        replies[index] <- Some(CallReply.Answered(TaskReply.Finished Outcome.Cancelled))
                    else
                        let ordered = HostTools.isOrderedMutation call.name

                        let! reply =
                            answerCall
                                adapters
                                current
                                origin
                                call
                                tool
                                finalBatchStart
                                (ordered && waitingMutation)
                                (fun id -> admitted[index] <- Some id)
                                (requestYield yieldRequested)
                                stopAdmission.Token

                        replies[index] <- Some reply

                        match reply with
                        | CallReply.Waiting _ when ordered -> waitingMutation <- true
                        | _ -> ()
                // boundary: Keep successful sibling replies when another tool fails admission.
                with failure ->
                    lock replies (fun () ->
                        if admissionError |> Option.forall (fun (first, _) -> index < first) then
                            admissionError <- Some(index, failure))

                    stopAdmission.Cancel()
            }

        task {
            use stopAdmission = CancellationTokenSource.CreateLinkedTokenSource cancellation

            try
                publish (Event.MessageAppended assistant)
                runtime.Update(HostState.resetStopBlocks id)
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
                        use remaining = (suffix |> Seq.filter isLeaf).GetEnumerator()

                        let take () =
                            lock remaining (fun () ->
                                if remaining.MoveNext() then
                                    Some remaining.Current
                                else
                                    None)

                        let drain (first: Task<unit>) =
                            task {
                                do! first
                                let mutable item = take ()

                                while item.IsSome do
                                    do! answer item.Value
                                    item <- take ()
                            }

                        do!
                            started
                            |> Seq.map (fun (leaf, first) ->
                                (if leaf && not suffix.IsEmpty then drain first else first) :> Task)
                            |> Task.WhenAll
                    else
                        for item in batch do
                            do! answer item

                    match admissionError with
                    | Some(_, error) -> Runtime.ExceptionServices.ExceptionDispatchInfo.Throw error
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
                                    indexed |> List.map (fun (index, call) -> call.id, Option.get replies[index])

                                if
                                    ordered
                                    |> List.exists (function
                                        | _, CallReply.Waiting _ -> true
                                        | _ -> false)
                                then
                                    runtime.SetSuspendedTurn
                                        id
                                        {
                                            replies = ordered
                                            yieldRequested = yieldRequested
                                            interrupted = false
                                            settled =
                                                TaskCompletionSource<unit>(
                                                    TaskCreationOptions.RunContinuationsAsynchronously
                                                )
                                        }

                                    committed <- true
                                    [], [], false
                                else
                                    let messages, completed, yielded = appendReplies id ordered None yieldRequested
                                    committed <- true

                                    messages, completed, yielded))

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
                runtime.Transition(fun state -> HostState.interrupt id state, ())
                return false
        }

    let resumeTurn (current: Session) =
        let ready, messages, completed =
            runtime.Run(fun () ->
                match runtime.FindSuspendedTurn current.id with
                | false, _ -> true, [], []
                | true, turn when turn.settled.Task.IsCompleted ->
                    // The worker could not persist its outcome. Startup recovery owns the unfinished rows.
                    runtime.RemoveSuspendedTurn current.id |> ignore
                    false, [], []
                | true, turn ->
                    let tasks =
                        turn.replies
                        |> List.choose (function
                            | _, CallReply.Waiting(record, target, adapter) ->
                                Some(store.Task record.id |> Option.get, target, adapter)
                            | _ -> None)

                    if
                        tasks
                        |> List.exists (fun (task, _, _) ->
                            taskRunner.IsActive task.id || runtime.HasPromptNotification task.id)
                    then
                        false, [], []
                    else
                        // An individually approved later mutation must wait for earlier mutations.
                        let firstMutation =
                            tasks
                            |> List.tryFind (fun (record, _, _) ->
                                HostTools.isOrderedMutation record.name
                                && (match record.state with
                                    | TaskState.Done _ -> false
                                    | _ -> true))
                            |> Option.map (fun (record, _, _) -> record.id)

                        match
                            tasks
                            |> List.tryFind (fun (task, _, _) ->
                                task.state = TaskState.Approved
                                && task.name <> BuiltInTool.Todo
                                && (not (HostTools.isOrderedMutation task.name) || firstMutation = Some task.id))
                        with
                        | Some(task, target, adapter) ->
                            launch
                                current
                                task
                                task.turn
                                TaskDelivery.Suspended
                                adapter
                                target
                                (requestYield turn.yieldRequested)
                            |> ignore

                            false, [], []
                        | None when tasks |> List.exists (fun (task, _, _) -> TaskState.isWaiting task.state) ->
                            false, [], []
                        | None ->
                            let outcomes =
                                tasks
                                |> List.map (fun (task, _, _) ->
                                    let reply =
                                        match task.state with
                                        | TaskState.Done outcome -> CallReply.Answered(TaskReply.Finished outcome)
                                        | TaskState.Approved when task.name = BuiltInTool.Todo ->
                                            let outcome =
                                                if turn.interrupted then
                                                    Outcome.Cancelled
                                                else
                                                    HostBuiltIns.todo task.arguments

                                            CallReply.Inline(task.id, outcome)
                                        | _ -> invalidOp "The suspended tool has no outcome."

                                    task.id, reply)
                                |> Map.ofList

                            let replies =
                                turn.replies
                                |> List.map (fun (id, reply) ->
                                    id,
                                    (match reply with
                                     | CallReply.Waiting(record, _, _) -> outcomes[record.id]
                                     | CallReply.Inline(id, _) when turn.interrupted ->
                                         CallReply.Inline(id, Outcome.Cancelled)
                                     | other -> other))

                            let notice = if turn.interrupted then Some "Interrupted." else None

                            let messages, completed, yielded =
                                try
                                    appendReplies current.id replies notice turn.yieldRequested
                                finally
                                    runtime.RemoveSuspendedTurn current.id |> ignore
                                    turn.settled.SetResult()

                            if turn.interrupted then
                                runtime.Update(HostState.interrupt current.id)

                            if
                                yielded
                                && not turn.interrupted
                                && store.HasQueued(current.id, requiringStep = true)
                            then
                                runtime.Transition(HostState.wake current.id) |> ignore

                            not turn.interrupted && not yielded, messages, completed)

        completed |> List.iter publishTask
        messages |> List.iter (Event.MessageAppended >> publish)
        ready, not messages.IsEmpty

    member _.AttachTools = attachTools
    member _.ResumeTurn = resumeTurn
