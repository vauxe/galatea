namespace Galatea.Agent

open System
open System.Collections.Generic
open System.IO
open System.Text.Json
open System.Threading
open System.Threading.Tasks

/// Stateless compute over a shared store. Scheduling facts live in one immutable `HostState` value updated by
/// pure transitions; the remaining fields are live resources (cancellation, completion signals, running work,
/// ownership locks). Every fact needed to continue a Session is in the store.
type Host(store: Store, config: HostConfig) =
    static let builtins =
        [ { name = "agent"
            description =
              "Start a child agent with its own context. It runs in the background; its final answer arrives as a notification."
            schema =
              """{"type":"object","properties":{"prompt":{"type":"string"},"tools":{"type":"array","items":{"type":"string"}}},"required":["prompt"]}""" }
          { name = "agent_send"
            description = "Send a follow-up message to a child agent Session."
            schema =
              """{"type":"object","properties":{"session":{"type":"string"},"message":{"type":"string"}},"required":["session","message"]}""" }
          { name = "task_stop"
            description = "Stop a background task."
            schema = """{"type":"object","properties":{"task":{"type":"string"}},"required":["task"]}""" }
          { name = "ask_user"
            description =
              "Ask the user a question when a decision belongs to them. Returns at once; the answer arrives as a task notification. Offer up to 6 short options (60 characters each) when they help; the user can always answer in their own words."
            schema =
              """{"type":"object","properties":{"question":{"type":"string"},"options":{"type":"array","items":{"type":"string"}}},"required":["question"]}""" } ]

    let gate = obj ()
    let mutable state = HostState.empty

    let mutable stepsIdle =
        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

    let shutdown = new CancellationTokenSource()
    let slots = new SemaphoreSlim(config.maxTasks)
    let owned = Dictionary<SessionId, Ownership>()
    let stepTokens = Dictionary<SessionId, CancellationTokenSource>()
    let taskTokens = Dictionary<TaskId, CancellationTokenSource>()
    let childWaiters = Dictionary<SessionId, TaskCompletionSource<Outcome>>()
    let work = HashSet<Task>()
    let outputGate = obj ()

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

    let now () = config.clock ()
    let publish event = config.publish event

    let adapters =
        config.tools
        |> List.map (fun adapter -> adapter.spec.name, adapter)
        |> Map.ofList

    let classifier = config.classifier |> Option.map AutoClassifier.bounded

    let scope (session: Session) : Scope =
        { directory = session.settings.directory
          sessionDirectory = store.SessionDirectory session.id
          home = config.home }

    let track (running: Task) =
        lock gate (fun () -> work.Add running |> ignore)

        running.ContinueWith(
            (fun (_: Task) -> lock gate (fun () -> work.Remove running |> ignore)),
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

    let ownsRoot (current: Session) =
        lock gate (fun () -> owned.ContainsKey current.root)

    let isOpen id =
        store.Session id
        |> Option.exists (fun current -> not current.closed && ownsRoot current)

    let append id body =
        lock gate (fun () ->
            if isOpen id then
                Some(store.Append(id, body, now ()))
            else
                None)
        |> Option.map (fun message ->
            publish (Event.MessageAppended message)
            message)

    let rec belongsTo id (current: Session) =
        current.id = id
        || (current.parent |> Option.bind store.Session |> Option.exists (belongsTo id))

    let children () =
        let byParent = store.Sessions() |> List.groupBy _.parent |> Map.ofList
        fun id -> byParent |> Map.tryFind (Some id) |> Option.defaultValue []

    let rec descendants direct id =
        [ for child: Session in direct id do
              yield child
              yield! descendants direct child.id ]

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

    let offeredTools (current: Session) =
        Loop.offered config.maxDepth (depth current) builtins (config.tools |> List.map _.spec) current.settings

    let requestBuilder (current: Session) =
        Context.build current.settings (config.instructions current) (offeredTools current)

    let isStepping id =
        lock gate (fun () -> state.stepping.Contains id)

    let ancestors (messages: Map<MessageId, Message>) head =
        head
        |> Seq.unfold (fun next ->
            next
            |> Option.bind messages.TryFind
            |> Option.map (fun message -> message, message.parent))

    let publishTask id =
        store.Task id |> Option.iter (Event.TaskChanged >> publish)

    let writeSaved (current: Session) files =
        for relative: string, text: string in files do
            let path = Path.Combine(store.SessionDirectory current.id, relative)
            Directory.CreateDirectory(Path.GetDirectoryName path |> nonNull) |> ignore
            File.WriteAllText(path, text)

    let agentArguments arguments =
        let parse (root: JsonElement) =
            ToolArguments.requiredText "agent" root "prompt"
            |> Result.bind (fun prompt ->
                let error = Error "agent 'tools' must be an array of strings."

                match root.TryGetProperty "tools" with
                | false, _ -> Ok(prompt, None)
                | true, value when value.ValueKind = JsonValueKind.Array ->
                    let mutable items = value.EnumerateArray()
                    let mutable tools = Ok Set.empty

                    while Result.isOk tools && items.MoveNext() do
                        match ToolArguments.tryText items.Current with
                        | Some name -> tools <- Result.map (Set.add name) tools
                        | None -> tools <- error

                    tools |> Result.map (fun selected -> prompt, Some selected)
                | _ -> error)

        ToolArguments.parse "agent" parse arguments

    let finishStep id (token: CancellationTokenSource) =
        let again =
            lock gate (fun () ->
                stepTokens.Remove id |> ignore

                transition (fun current ->
                    let next, again = HostState.loopEnded id current

                    if again && not shutdown.IsCancellationRequested && isOpen id then
                        HostState.wake id next
                    else
                        next, false))

        token.Dispose()
        again

    let rec wake (id: SessionId) =
        lock gate (fun () ->
            if
                not shutdown.IsCancellationRequested
                && isOpen id
                && transition (HostState.wake id)
            then
                scheduleLoop id)

    and scheduleLoop id =
        track (Task.Run(fun () -> runLoop id :> Task))

    and publishStepEnded id again =
        try
            publish (Event.SessionChanged id)
        finally
            if again then
                scheduleLoop id

    /// Queues input and wakes the Session. Input waits for a boundary, so call pairing stays intact.
    and deliver id body =
        lock gate (fun () ->
            if isOpen id then
                store.Queue(id, body, now ()) |> Result.defaultWith invalidOp |> ignore
                wake id)

    and report (task: TaskRecord) outcome =
        lock gate (fun () ->
            if task.turn |> Option.exists (onBranch task.session) then
                deliver task.session (MessageBody.Input(Source.Task task.id, Loop.describeOutcome task outcome)))

    /// Runs a task in the background. Its single report follows `HostState.taskFinished`.
    and launch (current: Session) (record: TaskRecord) origin background =
        let cancellation = CancellationTokenSource.CreateLinkedTokenSource shutdown.Token

        let completion =
            TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

        lock gate (fun () ->
            taskTokens[record.id] <- cancellation
            state <- HostState.taskStarted record.id background state)

        let execute () =
            task {
                let started = ref false

                let! outcome =
                    task {
                        try
                            do! slots.WaitAsync cancellation.Token

                            try
                                lock gate (fun () ->
                                    if not cancellation.IsCancellationRequested && onBranch current.id origin then
                                        store.SetTaskState(record.id, TaskState.Running, now ()) |> ignore
                                        started.Value <- true)

                                if started.Value then
                                    publishTask record.id
                                    let! result = runTool current origin record cancellation.Token
                                    let outcome, files = Loop.saveLarge config.inlineChars record.id result
                                    writeSaved current files
                                    return outcome
                                else
                                    return Outcome.Cancelled
                            finally
                                slots.Release() |> ignore
                        with
                        | :? OperationCanceledException when not started.Value -> return Outcome.Cancelled
                        | :? OperationCanceledException when shutdown.IsCancellationRequested ->
                            return Outcome.Unknown Recovery.interrupted
                        | :? OperationCanceledException -> return Outcome.Unknown "Stopped before it finished."
                        // boundary: A tool fault becomes that task's failure; the host keeps serving other work.
                        | failure -> return Outcome.Failed failure.Message
                    }

                store.SetTaskState(record.id, TaskState.Done outcome, now ()) |> ignore
                publishTask record.id

                let decision =
                    lock gate (fun () ->
                        taskTokens.Remove record.id |> ignore
                        let next, decision = HostState.taskFinished record.id outcome state
                        state <- next
                        decision)

                cancellation.Dispose()
                completion.TrySetResult() |> ignore

                match decision with
                | Report.Notify outcome -> report record outcome
                | Report.Inline _
                | Report.Background
                | Report.None -> ()
            }

        track (Task.Run(fun () -> execute () :> Task))
        completion.Task

    /// Waits up to the inline window, or until an interrupt, then answers the call exactly once.
    and reply (record: TaskRecord) (completed: Task) (inlineWait: TimeSpan) (cancellation: CancellationToken) =
        task {
            if inlineWait > TimeSpan.Zero then
                let! _ = Task.WhenAny(completed, Task.Delay(inlineWait, cancellation))
                ()

            return
                match transition (HostState.waitEnded record.id) with
                | Report.Inline outcome -> TaskReply.Finished outcome
                | Report.Background
                | Report.Notify _
                | Report.None -> TaskReply.Started(record.id, record.output)
        }

    and toolContext (current: Session) (task: TaskRecord) =
        let sessionDirectory = store.SessionDirectory current.id
        let (FileRef output) = task.output
        let outputPath = Path.Combine(sessionDirectory, output)
        let (TaskId taskId) = task.id

        { session = current.id
          directory = current.settings.directory
          sessionDirectory = sessionDirectory
          write =
            fun text ->
                lock outputGate (fun () ->
                    Directory.CreateDirectory(Path.GetDirectoryName outputPath |> nonNull) |> ignore
                    File.AppendAllText(outputPath, text))
          save =
            fun name bytes ->
                let relative = Path.Combine("files", taskId + "-" + Path.GetFileName name)
                let path = Path.Combine(sessionDirectory, relative)
                Directory.CreateDirectory(Path.GetDirectoryName path |> nonNull) |> ignore
                File.WriteAllBytes(path, bytes)
                FileRef relative }

    and runTool (current: Session) origin (task: TaskRecord) : CancellationToken -> Task<Outcome> =
        match task.name with
        | "agent" -> runAgent current origin task.arguments
        | "agent_send" -> sendToAgent current origin task.arguments
        | "task_stop" -> stopFromTool current task.arguments
        | name ->
            match Map.tryFind name adapters with
            | None -> fun _ -> Task.FromResult(Outcome.Failed "This tool is no longer available.")
            | Some adapter -> fun cancellation -> adapter.run (toolContext current task) task.arguments cancellation

    and onBranch id origin =
        isOpen id && store.IsOnBranch(id, origin)

    and runAgent (current: Session) origin arguments =
        fun cancellation ->
            task {
                match agentArguments arguments with
                | Error reason -> return Outcome.Failed reason
                | Ok(prompt, selected) ->
                    let tools =
                        match selected with
                        | Some selected -> Set.intersect selected current.settings.tools
                        | None -> current.settings.tools

                    let started =
                        lock gate (fun () ->
                            cancellation.ThrowIfCancellationRequested()

                            if not (onBranch current.id origin) then
                                Error "The calling turn is no longer active."
                            else
                                store.CreateAgentSession(
                                    { current.settings with tools = tools },
                                    current.id,
                                    origin,
                                    prompt,
                                    now ()
                                )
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

    and sendToAgent (current: Session) origin arguments =
        fun cancellation ->
            let parse root =
                ToolArguments.requiredText "agent_send" root "session"
                |> Result.bind (fun target ->
                    ToolArguments.requiredText "agent_send" root "message"
                    |> Result.map (fun message -> SessionId target, message))

            match ToolArguments.parse "agent_send" parse arguments with
            | Error reason -> Task.FromResult(Outcome.Failed reason)
            | Ok(target, message) ->
                lock gate (fun () ->
                    cancellation.ThrowIfCancellationRequested()

                    match store.Session target with
                    | Some child when child.parent = Some current.id && not child.closed && onBranch current.id origin ->
                        store.QueueFromAgent(child.id, origin, current.id, message, now ()) |> ignore
                        wake child.id
                        Outcome.Returned [ Part.Text "Sent." ]
                    | _ -> Outcome.Failed "No open child Session has that ID.")
                |> Task.FromResult

    and stopFromTool (current: Session) arguments =
        fun _ ->
            match
                ToolArguments.parse
                    "task_stop"
                    (fun root -> ToolArguments.requiredText "task_stop" root "task")
                    arguments
            with
            | Error reason -> Task.FromResult(Outcome.Failed reason)
            | Ok target ->
                let stop =
                    lock gate (fun () ->
                        store.Task(TaskId target)
                        |> Option.filter (fun task ->
                            store.Session task.session
                            |> Option.exists (fun owner -> ownsRoot owner && belongsTo current.id owner))
                        |> Option.map (fun task -> prepareStopTask task true))

                match stop with
                | Some stop ->
                    stop ()
                    Task.FromResult(Outcome.Returned [ Part.Text "Stop requested." ])
                | None ->
                    Task.FromResult(Outcome.Failed "No task with that ID belongs to this Session or its descendants.")

    and prepareStopTask (task: TaskRecord) notify =
        match task.state, taskTokens.TryGetValue task.id with
        | TaskState.Done _, _ -> ignore
        | _, (true, token) -> fun () -> cancel token
        | (TaskState.Pending | TaskState.WaitingForPermission _ | TaskState.WaitingForAnswer), _ ->
            store.SetTaskState(task.id, TaskState.Done Outcome.Cancelled, now ()) |> ignore

            fun () ->
                publishTask task.id

                if notify then
                    report task Outcome.Cancelled
        | TaskState.Running, _ -> ignore

    and stopTask (id: TaskId) =
        let finish =
            lock gate (fun () -> store.Task id |> Option.map (fun task -> prepareStopTask task true))

        finish |> Option.iter (fun stop -> stop ())

    and stopSession (id: SessionId) =
        let token, tasks =
            lock gate (fun () ->
                state <- HostState.interrupt id state

                let token =
                    match stepTokens.TryGetValue id with
                    | true, token -> Some token
                    | _ -> None

                token, store.Tasks id |> List.map (fun task -> prepareStopTask task true))

        token |> Option.iter cancel

        for stop in tasks do
            stop ()

    and subject (current: Session) (call: ToolCall) =
        match call.name, Map.tryFind call.name adapters with
        | ("agent" | "agent_send"), _ ->
            Ok
                { tool = call.name
                  kind = ToolKind.Agent
                  target = Target.Nothing }
        | ("task_stop" | "ask_user"), _ ->
            Ok
                { tool = call.name
                  kind = ToolKind.Harness
                  target = Target.Nothing }
        | _, Some adapter ->
            adapter.target
                { directory = current.settings.directory
                  sessionDirectory = store.SessionDirectory current.id }
                call.arguments
            |> Result.map (fun target ->
                { tool = call.name
                  kind = adapter.kind
                  target = target })
        | _, None -> Error "This tool is not available."

    and decide (current: Session) (call: ToolCall) (cancellation: CancellationToken) =
        task {
            match subject current call with
            | Error message -> return Decision.Deny message, None
            | Ok _ when not (current.settings.tools.Contains call.name) ->
                return Decision.Deny "This tool is not selected for the Session.", None
            | Ok subject ->
                match
                    Permissions.decide current.settings.mode (config.rules ()) (scope current) subject, classifier
                with
                | Decision.Classify, None -> return Decision.Ask, None
                | Decision.Classify, Some classify ->
                    use timeout = CancellationTokenSource.CreateLinkedTokenSource cancellation
                    timeout.CancelAfter config.classifierTimeout

                    let request =
                        { settings = current.settings
                          userMessages = Loop.userRequests 5 (store.Path current.id)
                          call = call
                          subject = subject }

                    let! verdict =
                        task {
                            try
                                return! classify request timeout.Token
                            // An interrupt or timeout leaves the decision to the user.
                            with :? OperationCanceledException ->
                                return Error "The classifier did not answer."
                        }

                    return Loop.classified verdict
                | decision, _ -> return decision, None
        }

    /// Charges a Session and, for a child, its root, so the root's spend covers the whole tree.
    and addSpend id usage =
        let charge target =
            store.UpdateSession(
                target,
                fun s ->
                    { s with
                        spent = Usage.add s.spent usage }
            )
            |> ignore

        charge id

        match store.Session id with
        | Some current when current.root <> id -> charge current.root
        | _ -> ()

    and stream (current: Session) request (cancellation: CancellationToken) =
        let model = config.model current.settings

        let rec attempt number (delays: TimeSpan list) =
            task {
                let! result =
                    model.stream
                        request
                        (fun reasoning text -> publish (Event.Delta(current.id, reasoning, text)))
                        cancellation

                match result, delays with
                | Error error, delay :: rest ->
                    match Loop.retryWait error delay with
                    | Some wait ->
                        publish (Event.Retry(current.id, number, wait, error.message))
                        do! Task.Delay(wait, cancellation)
                        return! attempt (number + 1) rest
                    | None -> return result
                | _ -> return result
            }

        attempt 1 config.retryDelays

    and compact (current: Session) (path: Message list) cancellation =
        task {
            let request =
                { settings = current.settings
                  instructions = Loop.compactionInstructions
                  tools = []
                  messages =
                    path
                    @ [ { id = MessageId "compact"
                          session = current.id
                          parent = None
                          at = now ()
                          body = MessageBody.Input(Source.Harness "compaction", [ Part.Text "Write the summary now." ]) } ] }

            match! stream current request cancellation with
            | Ok turn ->
                addSpend current.id turn.usage
                let trailing = Loop.trailingInputs path

                let parent =
                    match trailing with
                    | first :: _ -> first.parent
                    | [] -> (List.last path).id |> Some

                let appended =
                    lock gate (fun () ->
                        if isOpen current.id then
                            store.AppendSummary(current.id, parent, Loop.textOf turn.parts, trailing, now ())
                        else
                            [])

                for message in appended do
                    publish (Event.MessageAppended message)

                return not appended.IsEmpty
            | Error error ->
                append current.id (MessageBody.Notice("Compaction failed: " + error.message))
                |> ignore

                return false
        }

    and answerCall (current: Session) origin (call: ToolCall) cancellation =
        task {
            let! decision, usage = decide current call cancellation
            usage |> Option.iter (addSpend current.id)

            let initial =
                match decision with
                | Decision.Deny reason -> TaskState.Done(Outcome.Denied reason)
                | Decision.Ask
                | Decision.Classify -> TaskState.WaitingForPermission current.settings.directory
                | Decision.Allow when call.name = "ask_user" ->
                    match Loop.askUser call.arguments with
                    | Ok _ -> TaskState.WaitingForAnswer
                    | Error reason -> TaskState.Done(Outcome.Failed reason)
                | Decision.Allow -> TaskState.Pending

            let admitted =
                lock gate (fun () ->
                    if isOpen current.id then
                        let record = store.CreateTask(current.id, call, initial, origin)

                        let completed =
                            if initial = TaskState.Pending then
                                launch current record origin false :> Task
                            else
                                Task.CompletedTask

                        Some(record, completed)
                    else
                        None)

            match admitted with
            | None -> return call.id, TaskReply.Finished Outcome.Cancelled
            | Some(record, completed) ->
                match initial with
                | TaskState.Done outcome ->
                    publish (Event.TaskChanged record)
                    return call.id, TaskReply.Finished outcome
                | TaskState.WaitingForPermission _ ->
                    publish (Event.PermissionRequested record)
                    return call.id, TaskReply.Started(record.id, record.output)
                | TaskState.WaitingForAnswer ->
                    publish (Event.TaskChanged record)
                    return call.id, TaskReply.Started(record.id, record.output)
                | _ ->
                    let inlineWait =
                        match Map.tryFind call.name adapters, call.name with
                        | Some adapter, _ -> adapter.inlineWait
                        | None, "agent" -> TimeSpan.Zero
                        | None, _ -> TimeSpan.FromSeconds 10.

                    let! answer = reply record completed inlineWait cancellation
                    return call.id, answer
        }

    /// One model step and its tool calls. Returns whether the loop should continue.
    and step (current: Session) (cancellation: CancellationToken) =
        task {
            cancellation.ThrowIfCancellationRequested()
            let buildRequest = requestBuilder current
            let build () = buildRequest (store.Path current.id)

            let request = build ()

            let tooLarge =
                Context.needsCompaction
                    (config.contextWindow current.settings)
                    config.reservedOutput
                    (Context.estimate request)

            let! proceed =
                if tooLarge then
                    compact current request.messages cancellation
                else
                    Task.FromResult true

            if not proceed then
                return false
            else
                let! result =
                    task {
                        match! stream current (build ()) cancellation with
                        | Error error when error.kind = ProviderErrorKind.ContextLimit && not error.started ->
                            let! compacted = compact current (store.Path current.id) cancellation

                            if compacted then
                                return! stream current (build ()) cancellation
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

                    match append current.id (MessageBody.Assistant turn) with
                    | None -> return false
                    | Some assistant ->
                        let latest = session current.id

                        let! replies =
                            turn.calls
                            |> List.map (fun call -> answerCall latest assistant.message.id call cancellation)
                            |> Task.WhenAll

                        for callId, answer in replies do
                            append current.id (MessageBody.Result(callId, answer)) |> ignore

                        return not turn.calls.IsEmpty
        }

    and childFinished id =
        lock gate (fun () ->
            if isOpen id && not (isStepping id) && not (Loop.unfinished (store.Tasks id)) then
                let outcome = Loop.childOutcome (store.Path id |> List.tryLast |> Option.map _.body)

                match childWaiters.TryGetValue id, (session id).parent, outcome with
                | (true, waiter), _, _ ->
                    childWaiters.Remove id |> ignore
                    waiter.TrySetResult outcome |> ignore
                // A follow-up finished after the spawning task: report to the parent directly.
                | _, Some parent, Outcome.Returned parts -> deliver parent (MessageBody.Input(Source.Agent id, parts))
                | _, Some parent, Outcome.Failed text ->
                    deliver parent (MessageBody.Input(Source.Agent id, [ Part.Text text ]))
                | _ -> ())

    and runLoop (id: SessionId) =
        task {
            let token = CancellationTokenSource.CreateLinkedTokenSource shutdown.Token
            lock gate (fun () -> stepTokens[id] <- token)

            try
                try
                    let mutable continuing = true

                    while continuing do
                        let current = session id

                        if current.closed || not (ownsRoot current) then
                            continuing <- false
                        else
                            let attached = lock gate (fun () -> if isOpen id then store.AttachQueued id else [])

                            for message in attached do
                                publish (Event.MessageAppended message)

                            if not (Loop.needsStep (store.Path id)) then
                                continuing <- false
                            elif
                                Loop.budgetSpent current
                                || (current.root <> current.id
                                    && store.Session current.root |> Option.exists Loop.budgetSpent)
                            then
                                append id (MessageBody.Notice "The Session budget is spent.") |> ignore
                                continuing <- false
                            else
                                let! more = step current token.Token
                                continuing <- more
                with
                | :? OperationCanceledException when token.IsCancellationRequested ->
                    if not shutdown.IsCancellationRequested then
                        append id (MessageBody.Notice "Interrupted.") |> ignore
                        transition (fun s -> HostState.interrupt id s, ())
                // boundary: A failed step stops this Session's loop with a visible notice; other Sessions continue.
                | failure ->
                    append id (MessageBody.Notice("The Session stopped after an internal error: " + failure.Message))
                    |> ignore

                    transition (fun s -> HostState.interrupt id s, ())
            finally
                let again = finishStep id token
                publishStepEnded id again

                if not again && not shutdown.IsCancellationRequested then
                    match store.Session id with
                    | Some current when current.parent.IsSome -> childFinished current.id
                    | _ -> ()
        }

    let stopClosed id =
        stopSession id

        lock gate (fun () ->
            match childWaiters.TryGetValue id with
            | true, waiter ->
                childWaiters.Remove id |> ignore
                waiter.TrySetResult(Outcome.Unknown "The child Session was closed.") |> ignore
            | _ -> ())

        publish (Event.SessionChanged id)

    let requireOwned id =
        match store.Session id with
        | None -> Error "The Session does not exist."
        | Some current when not (ownsRoot current) -> Error "Another host owns this Session."
        | Some current when current.closed -> Error "The Session is closed."
        | Some current -> Ok current

    static member BuiltInTools = builtins

    member _.Store = store

    member _.EstimateContext(current: Session, path: Message list, instructionLength: int) =
        Context.estimateInput instructionLength (offeredTools current) path

    /// Claims a root Session for this host and recovers its interrupted work.
    member _.Claim(root: SessionId) =
        match Ownership.TryClaim(store, root, ?holder = config.holder) with
        | None -> Error "Another host owns this Session."
        | Some ownership ->
            try
                Recovery.recover store (store.Sessions() |> List.filter (fun s -> s.root = root)) (now ())
                lock gate (fun () -> owned[root] <- ownership)
                Ok()
            // boundary: Recovery must release a failed claim before another host can retry it.
            with _ ->
                (ownership :> IDisposable).Dispose()
                reraise ()

    /// Whether this host owns a root Session.
    member _.Owns(root: SessionId) =
        lock gate (fun () -> owned.ContainsKey root)

    member _.IsStepping(id: SessionId) : bool = isStepping id

    /// The derived display state of a Session, or None when it does not exist.
    member _.State(id: SessionId) =
        store.Session id
        |> Option.map (fun current -> Loop.sessionState current (store.Tasks id) (isStepping id))

    /// Whether a Session this host owns is running or waiting for the user. A supervisor stays alive while true.
    member this.Busy() =
        let roots = lock gate (fun () -> Set.ofSeq owned.Keys)

        store.Sessions()
        |> List.exists (fun session ->
            roots.Contains session.root
            && match this.State session.id with
               | Some(SessionState.Running | SessionState.WaitingForUser _) -> true
               | _ -> false)

    member this.CreateSession(settings: Settings, ?title: string, ?id: SessionId) =
        store.CreateSession(settings, None, title, now (), ?id = id)
        |> Result.bind (fun created -> this.Claim created.id |> Result.map (fun () -> created))

    member _.Send(id, parts: Part list, ?client: ClientRequest) =
        lock gate (fun () ->
            requireOwned id
            |> Result.bind (fun _ -> store.Queue(id, MessageBody.Input(Source.User, parts), now (), ?client = client))
            |> Result.map (fun stored ->
                wake id
                stored))

    member _.Interrupt(id: SessionId) =
        let token =
            lock gate (fun () ->
                state <- HostState.interrupt id state

                match stepTokens.TryGetValue id with
                | true, token -> Some token
                | _ -> None)

        token |> Option.iter cancel

    member _.Bind(id: SessionId, change: Settings -> Settings) =
        lock gate (fun () -> requireOwned id |> Result.bind (fun _ -> store.Bind(id, change)))

    member _.Answer(id: TaskId, allow: bool, ?beforeApprove: unit -> Result<unit, string>) =
        let outcome = Outcome.Denied "The user denied this call."

        lock gate (fun () ->
            match store.Task id with
            | Some({ state = TaskState.WaitingForPermission directory } as task) ->
                requireOwned task.session
                |> Result.bind (fun current ->
                    if allow && current.settings.directory <> directory then
                        Error "The working directory changed after this permission prompt opened."
                    elif allow then
                        match task.turn with
                        | Some origin when onBranch task.session origin ->
                            (match beforeApprove with
                             | Some persist -> persist ()
                             | None -> Ok())
                            |> Result.map (fun () ->
                                store.SetTaskState(id, TaskState.Pending, now ()) |> ignore
                                launch current task origin true |> ignore
                                task)
                        | _ -> Error "The calling turn is no longer active."
                    else
                        store.SetTaskState(id, TaskState.Done outcome, now ()) |> ignore
                        Ok task)
            | _ -> Error "No permission prompt is open for that task.")
        |> Result.map (fun task ->
            if not allow then
                publishTask id
                report task outcome)

    /// Answers an open `ask_user` question; the answer reaches the model as the task's notification.
    member _.Respond(id: TaskId, text: string) =
        let outcome = Outcome.Returned [ Part.Text("The user answered: " + text) ]

        lock gate (fun () ->
            match store.Task id with
            | Some({ state = TaskState.WaitingForAnswer } as task) ->
                requireOwned task.session
                |> Result.map (fun _ ->
                    store.SetTaskState(id, TaskState.Done outcome, now ()) |> ignore
                    task)
            | _ -> Error "No question is open for that task.")
        |> Result.map (fun task ->
            publishTask id
            report task outcome)

    member _.StopTask(id: TaskId) = stopTask id

    member _.StopAll(id: SessionId) = stopSession id

    member _.Close(id: SessionId) =
        let closed =
            lock gate (fun () ->
                match store.Session id with
                | Some current when ownsRoot current ->
                    let ids =
                        current :: descendants (children ()) id
                        |> List.filter (fun child -> not child.closed)
                        |> List.map _.id

                    store.CloseSessions ids
                    ids
                | _ -> [])

        closed |> List.iter stopClosed

    /// Summarizes the active path now, as the loop does near the context limit. It occupies the Session
    /// like a step, so Interrupt stops it and input waits for it; a busy Session is refused.
    member _.Compact(id: SessionId) =
        lock gate (fun () ->
            match requireOwned id with
            | Error message -> Error message
            | Ok _ when not (transition (HostState.tryBegin id)) ->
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
                                    let! _ = compact current path token.Token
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
                            let again = finishStep id token
                            publishStepEnded id again
                    }

                track (Task.Run(fun () -> run () :> Task))
                Ok())

    member _.Rewind(id: SessionId, head: MessageId option) =
        lock gate (fun () ->
            requireOwned id
            |> Result.bind (fun _ ->
                if isStepping id then
                    Error "Stop the Session before rewinding it."
                else
                    let log = store.Log id

                    let messages =
                        log
                        |> List.filter (fun stored -> not stored.queued)
                        |> List.map (fun stored -> stored.message.id, stored.message)
                        |> Map.ofList

                    let kept = ancestors messages head |> Seq.map _.id |> Set.ofSeq

                    let cutoff =
                        log
                        |> List.tryFindBack (fun stored -> kept.Contains stored.message.id)
                        |> Option.map _.sequence
                        |> Option.defaultValue 0L

                    let direct = children ()

                    let abandonedChildren =
                        direct id
                        |> List.filter (fun child ->
                            store.AgentInputs child.id
                            |> List.exists (fun (stored, origin) ->
                                match stored.message.body with
                                | MessageBody.Input(Source.Agent parent, _) when parent = id ->
                                    match origin with
                                    | Some turn -> not (kept.Contains turn)
                                    | None -> stored.sequence > cutoff
                                | _ -> false))

                    let closed =
                        abandonedChildren
                        |> List.collect (fun child -> child :: descendants direct child.id)
                        |> List.filter (fun child -> not child.closed)
                        |> List.map _.id

                    let detached =
                        log
                        |> List.choose (fun stored -> if stored.queued then Some stored.message.id else None)

                    store.CloseSessions(closed, rewind = (id, head, detached))

                    let stops =
                        store.Tasks id
                        |> List.filter (fun task -> not (task.turn |> Option.exists kept.Contains))
                        |> List.map (fun task -> prepareStopTask task false)

                    Ok(closed, stops)))
        |> Result.map (fun (closed, stops) ->
            for stop in stops do
                stop ()

            closed |> List.iter stopClosed
            publish (Event.SessionChanged id))

    /// Waits until no model step runs, ignoring background tasks. Headless callers use this to decide
    /// that accepted work is done; background tasks end with the host, as in a non-interactive run.
    member _.WhenStepsIdle(timeout: TimeSpan) =
        waitForIdle timeout (fun () ->
            lock gate (fun () ->
                if state.stepping.IsEmpty then
                    [||]
                else
                    [| stepsIdle.Task :> Task |]))

    /// Waits until no Session loop or task of this host is running.
    member _.WhenIdle(timeout: TimeSpan) =
        waitForIdle timeout (fun () ->
            lock gate (fun () -> work |> Seq.filter (fun task -> not task.IsCompleted) |> Seq.toArray))

    interface IDisposable with
        member this.Dispose() =
            try
                try
                    shutdown.Cancel()
                finally
                    this.WhenIdle(TimeSpan.FromSeconds 5.).Wait()
            finally
                try
                    lock gate (fun () ->
                        for ownership in owned.Values do
                            (ownership :> IDisposable).Dispose()

                        owned.Clear())
                finally
                    shutdown.Dispose()
                    slots.Dispose()
