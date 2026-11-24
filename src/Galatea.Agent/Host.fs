namespace Galatea.Agent

open System
open System.Collections.Generic
open System.IO
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks

[<RequireQualifiedAccess>]
type private CallReply =
    | Answered of TaskReply
    | Waiting of TaskRecord * reviewedPath: string option

type private SuspendedTurn =
    { replies: (string * CallReply) list
      interrupted: bool
      settled: TaskCompletionSource<unit> }

[<RequireQualifiedAccess>]
type private TaskDelivery =
    | Inline
    | Background
    | Suspended

/// Stateless compute over a shared store. Scheduling facts live in one immutable `HostState` value updated by
/// pure transitions; the remaining fields are live resources (cancellation, completion signals, running work). Every fact needed to continue a Session is in the store.
type Host(store: Store, config: HostConfig) =
    static let maxStopHookBlocks = 3

    static let builtins =
        [ { name = "agent"
            description =
              "Start a child agent in the background. It shares your directory read-only by default. An explicit workdir grants local writes in an existing independent subdirectory and keeps the shell offline. Its final answer arrives as a notification."
            schema =
              """{"type":"object","properties":{"prompt":{"type":"string"},"tools":{"type":"array","items":{"type":"string"}},"workdir":{"type":"string","description":"Existing independent subdirectory, absolute or relative to this Session."}},"required":["prompt"]}""" }
          { name = "agent_send"
            description = "Send a follow-up message to a child agent Session."
            schema =
              """{"type":"object","properties":{"session":{"type":"string"},"message":{"type":"string"}},"required":["session","message"]}""" }
          { name = "task_stop"
            description = "Stop a background task."
            schema = """{"type":"object","properties":{"task":{"type":"string"}},"required":["task"]}""" }
          { name = "ask_user"
            description =
              "Ask the user a question when a decision belongs to them. The current turn waits for the user and receives their answer as this call’s result. Offer up to 6 short options (60 characters each) when they help; the user can always answer in their own words."
            schema =
              """{"type":"object","properties":{"question":{"type":"string"},"options":{"type":"array","items":{"type":"string"}}},"required":["question"]}""" }
          SessionHistory.spec ]

    static let builtInNames = builtins |> List.map _.name |> Set.ofList
    static let usesLeafSlot (name: string) = not (builtInNames.Contains name)

    let startedAt = config.clock ()

    do Recovery.recover store (store.RecoveryCandidates()) startedAt

    let gate = obj ()
    let mutable state = HostState.empty
    let suspended = Dictionary<SessionId, SuspendedTurn>()
    let instructionSnapshots = Dictionary<SessionId, string * string>()

    let mutable stepsIdle =
        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

    let shutdown = new CancellationTokenSource()
    let slots = new SemaphoreSlim(config.maxTasks)
    let mutable leafRunning = 0
    let mutable leafPending = 0
    let stepTokens = Dictionary<SessionId, CancellationTokenSource>()
    let taskTokens = Dictionary<TaskId, CancellationTokenSource>()
    let childWaiters = Dictionary<SessionId, TaskCompletionSource<Outcome>>()
    let work = Dictionary<SessionId, HashSet<Task>>()
    let closing = obj ()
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

    let adapterMap tools =
        tools |> List.map (fun adapter -> adapter.spec.name, adapter) |> Map.ofList

    let rootAdapters = adapterMap config.tools

    let childAdapters writable tools =
        tools
        |> List.filter (fun tool ->
            tool.kind = ToolKind.Read
            || tool.kind = ToolKind.Shell
            || tool.kind = ToolKind.Harness
            || (writable && tool.kind = ToolKind.Edit))
        |> adapterMap

    let readOnlyAdapters = childAdapters false config.childTools
    let writableAdapters = childAdapters true config.writableChildTools

    let adapters (current: Session) =
        match current.parent, current.workspaceWrite with
        | None, _ -> rootAdapters
        | Some _, false -> readOnlyAdapters
        | Some _, true -> writableAdapters

    let toolFor current name =
        match name with
        | "agent"
        | "agent_send" -> Some(ToolKind.Agent, None)
        | "task_stop"
        | "session_history"
        | "ask_user" -> Some(ToolKind.Harness, None)
        | _ ->
            (adapters current).TryFind name
            |> Option.map (fun adapter -> adapter.kind, Some adapter)

    let classifier = config.classifier |> Option.map AutoClassifier.bounded

    let scope (session: Session) =
        { directory = session.settings.directory
          sessionDirectory = store.SessionDirectory session.id
          readablePaths = []
          protectedPaths = []
          home = config.home }
        |> config.permissionScope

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

    let offeredTools (current: Session) =
        Loop.offered
            config.maxDepth
            (depth current)
            builtins
            (adapters current |> Map.values |> Seq.map _.spec |> Seq.toList)
            current.settings

    let frozenInstructions (current: Session) =
        match instructionSnapshots.TryGetValue current.id with
        | true, (directory, rendered) when directory = current.settings.directory -> Some rendered
        | _ -> None

    let requestBuilder (current: Session) =
        let instructions =
            lock gate (fun () ->
                match frozenInstructions current with
                | Some rendered -> rendered
                | None ->
                    let rendered = config.instructions current

                    match store.Session current.id with
                    | Some latest when not latest.closed && latest.settings.directory = current.settings.directory ->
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

                        instructionSnapshots[current.id] <- current.settings.directory, rendered
                    | _ -> ()

                    rendered)

        Context.build current.settings instructions (offeredTools current)

    let currentCutoff id =
        lock gate (fun () -> state.microcompactCutoff.TryFind id)

    let instructionLength current =
        lock gate (fun () -> frozenInstructions current)
        |> Option.defaultWith (fun () -> config.instructions current)
        |> String.length

    let estimateContext (current: Session) path =
        let cutoff = currentCutoff current.id
        let messages = Context.applyMicrocompact cutoff path
        Context.estimateInput cutoff.IsNone (instructionLength current) (offeredTools current) messages

    let estimate cutoff (request: ModelRequest) =
        // The last reported usage may include tool results that the pinned view has replaced.
        match cutoff with
        | None -> Context.estimate request
        | Some _ -> Context.estimateInput false request.instructions.Length request.tools request.messages

    let clearContext id =
        instructionSnapshots.Remove id |> ignore
        state <- HostState.clearMicrocompactCutoff id state

    let clearClosed ids =
        for id in ids do
            instructionSnapshots.Remove id |> ignore

            match suspended.TryGetValue id with
            | true, turn ->
                suspended.Remove id |> ignore
                turn.settled.SetResult()
            | _ -> ()

            state <- HostState.clearSession id state
            config.onSessionCleared id

    let isStepping id =
        lock gate (fun () -> state.stepping.Contains id)

    let sessionHistory current arguments =
        let inspect target (session: Session, counts, path, tasks) =
            let stepping = lock gate (fun () -> state.stepping)

            let stateOf (session: Session) tasks =
                Loop.sessionState session tasks (stepping.Contains session.id)

            let children =
                let byParent = store.Descendants target |> List.groupBy _.parent |> Map.ofList

                let rec walk parent depth =
                    seq {
                        for child in Map.tryFind (Some parent) byParent |> Option.defaultValue [] do
                            yield depth, child
                            yield! walk child.id (depth + 1)
                    }

                walk target 1
                |> Seq.truncate (SessionHistory.descendantLimit + 1)
                |> Seq.map (fun (depth, child) -> depth, child, stateOf child (store.UnfinishedTasks child.id))
                |> List.ofSeq

            let output task =
                let (FileRef relative) = task.output
                let full = Path.GetFullPath(Path.Combine(store.SessionDirectory target, relative))
                task, if File.Exists full then full else relative

            SessionHistory.formatInspect
                config.inlineChars
                session
                (stateOf session tasks)
                counts
                (estimateContext session path)
                (config.contextWindow session.settings)
                children
                (SessionHistory.recentTasks tasks |> List.map output)

        SessionHistory.parse current arguments
        |> Result.bind (function
            | SessionHistory.Request.List options ->
                let summaries =
                    store.ObserveSummaries(
                        includeClosed = options.includeClosed,
                        rootsOnly = options.rootsOnly,
                        ?since = options.since,
                        ?until = options.until
                    )

                let stepping = lock gate (fun () -> state.stepping)
                Ok(SessionHistory.formatList config.inlineChars current.id stepping options summaries)
            | SessionHistory.Request.Search options ->
                let filter =
                    { sessionFilter =
                        fun session ->
                            options.workdir
                            |> Option.forall (fun directory -> Permissions.within directory session.settings.directory)
                      includeClosed = options.includeClosed
                      rootsOnly = options.rootsOnly
                      kinds = options.kinds
                      errorsOnly = options.errorsOnly
                      since = options.since
                      until = options.until
                      query = options.query }

                let hits, hasMore =
                    store.SearchMessages(filter, SessionHistory.tryMatchMessage options.query, options.limit)

                Ok(SessionHistory.formatSearch config.inlineChars current.id hits hasMore)
            | SessionHistory.Request.Inspect target ->
                match store.ObserveInspection target with
                | Some inspection -> Ok(inspect target inspection)
                | None -> Error "No Session with that ID exists."
            | SessionHistory.Request.Read options ->
                match store.ReadHistory(options.target, options.activeBranchOnly, options.message, options.around) with
                | None -> Error "No Session with that ID exists."
                | Some messages -> SessionHistory.formatRead config.inlineChars options messages)
        |> function
            | Ok text -> Outcome.Returned [ Part.Text text ]
            | Error reason -> Outcome.Failed reason

    let publishTask id =
        store.Task id |> Option.iter (Event.TaskChanged >> publish)

    let writeSaved (current: Session) files =
        for relative: string, text: string in files do
            let path = Path.Combine(store.SessionDirectory current.id, relative)
            let directory = Directory.CreateDirectory(Path.GetDirectoryName path |> nonNull)

            let temporary =
                Path.Combine(directory.FullName, Guid.NewGuid().ToString("N") + ".galatea.tmp")

            let stream =
                new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None)

            let mutable moved = false

            try
                do
                    use stream = stream
                    stream.Write(Encoding.UTF8.GetBytes text)
                    stream.Flush(flushToDisk = true)

                File.Move(temporary, path, overwrite = true)
                moved <- true
            finally
                if not moved then
                    File.Delete temporary

    let agentArguments arguments =
        let parse (root: JsonElement) =
            let parseDirectory =
                match
                    root.EnumerateObject()
                    |> Seq.filter (fun field -> field.NameEquals "workdir")
                    |> Seq.truncate 2
                    |> List.ofSeq
                with
                | [] -> Ok None
                | [ field ] ->
                    let value = field.Value

                    match ToolArguments.tryText value with
                    | Some path when not (String.IsNullOrWhiteSpace path) && not (path.Contains '\u0000') ->
                        Ok(Some path)
                    | _ -> Error "agent 'workdir' must be a nonblank directory path."
                | _ -> Error "agent 'workdir' can only be specified once."

            ToolArguments.requiredText "agent" root "prompt"
            |> Result.bind (fun prompt -> parseDirectory |> Result.map (fun directory -> prompt, directory))
            |> Result.bind (fun (prompt, directory) ->
                let error = Error "agent 'tools' must be an array of strings."

                match root.TryGetProperty "tools" with
                | false, _ -> Ok(prompt, None, directory)
                | true, value when value.ValueKind = JsonValueKind.Array ->
                    let mutable items = value.EnumerateArray()
                    let mutable tools = Ok Set.empty

                    while Result.isOk tools && items.MoveNext() do
                        match ToolArguments.tryText items.Current with
                        | Some name -> tools <- Result.map (Set.add name) tools
                        | None -> tools <- error

                    tools |> Result.map (fun selected -> prompt, Some selected, directory)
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
                        if not shutdown.IsCancellationRequested then
                            store.TryMarkClean(id, Recovery.plan)

                        HostState.resetTurnSteps id next, false))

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
        lock gate (fun () ->
            if isOpen id then
                track id (Task.Run(fun () -> runLoop id :> Task))
            else
                transition (fun current -> HostState.loopEnded id current |> fst, ()))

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
    and launch (current: Session) (record: TaskRecord) origin delivery reviewedPath =
        let cancellation = CancellationTokenSource.CreateLinkedTokenSource shutdown.Token

        let completion =
            TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

        lock gate (fun () ->
            taskTokens[record.id] <- cancellation

            if delivery <> TaskDelivery.Suspended then
                state <- HostState.taskStarted record.id (delivery = TaskDelivery.Background) state)

        let execute () =
            task {
                let started = ref false
                let leaf = usesLeafSlot record.name

                let! outcome =
                    task {
                        try
                            if leaf then
                                Interlocked.Increment(&leafPending) |> ignore

                                try
                                    do! slots.WaitAsync cancellation.Token
                                finally
                                    Interlocked.Decrement(&leafPending) |> ignore

                                Interlocked.Increment(&leafRunning) |> ignore

                            try
                                lock gate (fun () ->
                                    if not cancellation.IsCancellationRequested && onBranch current.id origin then
                                        store.SetTaskState(record.id, TaskState.Running, now ()) |> ignore
                                        started.Value <- true)

                                if started.Value then
                                    publishTask record.id
                                    let! result = runTool current origin record reviewedPath cancellation.Token

                                    if record.name = SessionHistory.spec.name then
                                        return result
                                    else
                                        let outcome, files = Loop.saveLarge config.inlineChars record.id result
                                        writeSaved current files
                                        return outcome
                                else
                                    return Outcome.Cancelled
                            finally
                                if leaf then
                                    Interlocked.Decrement(&leafRunning) |> ignore
                                    slots.Release() |> ignore
                        with
                        | :? OperationCanceledException when not started.Value -> return Outcome.Cancelled
                        | :? OperationCanceledException when shutdown.IsCancellationRequested ->
                            return Outcome.Unknown(Recovery.interruptionFor record)
                        | :? OperationCanceledException -> return Outcome.Unknown "Stopped before it finished."
                        // boundary: A tool fault becomes that task's failure; the host keeps serving other work.
                        | failure -> return Outcome.Failed failure.Message
                    }

                let outcome =
                    if record.name = SessionHistory.spec.name then
                        SessionHistory.boundOutcome config.inlineChars outcome
                    else
                        outcome

                lock gate (fun () ->
                    store.SetTaskState(record.id, TaskState.Done outcome, now ()) |> ignore

                    if onBranch current.id origin then
                        state <- HostState.recordToolOutcome current.id outcome state)

                publishTask record.id

                let decision =
                    lock gate (fun () ->
                        taskTokens.Remove record.id |> ignore

                        if delivery = TaskDelivery.Suspended then
                            Report.None
                        else
                            let next, decision = HostState.taskFinished record.id outcome state
                            state <- next
                            decision)

                cancellation.Dispose()
                completion.TrySetResult() |> ignore

                match decision with
                | Report.Notify outcome -> report record outcome
                | Report.Inline _
                | Report.Background
                | Report.None ->
                    if delivery = TaskDelivery.Suspended then
                        wake current.id
            }

        track current.id (Task.Run(fun () -> execute () :> Task))
        completion.Task

    /// Waits for completion, the inline deadline, or an interrupt, then answers the call exactly once.
    and reply (record: TaskRecord) (completed: Task) (inlineWait: TimeSpan) (cancellation: CancellationToken) =
        task {
            let! _ = Task.WhenAny(completed, Task.Delay(inlineWait, cancellation))

            return
                match transition (HostState.waitEnded record.id) with
                | Report.Inline outcome -> TaskReply.Finished outcome
                | Report.Background
                | Report.Notify _
                | Report.None -> TaskReply.Started(record.id, record.output)
        }

    and toolContext (current: Session) (task: TaskRecord) origin reviewedPath =
        let sessionDirectory = store.SessionDirectory current.id
        let (FileRef output) = task.output
        let outputPath = Path.Combine(sessionDirectory, output)
        let (TaskId taskId) = task.id

        { session = current.id
          settings = current.settings
          directory = current.settings.directory
          sessionDirectory = sessionDirectory
          reviewedPath = reviewedPath
          commitObservation =
            fun commit ->
                lock gate (fun () ->
                    if onBranch current.id origin then
                        commit ())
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

    and runTool (current: Session) origin (task: TaskRecord) reviewedPath : CancellationToken -> Task<Outcome> =
        match task.name with
        | "agent" -> runAgent current origin task.arguments
        | "agent_send" -> sendToAgent current origin task.arguments
        | "task_stop" -> stopFromTool current task.arguments
        | "session_history" ->
            fun cancellation ->
                cancellation.ThrowIfCancellationRequested()
                Task.FromResult(sessionHistory current task.arguments)
        | name ->
            match Map.tryFind name (adapters current) with
            | None -> fun _ -> Task.FromResult(Outcome.Failed "This tool is no longer available.")
            | Some adapter ->
                fun cancellation ->
                    adapter.run (toolContext current task origin reviewedPath) task.arguments cancellation

    and onBranch id origin =
        isOpen id && store.IsOnBranch(id, origin)

    and runAgent (current: Session) origin arguments =
        fun cancellation ->
            task {
                let childSettings =
                    agentArguments arguments
                    |> Result.bind (fun (prompt, selected, workdir) ->
                        let writable = workdir.IsSome

                        let directory =
                            match workdir with
                            | None -> Ok current.settings.directory
                            | Some _ when current.parent.IsSome && not current.workspaceWrite ->
                                Error "A read-only child Session cannot delegate workspace writes."
                            | Some path -> config.childDirectory current.settings.directory path

                        directory
                        |> Result.map (fun directory ->
                            let catalog = if writable then writableAdapters else readOnlyAdapters
                            let available = Set.union builtInNames (catalog |> Map.keys |> Set.ofSeq)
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

                            if not (onBranch current.id origin) then
                                Error "The calling turn is no longer active."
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
                            |> Option.exists (fun owner -> not owner.closed && belongsTo current.id owner))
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
        | (TaskState.Pending | TaskState.Approved | TaskState.WaitingForPermission _ | TaskState.WaitingForAnswer), _ ->
            store.SetTaskState(task.id, TaskState.Done Outcome.Cancelled, now ()) |> ignore

            fun () ->
                publishTask task.id

                if notify && (TaskState.isWaiting task.state || task.state = TaskState.Approved) then
                    wake task.session
                elif notify then
                    report task Outcome.Cancelled
        | TaskState.Running, _ -> ignore

    and interruptSuspended id =
        lock gate (fun () ->
            match suspended.TryGetValue id with
            | false, _ -> None
            | true, turn ->
                suspended[id] <- { turn with interrupted = true }

                turn.replies
                |> List.choose (function
                    | _, CallReply.Waiting(record, _) ->
                        store.Task record.id |> Option.map (fun task -> prepareStopTask task false)
                    | _ -> None)
                |> Some)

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

                match suspended.TryGetValue id with
                | true, turn -> suspended[id] <- { turn with interrupted = true }
                | _ -> ()

                token, store.UnfinishedTasks id |> List.map (fun task -> prepareStopTask task true))

        token |> Option.iter cancel

        for stop in tasks do
            stop ()

    and decide (current: Session) (call: ToolCall) tool (cancellation: CancellationToken) =
        task {
            let subject =
                match tool with
                | None -> Error "This tool is not available."
                | Some(kind, adapter) ->
                    let target =
                        match adapter with
                        | Some(adapter: ToolAdapter) ->
                            adapter.target
                                { directory = current.settings.directory
                                  sessionDirectory = store.SessionDirectory current.id }
                                call.arguments
                        | _ -> Ok Target.Nothing

                    target
                    |> Result.map (fun target ->
                        { tool = call.name
                          kind = kind
                          target = target })

            match subject with
            | Error message -> return Decision.Deny message, None, None
            | Ok _ when not (current.settings.tools.Contains call.name) ->
                return Decision.Deny "This tool is not selected for the Session.", None, None
            | Ok _ when call.name = "agent" && depth current >= config.maxDepth ->
                return Decision.Deny "The child agent depth limit has been reached.", None, None
            | Ok { target = Target.NetworkCommand _ } when current.parent.IsSome ->
                return Decision.Deny "Child sessions cannot use network-enabled shell.", None, None
            | Ok subject ->
                let reviewedPath =
                    match subject.target with
                    | Target.Path path -> Some path
                    | _ -> None

                let! decision, usage =
                    task {
                        match
                            scope current
                            |> Result.bind (fun scope ->
                                match current.workspaceWrite, subject.kind, subject.target with
                                | true, _, _ when scope.directory <> current.settings.directory ->
                                    Error "The writable child workdir no longer resolves to its bound path."
                                | true, ToolKind.Edit, Target.Path path when
                                    not (Permissions.within scope.directory path)
                                    || List.exists (fun root -> Permissions.within root path) scope.protectedPaths
                                    ->
                                    Error "Child file writes must stay within its workdir and outside protected paths."
                                | _ -> Ok(Permissions.decide current.settings.mode (config.rules ()) scope subject)),
                            classifier
                        with
                        | Ok Decision.Classify, None -> return Decision.Ask, None
                        | Ok Decision.Classify, Some classify ->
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
                                        let judged = classify request timeout.Token

                                        judged.ContinueWith(
                                            (fun (failed: Task<_>) -> failed.Exception |> ignore),
                                            TaskContinuationOptions.OnlyOnFaulted
                                        )
                                        |> ignore

                                        return! judged.WaitAsync timeout.Token
                                    // boundary: Classifier failures require a human decision.
                                    with failure ->
                                        return Error failure.Message
                                }

                            return Loop.classified verdict
                        | Ok decision, _ -> return decision, None
                        | Error reason, _ -> return Decision.Deny reason, None
                    }

                return decision, usage, reviewedPath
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

    and compact (current: Session) (summaryInput: Message list) (cancellation: CancellationToken) =
        let prompt =
            { id = MessageId "compact"
              session = current.id
              parent = None
              at = now ()
              body = MessageBody.Input(Source.Harness "compaction", [ Part.Text "Write the summary now." ]) }

        let rec summarize retries cutoff messages =
            task {
                cancellation.ThrowIfCancellationRequested()

                let request =
                    Context.build current.settings Loop.compactionInstructions [] (messages @ [ prompt ])

                match! stream current request cancellation with
                | Error error when error.kind = ProviderErrorKind.ContextLimit && not error.started && retries > 0 ->
                    match cutoff with
                    | Some _ -> return! summarize (retries - 1) None (Context.applyMicrocompact cutoff messages)
                    | None ->
                        match Context.trimForCompaction messages with
                        | Some kept -> return! summarize (retries - 1) None kept
                        | None -> return Error error
                | result -> return result
            }

        task {
            let fullPath = store.Path current.id

            let fallbackCutoff =
                match currentCutoff current.id with
                | Some _ -> None
                | None -> Context.selectMicrocompactCutoff summaryInput

            match! summarize 2 fallbackCutoff summaryInput with
            | Ok turn ->
                cancellation.ThrowIfCancellationRequested()
                addSpend current.id turn.usage
                let trailing = Loop.trailingInputs fullPath
                let files = Loop.recentTouchedFiles 10 fullPath

                let summary =
                    let text = Loop.textOf turn.parts

                    let recent =
                        if files.IsEmpty then
                            ""
                        else
                            "\n\nRecently referenced files:\n"
                            + (files |> List.map (fun p -> "- " + p) |> String.concat "\n")

                    text
                    + recent
                    + "\n\nUse session_history to search or read earlier messages from before this summary."

                let parent =
                    match trailing with
                    | first :: _ -> first.parent
                    | [] -> (List.last fullPath).id |> Some

                cancellation.ThrowIfCancellationRequested()

                let appended =
                    lock gate (fun () ->
                        if isOpen current.id then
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
                append current.id (MessageBody.Notice("Compaction failed: " + error.message))
                |> ignore

                return false
        }

    and answerCall (current: Session) origin (call: ToolCall) tool hasNextBatch (cancellation: CancellationToken) =
        task {
            let! decision, usage, reviewedPath = decide current call tool cancellation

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
                | Decision.Allow when call.name = "ask_user" ->
                    match Loop.askUser call.arguments with
                    | Ok _ -> TaskState.WaitingForAnswer
                    | Error reason -> TaskState.Done(Outcome.Failed reason)
                | Decision.Allow -> TaskState.Pending

            let inlineWait =
                match initial, tool, call.name with
                | TaskState.Pending, Some(_, Some adapter), _ ->
                    let wait = adapter.inlineWait call.arguments

                    if wait <> TimeSpan.Zero && hasNextBatch then
                        Timeout.InfiniteTimeSpan
                    else
                        wait
                | TaskState.Pending, _, "agent" -> TimeSpan.Zero
                | _ -> TimeSpan.FromSeconds 10.

            let background = inlineWait = TimeSpan.Zero

            let admitted =
                lock gate (fun () ->
                    if not cancellation.IsCancellationRequested && isOpen current.id then
                        let record = store.CreateTask(current.id, call, initial, origin)

                        match initial with
                        | TaskState.Done outcome -> state <- HostState.recordToolOutcome current.id outcome state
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
                                    reviewedPath
                                :> Task
                            else
                                Task.CompletedTask

                        Some(record, completed)
                    else
                        None)

            match admitted with
            | None -> return call.id, CallReply.Answered(TaskReply.Finished Outcome.Cancelled)
            | Some(record, completed) ->
                match initial with
                | TaskState.Done outcome ->
                    publish (Event.TaskChanged record)
                    return call.id, CallReply.Answered(TaskReply.Finished outcome)
                | TaskState.WaitingForPermission _ ->
                    publish (Event.PermissionRequested record)
                    return call.id, CallReply.Waiting(record, reviewedPath)
                | TaskState.WaitingForAnswer ->
                    publish (Event.TaskChanged record)
                    return call.id, CallReply.Waiting(record, reviewedPath)
                | TaskState.Pending when background ->
                    return call.id, CallReply.Answered(TaskReply.Started(record.id, record.output))
                | _ ->
                    let! answer = reply record completed inlineWait cancellation
                    return call.id, CallReply.Answered answer
        }

    and finishTurn (current: Session) (turn: AssistantTurn) (cancellation: CancellationToken) =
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
                            state <- HostState.incrementStopBlocks current.id state)

                return appended.IsSome
            | Ok() ->
                lock gate (fun () -> state <- HostState.resetStopBlocks current.id state)
                return false
        }

    /// One model step and its tool calls. Returns whether the loop should continue.
    and step (current: Session) (cancellation: CancellationToken) =
        task {
            cancellation.ThrowIfCancellationRequested()

            let path = store.Path current.id

            let build cutoff =
                requestBuilder current (Context.applyMicrocompact cutoff path)

            let cutoff = currentCutoff current.id
            let request = build cutoff
            let window = config.contextWindow current.settings
            let reserved = config.reservedOutput current.settings

            let! prepared =
                if Context.needsCompaction window reserved (estimate cutoff request) then
                    task {
                        let candidate = Context.selectMicrocompactCutoff path

                        let lighter =
                            match candidate with
                            | Some next when candidate <> cutoff ->
                                let pinned =
                                    lock gate (fun () ->
                                        if isOpen current.id then
                                            state <- HostState.setMicrocompactCutoff current.id next state
                                            true
                                        else
                                            false)

                                if pinned then Some(build candidate) else None
                            | _ -> None

                        let candidateRequest = lighter |> Option.defaultValue request

                        let fits request =
                            let input = estimate candidate request

                            not (Context.needsCompaction window reserved input)
                            && decimal input + decimal reserved < decimal window
                                                                  * decimal Context.microcompactTargetPercent
                                                                  / 100M

                        if Option.exists fits lighter then
                            return Some candidateRequest
                        else
                            let! compacted = compact current candidateRequest.messages cancellation

                            return
                                if compacted then
                                    Some(requestBuilder current (store.Path current.id))
                                else
                                    None
                    }
                else
                    Task.FromResult(Some request)

            match prepared with
            | None -> return false
            | Some request ->
                cancellation.ThrowIfCancellationRequested()

                let! result =
                    task {
                        match! stream current request cancellation with
                        | Error error when error.kind = ProviderErrorKind.ContextLimit && not error.started ->
                            let! compacted = compact current request.messages cancellation

                            if compacted then
                                return! stream current (requestBuilder current (store.Path current.id)) cancellation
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
                    | Some _ when turn.calls.IsEmpty -> return! finishTurn current turn cancellation
                    | Some assistant ->
                        lock gate (fun () -> state <- HostState.resetStopBlocks current.id state)
                        let latest = session current.id

                        let batches =
                            turn.calls
                            |> List.map (fun call -> call, toolFor latest call.name)
                            |> Loop.toolBatches (fun (_, tool) -> Option.exists (fst >> Loop.isConcurrencySafe) tool)
                            |> List.indexed

                        let last = batches.Length - 1

                        let answer hasNextBatch ((call: ToolCall), tool) =
                            // Keep the stored assistant turn paired even when an interrupt skips later batches.
                            if cancellation.IsCancellationRequested then
                                Task.FromResult(call.id, CallReply.Answered(TaskReply.Finished Outcome.Cancelled))
                            else
                                answerCall latest assistant.message.id call tool hasNextBatch cancellation

                        let replies = ResizeArray<_>()

                        for index, (batch, concurrent) in batches do
                            let answer = answer (index < last)

                            if concurrent then
                                let! answers = batch |> List.map answer |> Task.WhenAll
                                replies.AddRange answers
                            else
                                for call in batch do
                                    let! reply = answer call
                                    replies.Add reply

                        let replies = List.ofSeq replies

                        let messages, cancelled =
                            lock gate (fun () ->
                                if not (isOpen current.id) then
                                    [], []
                                elif cancellation.IsCancellationRequested then
                                    let results, cancelled =
                                        ([], replies)
                                        ||> List.mapFold (fun cancelled (id, reply) ->
                                            match reply with
                                            | CallReply.Answered answer -> (id, answer), cancelled
                                            | CallReply.Waiting(record, _) ->
                                                match (store.Task record.id).Value.state with
                                                | TaskState.Done outcome ->
                                                    (id, TaskReply.Finished outcome), cancelled
                                                | _ ->
                                                    store.SetTaskState(
                                                        record.id,
                                                        TaskState.Done Outcome.Cancelled,
                                                        now ()
                                                    )
                                                    |> ignore

                                                    (id, TaskReply.Finished Outcome.Cancelled), record.id :: cancelled)

                                    store.AppendTurnResults(current.id, results, now ()), cancelled
                                elif
                                    replies
                                    |> List.exists (
                                        snd
                                        >> function
                                            | CallReply.Waiting _ -> true
                                            | _ -> false
                                    )
                                then
                                    suspended[current.id] <-
                                        { replies = replies
                                          interrupted = false
                                          settled =
                                            TaskCompletionSource<unit>(
                                                TaskCreationOptions.RunContinuationsAsynchronously
                                            ) }

                                    [], []
                                else
                                    let results =
                                        replies
                                        |> List.choose (function
                                            | id, CallReply.Answered answer -> Some(id, answer)
                                            | _ -> None)

                                    store.AppendTurnResults(current.id, results, now ()), [])

                        cancelled |> List.iter publishTask
                        messages |> List.iter (Event.MessageAppended >> publish)
                        cancellation.ThrowIfCancellationRequested()
                        return true
        }

    and resumeTurn (current: Session) =
        let ready, messages =
            lock gate (fun () ->
                match suspended.TryGetValue current.id with
                | false, _ -> true, []
                | true, turn ->
                    let tasks =
                        turn.replies
                        |> List.choose (function
                            | _, CallReply.Waiting(record, path) -> Some(store.Task record.id |> Option.get, path)
                            | _ -> None)

                    if tasks |> List.exists (fun (task, _) -> taskTokens.ContainsKey task.id) then
                        false, []
                    else
                        match tasks |> List.tryFind (fun (task, _) -> task.state = TaskState.Approved) with
                        | Some(task, path) ->
                            launch current task task.turn.Value TaskDelivery.Suspended path |> ignore
                            false, []
                        | None when tasks |> List.exists (fst >> _.state >> TaskState.isWaiting) -> false, []
                        | None ->
                            let outcomes =
                                tasks
                                |> List.map (fun (task, _) ->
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
                                     | CallReply.Waiting(record, _) -> TaskReply.Finished outcomes[record.id]))

                            let messages = store.AppendTurnResults(current.id, replies, now ())
                            suspended.Remove current.id |> ignore
                            turn.settled.SetResult()

                            if turn.interrupted then
                                true,
                                messages
                                @ [ store.Append(current.id, MessageBody.Notice "Interrupted.", now ()) ]
                            else
                                true, messages)

        messages |> List.iter (Event.MessageAppended >> publish)
        ready

    and childFinished id =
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

    and runLoop (id: SessionId) =
        task {
            let token = CancellationTokenSource.CreateLinkedTokenSource shutdown.Token
            lock gate (fun () -> stepTokens[id] <- token)

            try
                try
                    let mutable continuing = true

                    while continuing do
                        let current = session id

                        if current.closed || not (resumeTurn current) then
                            continuing <- false
                        else
                            let attached =
                                lock gate (fun () ->
                                    if isOpen id then
                                        let attached = store.AttachQueued id

                                        if
                                            attached
                                            |> List.exists (fun stored ->
                                                match stored.message.body with
                                                | MessageBody.Input(Source.User, _) -> true
                                                | _ -> false)
                                        then
                                            state <- HostState.resetStopBlocks id state

                                        attached
                                    else
                                        [])

                            for message in attached do
                                publish (Event.MessageAppended message)

                            if not (Loop.needsStep (store.Head id |> Option.map _.body)) then
                                continuing <- false
                            elif
                                Loop.budgetSpent current
                                || (current.root <> current.id
                                    && store.Session current.root |> Option.exists Loop.budgetSpent)
                            then
                                append id (MessageBody.Notice "The Session budget is spent.") |> ignore
                                continuing <- false
                            else
                                lock gate (fun () ->
                                    if isOpen id then
                                        state <- HostState.modelStepped id state)

                                let! more = step current token.Token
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

        store.Recover(id, Recovery.plan, now ())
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

    static member BuiltInTools = builtins

    member _.Store = store

    member _.RuntimeMetrics() =
        startedAt, Volatile.Read(&leafRunning), Volatile.Read(&leafPending), config.maxTasks

    member _.SessionMetrics(id: SessionId) : int * int =
        lock gate (fun () ->
            defaultArg (state.turnSteps.TryFind id) 0, defaultArg (state.consecutiveToolFailures.TryFind id) 0)

    member _.InstructionLength(current: Session) = instructionLength current

    member _.EstimateContext(current: Session, path: Message list) = estimateContext current path

    member _.IsStepping(id: SessionId) : bool = isStepping id

    /// The derived display state of a Session, or None when it does not exist.
    member _.State(id: SessionId) =
        store.Session id
        |> Option.map (fun current -> Loop.sessionState current (store.UnfinishedTasks id) (isStepping id))

    /// Whether a Session is running or waiting for the user. A supervisor stays alive while true.
    member _.Busy() =
        lock gate (fun () -> not state.stepping.IsEmpty || store.HasUnfinishedTasks())

    member _.CreateSession(settings: Settings, ?title: string, ?id: SessionId, ?selector: string) =
        lock gate (fun () -> store.CreateSession(settings, None, title, now (), ?id = id, ?selector = selector))

    member _.Send(id, parts: Part list, ?client: ClientRequest) =
        lock gate (fun () ->
            requireOpen id
            |> Result.bind (fun _ -> store.Queue(id, MessageBody.Input(Source.User, parts), now (), ?client = client))
            |> Result.map (fun stored ->
                if stored.queued then
                    state <- HostState.resetStopBlocks id state

                wake id
                stored))

    member _.Interrupt(id: SessionId) =
        let token, stops =
            lock gate (fun () ->
                state <- HostState.interrupt id state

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

    member _.Bind(id: SessionId, change: Settings -> Result<Settings, string>) =
        lock gate (fun () ->
            requireOpen id
            |> Result.bind (fun current ->
                change current.settings
                |> Result.bind (fun next ->
                    let directoryChanged = next.directory <> current.settings.directory

                    if directoryChanged && suspended.ContainsKey id then
                        Error "Finish the waiting turn before changing the working directory."
                    else
                        store.Bind(id, fun _ -> next)
                        |> Result.map (fun () ->
                            if directoryChanged then
                                instructionSnapshots.Remove id |> ignore))))

    member _.Answer(id: TaskId, allow: bool, ?beforeApprove: unit -> Result<unit, string>) =
        let outcome = Outcome.Denied "The user denied this call."

        lock gate (fun () ->
            match store.Task id with
            | Some({ state = TaskState.WaitingForPermission directory } as task) ->
                requireOpen task.session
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
                                store.SetTaskState(id, TaskState.Approved, now ()) |> ignore
                                task)
                        | _ -> Error "The calling turn is no longer active."
                    else
                        store.SetTaskState(id, TaskState.Done outcome, now ()) |> ignore
                        Ok task)
            | _ -> Error "No permission prompt is open for that task.")
        |> Result.map (fun task ->
            publishTask id
            wake task.session)

    /// Answers an open `ask_user` question and wakes its issuing turn.
    member _.Respond(id: TaskId, text: string) =
        let outcome = Outcome.Returned [ Part.Text("The user answered: " + text) ]

        lock gate (fun () ->
            match store.Task id with
            | Some({ state = TaskState.WaitingForAnswer } as task) ->
                requireOpen task.session
                |> Result.map (fun _ ->
                    store.SetTaskState(id, TaskState.Done outcome, now ()) |> ignore
                    state <- HostState.recordToolOutcome task.session outcome state
                    task)
            | _ -> Error "No question is open for that task.")
        |> Result.map (fun task ->
            publishTask id
            wake task.session)

    member _.StopTask(id: TaskId) = stopTask id

    member _.StopAll(id: SessionId) = stopSession id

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

    member this.Delete(id: SessionId, force: bool) : Result<SessionId list, string> =
        lock closing (fun () ->
            let target =
                lock gate (fun () -> store.Session id |> Option.map (subtree >> List.exists openOrActive))

            match target with
            | None -> Error "No Session with that ID exists."
            | Some true when not force ->
                Error "The Session or a descendant is still open or active. Stop it first or pass --force."
            | Some active ->
                if active then
                    this.Close id

                let ids = id :: (store.Descendants id |> List.map _.id)

                let pending () =
                    lock gate (fun () ->
                        [| for session in ids do
                               match work.TryGetValue session with
                               | true, tasks -> yield! tasks |> Seq.filter (fun task -> not task.IsCompleted)
                               | false, _ -> () |])

                if (waitForIdle (TimeSpan.FromSeconds 5.) pending).GetAwaiter().GetResult() then
                    lock gate (fun () ->
                        let deleted = store.Delete id
                        clearClosed deleted
                        Ok deleted)
                else
                    Error "The Session is still stopping. Retry deletion once its work exits.")

    /// Summarizes the active path now, as the loop does near the context limit. It occupies the Session
    /// like a step, so Interrupt stops it and input waits for it; a busy Session is refused.
    member _.Compact(id: SessionId) =
        lock gate (fun () ->
            match requireOpen id with
            | Error message -> Error message
            | Ok _ when suspended.ContainsKey id || not (transition (HostState.tryBegin id)) ->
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
                                    let! _ =
                                        compact current (Context.applyMicrocompact (currentCutoff id) path) token.Token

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

                track id (Task.Run(fun () -> run () :> Task))
                Ok())

    member _.Rewind(id: SessionId, head: MessageId option) =
        lock gate (fun () ->
            requireOpen id
            |> Result.bind (fun _ ->
                if isStepping id || suspended.ContainsKey id then
                    Error "Stop the Session before rewinding it."
                else
                    let branch, detached = store.RewindInputs(id, head)
                    let kept = branch |> List.map fst |> Set.ofList

                    let cutoff =
                        branch |> List.fold (fun cutoff (_, sequence) -> max cutoff sequence) 0L

                    let abandonedChildren =
                        store.DirectChildren id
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
                        |> List.collect (fun child -> child :: store.Descendants child.id)
                        |> List.filter (fun child -> not child.closed)
                        |> List.map _.id

                    store.CloseSessions(closed, rewind = (id, head, detached))
                    clearContext id
                    state <- HostState.resetSessionMetrics id state
                    config.onSessionCleared id
                    clearClosed closed

                    let stops =
                        store.UnfinishedTasks id
                        |> List.filter (fun task -> not (task.turn |> Option.exists kept.Contains))
                        |> List.map (fun task -> prepareStopTask task false)

                    Ok(closed, stops)))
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
                    [| for KeyValue(id, turn) in suspended do
                           if store.UnfinishedTasks id |> List.exists (_.state >> TaskState.isWaiting) |> not then
                               turn.settled.Task :> Task |]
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
            finally
                shutdown.Dispose()
                slots.Dispose()
