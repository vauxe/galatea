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
    let gate = obj ()
    let mutable state = HostState.empty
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
            state <- next
            result)

    let now () = config.clock ()
    let publish event = config.publish event

    let builtins =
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

    let adapters =
        config.tools
        |> List.map (fun adapter -> adapter.spec.name, adapter)
        |> Map.ofList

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

    let append session body =
        let message = store.Append(session, body, now ())
        publish (Event.MessageAppended message)
        message

    let session id =
        store.Session id
        |> Option.defaultWith (fun () -> invalidArg (nameof id) "The Session does not exist.")

    let ownsRoot (current: Session) =
        lock gate (fun () -> owned.ContainsKey current.root)

    let depth (current: Session) =
        let rec go (s: Session) count =
            match s.parent |> Option.bind store.Session with
            | Some parent -> go parent (count + 1)
            | None -> count

        go current 0

    let publishTask id =
        store.Task id |> Option.iter (Event.TaskChanged >> publish)

    let writeSaved (current: Session) files =
        for relative: string, text: string in files do
            let path = Path.Combine(store.SessionDirectory current.id, relative)
            Directory.CreateDirectory(Path.GetDirectoryName path |> nonNull) |> ignore
            File.WriteAllText(path, text)

    let parseArguments (arguments: string) =
        use document = JsonDocument.Parse arguments
        document.RootElement.Clone()

    let requiredText (element: JsonElement) (name: string) =
        element.GetProperty(name).GetString() |> nonNull

    let rec wake (id: SessionId) =
        if transition (HostState.wake id) then
            track (Task.Run(fun () -> runLoop id :> Task))

    /// Queues input and wakes the Session. Input waits for a boundary, so call pairing stays intact.
    and deliver id body =
        store.Queue(id, body, now ()) |> ignore
        wake id

    and report (current: Session) (task: TaskRecord) outcome =
        deliver current.id (MessageBody.Input(Source.Task task.id, Loop.describeOutcome task outcome))

    /// Runs a task in the background. Its single report follows `HostState.taskFinished`.
    and launch (current: Session) (record: TaskRecord) background (run: CancellationToken -> Task<Outcome>) =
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
                                started.Value <- true
                                store.SetTaskState(record.id, TaskState.Running, now ()) |> ignore
                                publishTask record.id
                                let! result = run cancellation.Token
                                let outcome, files = Loop.saveLarge config.inlineChars record.id result
                                writeSaved current files
                                return outcome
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
                | Report.Notify outcome -> report current record outcome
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

    and runTool (current: Session) (task: TaskRecord) : CancellationToken -> Task<Outcome> =
        match task.name with
        | "agent" -> runAgent current task.arguments
        | "agent_send" -> sendToAgent current task.arguments
        | "task_stop" -> stopFromTool task.arguments
        | name ->
            match Map.tryFind name adapters with
            | None -> fun _ -> Task.FromResult(Outcome.Failed "This tool is no longer available.")
            | Some adapter -> fun cancellation -> adapter.run (toolContext current task) task.arguments cancellation

    and runAgent (current: Session) arguments =
        fun cancellation ->
            task {
                let root = parseArguments arguments
                let prompt = requiredText root "prompt"

                let tools =
                    match root.TryGetProperty "tools" with
                    | true, value ->
                        value.EnumerateArray()
                        |> Seq.choose (fun item -> item.GetString() |> Option.ofObj)
                        |> Set.ofSeq
                        |> Set.intersect current.settings.tools
                    | _ -> current.settings.tools

                match store.CreateSession({ current.settings with tools = tools }, Some current.id, None, now ()) with
                | Error message -> return Outcome.Failed message
                | Ok child ->
                    let waiter =
                        TaskCompletionSource<Outcome>(TaskCreationOptions.RunContinuationsAsynchronously)

                    lock gate (fun () -> childWaiters[child.id] <- waiter)
                    use _ = cancellation.Register(fun () -> stopSession child.id)
                    deliver child.id (MessageBody.Input(Source.Agent current.id, [ Part.Text prompt ]))
                    let! outcome = waiter.Task.WaitAsync cancellation
                    let (SessionId childId) = child.id

                    return
                        match outcome with
                        | Outcome.Returned parts -> Outcome.Returned(Part.Text $"Child Session %s{childId}:\n" :: parts)
                        | other -> other
            }

    and sendToAgent (current: Session) arguments =
        fun _ ->
            let root = parseArguments arguments
            let target = SessionId(requiredText root "session")

            match store.Session target with
            | Some child when child.parent = Some current.id && not child.closed ->
                deliver
                    child.id
                    (MessageBody.Input(Source.Agent current.id, [ Part.Text(requiredText root "message") ]))

                Task.FromResult(Outcome.Returned [ Part.Text "Sent." ])
            | _ -> Task.FromResult(Outcome.Failed "No open child Session has that ID.")

    and stopFromTool arguments =
        fun _ ->
            stopTask (TaskId(requiredText (parseArguments arguments) "task"))
            Task.FromResult(Outcome.Returned [ Part.Text "Stop requested." ])

    and stopTask (id: TaskId) =
        let token =
            lock gate (fun () ->
                match taskTokens.TryGetValue id with
                | true, token -> Some token
                | _ -> None)

        match token, store.Task id with
        | Some token, _ ->
            try
                token.Cancel()
            // The task finished between lookup and cancellation; stopping it is then a no-op.
            with :? ObjectDisposedException ->
                ()
        | None, Some task when task.state = TaskState.Waiting ->
            store.SetTaskState(id, TaskState.Done Outcome.Cancelled, now ()) |> ignore
            publishTask id
            report (session task.session) task Outcome.Cancelled
        | None, _ -> ()

    and stopSession (id: SessionId) =
        lock gate (fun () ->
            match stepTokens.TryGetValue id with
            | true, token -> token.Cancel()
            | _ -> ())

        for task in store.Tasks id do
            match task.state with
            | TaskState.Done _ -> ()
            | TaskState.Pending
            | TaskState.Waiting
            | TaskState.Running -> stopTask task.id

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
                    Permissions.decide current.settings.mode (config.rules ()) (scope current) subject,
                    config.classifier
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
                append current.id (MessageBody.Summary(Loop.textOf turn.parts)) |> ignore

                for message in Loop.trailingInputs path do
                    append current.id message.body |> ignore

                return true
            | Error error ->
                append current.id (MessageBody.Notice("Compaction failed: " + error.message))
                |> ignore

                return false
        }

    and answerCall (current: Session) (call: ToolCall) cancellation =
        task {
            let! decision, usage = decide current call cancellation
            usage |> Option.iter (addSpend current.id)

            match decision with
            | Decision.Deny reason ->
                let record =
                    store.CreateTask(current.id, call, TaskState.Done(Outcome.Denied reason))

                publish (Event.TaskChanged record)
                return call.id, TaskReply.Finished(Outcome.Denied reason)
            | Decision.Ask
            | Decision.Classify ->
                let record = store.CreateTask(current.id, call, TaskState.Waiting)
                publish (Event.PermissionRequested record)
                return call.id, TaskReply.Started(record.id, record.output)
            | Decision.Allow when call.name = "ask_user" ->
                // A question waits for the user like a permission prompt; the answer settles it later.
                match Loop.askUser call.arguments with
                | Error reason ->
                    let record =
                        store.CreateTask(current.id, call, TaskState.Done(Outcome.Failed reason))

                    publish (Event.TaskChanged record)
                    return call.id, TaskReply.Finished(Outcome.Failed reason)
                | Ok _ ->
                    let record = store.CreateTask(current.id, call, TaskState.Waiting)
                    publish (Event.TaskChanged record)
                    return call.id, TaskReply.Started(record.id, record.output)
            | Decision.Allow ->
                let record = store.CreateTask(current.id, call, TaskState.Pending)
                let completed = launch current record false (runTool current record)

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
            let instructions = config.instructions current

            let tools =
                Loop.offered config.maxDepth (depth current) builtins (config.tools |> List.map _.spec) current.settings

            let build () =
                Context.build current.settings instructions tools (store.Path current.id)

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
                    append current.id (MessageBody.Assistant turn) |> ignore

                    let! replies =
                        turn.calls
                        |> List.map (fun call -> answerCall current call cancellation)
                        |> Task.WhenAll

                    for callId, answer in replies do
                        append current.id (MessageBody.Result(callId, answer)) |> ignore

                    return not turn.calls.IsEmpty
        }

    and childFinished (current: Session) =
        if not (Loop.unfinished (store.Tasks current.id)) then
            let outcome =
                Loop.childOutcome (store.Path current.id |> List.tryLast |> Option.map _.body)

            let waiter =
                lock gate (fun () ->
                    match childWaiters.TryGetValue current.id with
                    | true, waiter ->
                        childWaiters.Remove current.id |> ignore
                        Some waiter
                    | _ -> None)

            match waiter, current.parent, outcome with
            | Some waiter, _, _ -> waiter.TrySetResult outcome |> ignore
            // A follow-up finished after the spawning task: report to the parent directly.
            | None, Some parent, Outcome.Returned parts ->
                deliver parent (MessageBody.Input(Source.Agent current.id, parts))
            | None, Some parent, Outcome.Failed text ->
                deliver parent (MessageBody.Input(Source.Agent current.id, [ Part.Text text ]))
            | None, _, _ -> ()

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
                            for message in store.AttachQueued id do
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
                let again =
                    lock gate (fun () ->
                        stepTokens.Remove id |> ignore
                        let next, again = HostState.loopEnded id state
                        state <- next
                        again)

                token.Dispose()
                publish (Event.SessionChanged id)

                if not shutdown.IsCancellationRequested then
                    if again then
                        wake id
                    else
                        match store.Session id with
                        | Some current when current.parent.IsSome -> childFinished current
                        | _ -> ()
        }

    let requireOwned id =
        match store.Session id with
        | None -> Error "The Session does not exist."
        | Some current when not (ownsRoot current) -> Error "Another host owns this Session."
        | Some current when current.closed -> Error "The Session is closed."
        | Some current -> Ok current

    member _.Store = store

    /// Claims a root Session for this host and recovers its interrupted work.
    member _.Claim(root: SessionId) =
        match Ownership.TryClaim(store, root, ?holder = config.holder) with
        | None -> Error "Another host owns this Session."
        | Some ownership ->
            lock gate (fun () -> owned[root] <- ownership)
            Recovery.recover store (store.Sessions() |> List.filter (fun s -> s.root = root)) (now ())
            Ok()

    /// Whether this host owns a root Session.
    member _.Owns(root: SessionId) =
        lock gate (fun () -> owned.ContainsKey root)

    /// The derived display state of a Session, or None when it does not exist.
    member _.State(id: SessionId) =
        store.Session id
        |> Option.map (fun current ->
            Loop.sessionState current (store.Tasks id) (lock gate (fun () -> state.stepping.Contains id)))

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
        requireOwned id
        |> Result.map (fun _ ->
            let message =
                store.Queue(id, MessageBody.Input(Source.User, parts), now (), ?client = client)

            wake id
            message)

    member _.Interrupt(id: SessionId) =
        lock gate (fun () ->
            state <- HostState.interrupt id state

            match stepTokens.TryGetValue id with
            | true, token -> token.Cancel()
            | _ -> ())

    member _.Answer(id: TaskId, allow: bool) =
        match store.Task id with
        | Some task when task.state = TaskState.Waiting && task.name <> "ask_user" ->
            requireOwned task.session
            |> Result.map (fun current ->
                if allow then
                    store.SetTaskState(id, TaskState.Pending, now ()) |> ignore
                    launch current task true (runTool current task) |> ignore
                else
                    let outcome = Outcome.Denied "The user denied this call."
                    store.SetTaskState(id, TaskState.Done outcome, now ()) |> ignore
                    publishTask id
                    report current task outcome)
        | _ -> Error "No permission prompt is open for that task."

    /// Answers an open `ask_user` question; the answer reaches the model as the task's notification.
    member _.Respond(id: TaskId, text: string) =
        match store.Task id with
        | Some task when task.state = TaskState.Waiting && task.name = "ask_user" ->
            requireOwned task.session
            |> Result.map (fun current ->
                let outcome = Outcome.Returned [ Part.Text("The user answered: " + text) ]
                store.SetTaskState(id, TaskState.Done outcome, now ()) |> ignore
                publishTask id
                report current task outcome)
        | _ -> Error "No question is open for that task."

    member _.StopTask(id: TaskId) = stopTask id

    member _.StopAll(id: SessionId) = stopSession id

    member this.Close(id: SessionId) =
        this.StopAll id
        store.UpdateSession(id, fun s -> { s with closed = true }) |> ignore
        publish (Event.SessionChanged id)

    /// Summarizes the active path now, as the loop does near the context limit. It occupies the Session
    /// like a step, so Interrupt stops it and input waits for it; a busy Session is refused.
    member _.Compact(id: SessionId) =
        match requireOwned id with
        | Error message -> Error message
        | Ok _ when not (transition (HostState.tryBegin id)) ->
            Error "The Session is busy; interrupt it or wait before compacting."
        | Ok current ->
            let run () =
                task {
                    let token = CancellationTokenSource.CreateLinkedTokenSource shutdown.Token
                    lock gate (fun () -> stepTokens[id] <- token)

                    try
                        try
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
                        let again =
                            lock gate (fun () ->
                                stepTokens.Remove id |> ignore
                                let next, again = HostState.loopEnded id state
                                state <- next
                                again)

                        token.Dispose()
                        publish (Event.SessionChanged id)

                        if again && not shutdown.IsCancellationRequested then
                            wake id
                }

            track (Task.Run(fun () -> run () :> Task))
            Ok()

    member _.Rewind(id: SessionId, head: MessageId option) =
        requireOwned id |> Result.map (fun _ -> store.MoveHead(id, head))

    /// Waits until no model step runs, ignoring background tasks. Headless callers use this to decide
    /// that accepted work is done; background tasks end with the host, as in a non-interactive run.
    member _.WhenStepsIdle(timeout: TimeSpan) =
        task {
            let deadline = DateTimeOffset.UtcNow + timeout
            let mutable idle = false

            while not idle && DateTimeOffset.UtcNow < deadline do
                idle <- lock gate (fun () -> state.stepping.IsEmpty)

                if not idle then
                    do! Task.Delay 20

            return idle
        }

    /// Waits until no Session loop or task of this host is running.
    member _.WhenIdle(timeout: TimeSpan) =
        task {
            let deadline = DateTimeOffset.UtcNow + timeout
            let mutable idle = false

            while not idle && DateTimeOffset.UtcNow < deadline do
                match lock gate (fun () -> Seq.toArray work) with
                | [||] -> idle <- true
                | pending ->
                    let! _ = Task.WhenAny(Task.WhenAll pending, Task.Delay(deadline - DateTimeOffset.UtcNow))
                    ()

            return idle
        }

    interface IDisposable with
        member this.Dispose() =
            shutdown.Cancel()
            this.WhenIdle(TimeSpan.FromSeconds 5.).Wait()

            lock gate (fun () ->
                for ownership in owned.Values do
                    (ownership :> IDisposable).Dispose()

                owned.Clear())

            shutdown.Dispose()
            slots.Dispose()
