namespace Galatea.App

open System
open System.Text
open Galatea.Protocol
open Galatea.Agent
open ResultWorkflow

/// One Session as storage shows it to a client: the full active chain with sequences, its tasks, and positions.
/// `historyPosition` is the latest sequence of any of its messages. `pathPosition` is the latest sequence that
/// left the active chain through a rewind, so it changes whenever a rewind abandons messages.
type internal SessionView =
    {
        session: Session
        chain: StoredMessage list
        tasks: TaskRecord list
        /// Sizes of the stored files the chain refers to.
        files: Map<FileRef, int64>
        historyPosition: int64
        pathPosition: int64
    }

/// Where the full text of an item field lives.
[<RequireQualifiedAccess>]
type internal FieldText =
    | Inline of string
    | Stored of FileRef

/// Backend facts the projection reads.
type internal ProjectionContext =
    {
        instance: string
        /// What a call acts on, for summaries: a path or command extracted by its tool.
        subject: string -> string -> string option
        /// The allow rules an "always allow" answer would save for a call, by Session, tool, and arguments.
        suggest: Session -> string -> string -> string list option
        contextWindow: int64
    }

/// Pure mapping from core storage to protocol values.
/// Short display text for a tool call's arguments.
/// The wire names of the core permission modes.
module internal PermissionModes =
    let ofCore =
        function
        | PermissionMode.Default -> SessionPermissionMode.Default
        | PermissionMode.AcceptEdits -> SessionPermissionMode.AcceptEdits
        | PermissionMode.Plan -> SessionPermissionMode.Plan
        | PermissionMode.Auto -> SessionPermissionMode.Auto
        | PermissionMode.Bypass -> SessionPermissionMode.Bypass

    let toCore =
        function
        | SessionPermissionMode.Default -> PermissionMode.Default
        | SessionPermissionMode.AcceptEdits -> PermissionMode.AcceptEdits
        | SessionPermissionMode.Plan -> PermissionMode.Plan
        | SessionPermissionMode.Auto -> PermissionMode.Auto
        | SessionPermissionMode.Bypass -> PermissionMode.Bypass

module internal CallArguments =
    /// The command or path exactly as the call wrote it, when its arguments name one.
    let displaySubject (arguments: string) =
        try
            use document = System.Text.Json.JsonDocument.Parse arguments

            match document.RootElement.ValueKind with
            | System.Text.Json.JsonValueKind.Object ->
                [ "command"; "path"; "file_path"; "url"; "pattern"; "prompt" ]
                |> List.tryPick (fun name ->
                    match document.RootElement.TryGetProperty name with
                    | true, value when value.ValueKind = System.Text.Json.JsonValueKind.String ->
                        value.GetString() |> Option.ofObj
                    | _ -> None)
            | _ -> None
        // Arguments are model output; text that is not JSON simply has no subject.
        with :? System.Text.Json.JsonException ->
            None

module internal BackendProjection =
    /// The text a compaction boundary starts with; the terminal client recognizes summaries by it.
    let compactionPrefix = "Conversation summary through position "

    let approveAnswer = "Approve once"
    let denyAnswer = "Deny"
    let alwaysAnswer = "Always allow"

    let sessionText (SessionId id) = id
    let messageText (MessageId id) = id
    let taskText (TaskId id) = id

    let private itemTextBytes = 16_384L
    let private partTextBytes = 4_096L
    let private argumentBytes = 4_096L
    let private maximumParts = 32

    let private capped (maximum: int64) (text: string) =
        let prefix = UnicodeText.prefixUtf8Bytes maximum text
        prefix, prefix.Length <> text.Length

    let private messageParts (message: Message) =
        match message.body with
        | MessageBody.Input(_, parts) -> parts
        | MessageBody.Assistant turn -> turn.parts
        | _ -> []

    /// Files the parts of a message refer to.
    let fileRefs (message: Message) =
        messageParts message
        |> List.choose (function
            | Part.Image(file, _)
            | Part.Saved(file, _) -> Some file
            | Part.Text _ -> None)

    /// The view of a Session from its message log, its tasks, and the sizes of its stored files.
    let ofLog (session: Session) (log: StoredMessage list) (tasks: TaskRecord list) (files: Map<FileRef, int64>) =
        let byId =
            log
            |> List.filter (fun stored -> not stored.queued)
            |> List.map (fun stored -> stored.message.id, stored)
            |> Map.ofList

        let rec walk current seen acc =
            match current |> Option.bind (fun id -> Map.tryFind id byId) with
            | Some stored when not (Set.contains stored.message.id seen) ->
                walk stored.message.parent (Set.add stored.message.id seen) (stored :: acc)
            | _ -> acc

        let attached = walk session.head Set.empty []
        let onChain = attached |> List.map _.message.id |> Set.ofList

        // Accepted input waiting for the next step boundary follows the chain, so clients show it at once.
        let queued = log |> List.filter _.queued

        { session = session
          chain = attached @ queued
          tasks = tasks
          files = files
          historyPosition = log |> List.fold (fun latest stored -> max latest stored.sequence) 0L
          pathPosition =
            log
            |> List.filter (fun stored -> not stored.queued && not (onChain.Contains stored.message.id))
            |> List.fold (fun latest stored -> max latest stored.sequence) 0L }

    /// The streaming turn of a model request that follows `head`. Assistant turns and summaries
    /// keep this identity in history, so their streamed text and their stored record share one item.
    let turnAfter (session: SessionId) (head: MessageId option) =
        match head with
        | Some(MessageId id) -> "turn-" + id
        | None -> "turn-start-" + sessionText session

    let private turnOf (message: Message) =
        turnAfter message.session message.parent

    /// A tool call's client identity: its assistant message and provider call ID.
    let callKey (assistant: MessageId) (callId: string) = messageText assistant + "/" + callId

    let textOf parts =
        parts
        |> List.choose (function
            | Part.Text text -> Some text
            | Part.Saved(_, preview) -> Some preview
            | Part.Image _ -> None)
        |> String.concat ""

    let private historyPart (files: Map<FileRef, int64>) (part: Part) : HistoryPart =
        match part with
        | Part.Text text ->
            { kind = ContentPartKind.Text
              text = Some(fst (capped partTextBytes text))
              digest = None
              media_type = None
              byte_length = None
              preview = None }
        | Part.Saved(FileRef file as reference, preview) ->
            { kind = ContentPartKind.Reference
              text = None
              digest = Some file
              media_type = Some "text/plain; charset=utf-8"
              byte_length = files.TryFind reference
              preview = Some(fst (capped partTextBytes preview)) }
        | Part.Image(FileRef file as reference, media) ->
            { kind = ContentPartKind.Media
              text = None
              digest = Some file
              media_type = Some media
              byte_length = files.TryFind reference
              preview = None }

    let private outcomeText =
        function
        | Outcome.Returned parts -> textOf parts
        | Outcome.Failed text -> text
        | Outcome.Denied text -> "Denied: " + text
        | Outcome.Cancelled -> "Cancelled before it started."
        | Outcome.Unknown text -> "Result unknown: " + text

    let private outcomeState =
        function
        | Outcome.Returned _ -> ItemState.Returned
        | Outcome.Failed _ -> ItemState.Failed
        | Outcome.Denied _ -> ItemState.Refused
        | Outcome.Cancelled -> ItemState.Interrupted
        | Outcome.Unknown _ -> ItemState.Unknown

    let private awaitingUser =
        { reviewer = "user"
          status = "awaiting_user"
          rationale = "" }

    let private summary (context: ProjectionContext) name arguments (outcome: Outcome option) =
        { action = name
          subject =
            context.subject name arguments
            |> Option.map (fun text -> fst (capped 512L (text.ReplaceLineEndings " ")))
          outcome =
            outcome
            |> Option.map (fun value ->
                let line = (outcomeText value).ReplaceLineEndings " "
                fst (capped 512L line))
          detail = None }

    /// How a call stands: settled with an outcome, or still a task in a live state.
    [<RequireQualifiedAccess>]
    type private CallStatus =
        | Settled of Outcome
        | Live of TaskState

    let private callStatus (task: TaskRecord option) (reply: TaskReply option) =
        match reply, task with
        | Some(TaskReply.Finished outcome), _ -> CallStatus.Settled outcome
        | _, Some { state = TaskState.Done outcome } -> CallStatus.Settled outcome
        | _, Some task -> CallStatus.Live task.state
        | _, None -> CallStatus.Live TaskState.Pending

    /// One tool call on the chain with the messages and task that settle it.
    type private ChainCall =
        { assistant: StoredMessage
          call: ToolCall
          reply: (StoredMessage * TaskReply) option
          task: TaskRecord option
          notification: StoredMessage option }

    let private chainCalls (view: SessionView) =
        let chain = Array.ofList view.chain

        let tasksById = view.tasks |> List.map (fun task -> task.id, task) |> Map.ofList

        [ for index in 0 .. chain.Length - 1 do
              match chain[index].message.body with
              | MessageBody.Assistant turn ->
                  // Replies follow their turn before the next assistant turn.
                  let following =
                      chain
                      |> Array.skip (index + 1)
                      |> Array.takeWhile (fun stored ->
                          match stored.message.body with
                          | MessageBody.Assistant _ -> false
                          | _ -> true)

                  for call in turn.calls do
                      let reply =
                          following
                          |> Array.tryPick (fun stored ->
                              match stored.message.body with
                              | MessageBody.Result(callId, reply) when callId = call.id -> Some(stored, reply)
                              | _ -> None)

                      let task =
                          match reply with
                          | Some(_, TaskReply.Started(id, _)) -> Map.tryFind id tasksById
                          | Some(_, TaskReply.Finished _) -> None
                          | None ->
                              // Still deciding: the newest task created for this call.
                              view.tasks |> List.tryFindBack (fun task -> task.callId = call.id)

                      let notification =
                          task
                          |> Option.bind (fun task ->
                              chain
                              |> Array.skip (index + 1)
                              |> Array.tryFind (fun stored ->
                                  match stored.message.body with
                                  | MessageBody.Input(Source.Task id, _) -> id = task.id
                                  | _ -> false))

                      yield
                          { assistant = chain[index]
                            call = call
                            reply = reply
                            task = task
                            notification = notification }
              | _ -> () ]

    let private baseItem session (stored: StoredMessage) id kind label (text: string option) =
        let text, truncated =
            match text with
            | Some value ->
                let prefix, cut = capped itemTextBytes value
                Some prefix, cut
            | None -> None, false

        { id = id
          record = Some(RecordId.create (messageText stored.message.id))
          session = sessionText session
          sequence = stored.sequence
          recorded_at_ms = stored.message.at.ToUnixTimeMilliseconds()
          kind = kind
          label = label
          tool = None
          text = text
          state = None
          call = None
          turn = None
          source = None
          parts = []
          part_count = 0
          arguments = None
          summary = None
          metadata = None
          availability =
            if truncated then
                ContentAvailability.Chunked
            else
                ContentAvailability.Exact }

    let private withParts (view: SessionView) parts (item: HistoryItem) =
        let projected =
            parts |> List.truncate maximumParts |> List.map (historyPart view.files)

        let shortened =
            projected
            |> List.exists (fun part -> part.kind = ContentPartKind.Text && part.text.IsSome)
            && (parts
                |> List.exists (function
                    | Part.Text text -> int64 (Encoding.UTF8.GetByteCount text) > partTextBytes
                    | _ -> false))

        { item with
            parts = projected
            part_count = parts.Length
            availability =
                if shortened || parts.Length > maximumParts then
                    ContentAvailability.Chunked
                else
                    item.availability }

    let private toolItem context (view: SessionView) (entry: ChainCall) =
        let session = view.session.id
        let key = callKey entry.assistant.message.id entry.call.id
        let status = callStatus entry.task (entry.reply |> Option.map snd)

        let sequence =
            [ Some entry.assistant.sequence
              entry.reply |> Option.map (fst >> _.sequence)
              entry.notification |> Option.map _.sequence ]
            |> List.choose id
            |> List.max

        let state, text, outcome =
            match status with
            | CallStatus.Settled outcome -> outcomeState outcome, Some(outcomeText outcome), Some outcome
            | CallStatus.Live TaskState.Waiting -> ItemState.Blocked, None, None
            | CallStatus.Live TaskState.Running -> ItemState.Running, None, None
            | CallStatus.Live _ -> ItemState.Admitted, None, None

        let arguments, argumentsCut = capped argumentBytes entry.call.arguments

        let item =
            baseItem session entry.assistant ("call:" + key) ItemKind.Tool entry.call.name text

        { item with
            record = Some(RecordId.create key)
            sequence = sequence
            tool = Some entry.call.name
            state = Some state
            call = Some key
            turn = Some(turnOf entry.assistant.message)
            arguments = Some arguments
            summary = Some(summary context entry.call.name entry.call.arguments outcome)
            metadata =
                if state = ItemState.Blocked then
                    Some
                        { ItemMetadata.empty with
                            approval = Some awaitingUser }
                else
                    None
            availability =
                if argumentsCut then
                    ContentAvailability.Chunked
                else
                    item.availability }

    /// Every client item of the active chain, oldest first. Results and task notifications fold into
    /// the item of the call they settle.
    let items context (view: SessionView) =
        let session = view.session.id
        let calls = chainCalls view

        let callsByAssistant =
            calls |> List.groupBy (fun entry -> entry.assistant.message.id) |> Map.ofList

        [ for stored in view.chain do
              let message = stored.message
              let inputId = "input:" + messageText message.id

              match message.body with
              | MessageBody.Input(Source.User, parts) ->
                  yield
                      { baseItem session stored inputId ItemKind.User "You" (Some(textOf parts)) with
                          source = Some "user"
                          state = Some ItemState.Included
                          metadata =
                              Some
                                  { ItemMetadata.empty with
                                      starts_turn = Some true } }
                      |> withParts view parts
              | MessageBody.Input(Source.Agent(SessionId agent), parts) ->
                  yield
                      { baseItem session stored inputId ItemKind.Message "Agent message" (Some(textOf parts)) with
                          source = Some("agent:" + agent) }
                      |> withParts view parts
              | MessageBody.Input(Source.Task _, _) -> ()
              | MessageBody.Input(Source.Harness name, parts) ->
                  yield
                      { baseItem session stored inputId ItemKind.Context name (Some(textOf parts)) with
                          source = Some("harness:" + name)
                          metadata =
                              if name = "user-shell" then
                                  Some
                                      { ItemMetadata.empty with
                                          shell =
                                              Some
                                                  { ShellCapture.empty with
                                                      captured = Some true } }
                              else
                                  None }
                      |> withParts view parts
              | MessageBody.Assistant turn ->
                  let turnId = turnOf message

                  match turn.reasoning with
                  | Some reasoning when not (String.IsNullOrWhiteSpace reasoning) ->
                      yield
                          { baseItem
                                session
                                stored
                                ("stream:" + turnId + ":reasoning")
                                ItemKind.Reasoning
                                "Reasoning"
                                (Some reasoning) with
                              state = Some ItemState.Complete
                              call = Some turnId
                              turn = Some turnId }
                  | _ -> ()

                  let text = textOf turn.parts

                  if not (String.IsNullOrEmpty text) then
                      yield
                          { baseItem session stored ("stream:" + turnId) ItemKind.Assistant "Assistant" (Some text) with
                              state = Some ItemState.Complete
                              call = Some turnId
                              turn = Some turnId }
                          |> withParts view turn.parts

                  for entry in callsByAssistant |> Map.tryFind message.id |> Option.defaultValue [] do
                      yield toolItem context view entry
              | MessageBody.Result _ -> ()
              | MessageBody.Summary text ->
                  yield
                      { baseItem
                            session
                            stored
                            ("stream:" + turnOf message)
                            ItemKind.Summary
                            "Summary"
                            (Some(compactionPrefix + string<int64> stored.sequence + ".\n\n" + text)) with
                          source = Some "harness:compaction"
                          state = Some ItemState.Complete }
              | MessageBody.Notice text ->
                  yield
                      { baseItem session stored inputId ItemKind.Notice "Notice" (Some text) with
                          source = Some "harness:notice"
                          state = Some ItemState.Complete } ]

    let private callState =
        function
        | TaskState.Pending -> CallRunState.Admitted
        | TaskState.Waiting -> CallRunState.Blocked
        | TaskState.Running -> CallRunState.Running
        | TaskState.Done _ -> CallRunState.Settled

    /// The chain assistant turn that issued a task's call, newest first.
    let private issuingTurn (view: SessionView) (task: TaskRecord) =
        view.chain
        |> List.tryFindBack (fun stored ->
            match stored.message.body with
            | MessageBody.Assistant turn -> turn.calls |> List.exists (fun call -> call.id = task.callId)
            | _ -> false)

    let call context (view: SessionView) (task: TaskRecord) : CallSnapshot =
        let issuing = issuingTurn view task

        let key =
            issuing
            |> Option.map (fun stored -> callKey stored.message.id task.callId)
            |> Option.defaultValue ("task/" + taskText task.id)

        let result, problem, outcome =
            match task.state with
            | TaskState.Done(Outcome.Returned _ as outcome) ->
                Some(fst (capped partTextBytes (outcomeText outcome))), None, Some outcome
            | TaskState.Done outcome -> None, Some(fst (capped partTextBytes (outcomeText outcome))), Some outcome
            | _ -> None, None, None

        { session = sessionText task.session
          call = key
          target = CallTargetView.Tool task.name
          state = callState task.state
          sequence =
            issuing
            |> Option.map _.sequence
            |> Option.defaultValue view.historyPosition
            |> min view.historyPosition
          arguments = Some(fst (capped argumentBytes task.arguments))
          result = result
          problem = problem
          summary = Some(summary context task.name task.arguments outcome)
          approval =
            if task.state = TaskState.Waiting then
                Some awaitingUser
            else
                None }

    /// The model request of a streaming turn, as the terminal client tracks it.
    let modelCall session turn sequence (state: CallRunState) (problem: string option) : CallSnapshot =
        { session = sessionText session
          call = turn
          target = CallTargetView.Model
          state = state
          sequence = sequence
          arguments = None
          result = None
          problem = problem
          summary = None
          approval = None }

    let private question context (view: SessionView) (task: TaskRecord) : QuestionSnapshot =
        let snapshot = call context view task

        match Loop.askUser task.arguments with
        | Ok(text, options) when task.name = "ask_user" ->
            { id = snapshot.call
              text = text
              options = options }
        | _ ->
            let arguments, _ = capped 24_576L task.arguments

            let rules = context.suggest view.session task.name task.arguments

            { id = snapshot.call
              text =
                "Authorize "
                + task.name
                + "?\n"
                + arguments
                + (match rules with
                   | Some rules -> "\n\nAlways allow adds: " + String.concat ", " rules
                   | None -> "")
              options = [ denyAnswer; approveAnswer ] @ (if rules.IsSome then [ alwaysAnswer ] else []) }

    let runState =
        function
        | SessionState.Idle -> SessionRunState.Idle
        | SessionState.Running -> SessionRunState.Running
        | SessionState.WaitingForUser _ -> SessionRunState.Waiting
        | SessionState.Closed -> SessionRunState.Closed

    let private preview (view: SessionView) =
        view.chain
        |> List.tryPick (fun stored ->
            match stored.message.body with
            | MessageBody.Input(Source.User, parts) -> Some(textOf parts)
            | _ -> None)
        |> Option.map (fun text -> fst (capped 256L (text.ReplaceLineEndings " ")))
        |> Option.defaultValue ""

    /// The context the next request would carry, estimated from the active path.
    let private estimate (view: SessionView) =
        let path =
            view.chain
            |> List.map _.message
            |> List.rev
            |> List.fold
                (fun (acc, stopped) message ->
                    if stopped then
                        acc, true
                    else
                        match message.body with
                        | MessageBody.Summary _ -> message :: acc, true
                        | _ -> message :: acc, false)
                ([], false)
            |> fst

        Context.estimate (Context.build view.session.settings "" [] path)

    let snapshot
        context
        (selector: string option)
        revision
        (state: SessionState)
        (owner: string option)
        (view: SessionView)
        : SessionSnapshot =
        let session = view.session
        let (SessionId root) = session.root

        let active =
            view.tasks
            |> List.filter (fun task ->
                match task.state with
                | TaskState.Done _ -> false
                | _ -> true)

        let waiting = active |> List.filter (fun task -> task.state = TaskState.Waiting)
        let spent = Usage.spent session.spent

        { instance = context.instance
          revision = revision
          session = sessionText session.id
          selector = selector |> Option.defaultValue (sessionText session.id)
          title = session.title
          preview = preview view
          parent = session.parent |> Option.map sessionText
          state = runState state
          question = waiting |> List.tryHead |> Option.map (question context view)
          binding =
            { model = session.settings.model
              reasoning_effort = session.settings.effort
              workdir = session.settings.directory
              tools = Set.toList session.settings.tools
              permission_mode = PermissionModes.ofCore session.settings.mode }
          budget_owner = root
          budget_limit = session.budget
          balance = session.budget |> Option.map (fun budget -> max 0L (budget - spent))
          history_position = view.historyPosition
          path_position = view.pathPosition
          active_calls = active |> List.map (call context view)
          tokens_charged = spent
          blocked_calls = waiting |> List.map (call context view >> _.call)
          running_calls =
            active
            |> List.filter (fun task -> task.state = TaskState.Running)
            |> List.length
          owner_host = owner
          context =
            { estimated_tokens = Some(estimate view)
              window_tokens = context.contextWindow } }

    /// How a listing presents a Session: its activity text and priority (0 needs attention, 1 runs, 2 rests).
    let activity (state: SessionState) (view: SessionView) =
        match state with
        | SessionState.WaitingForUser _ ->
            let names =
                view.tasks
                |> List.filter (fun task -> task.state = TaskState.Waiting)
                |> List.map _.name
                |> List.distinct
                |> String.concat ", "

            "waiting for approval: " + names, 0L
        | SessionState.Running -> "running", 1L
        | SessionState.Idle -> "idle", 2L
        | SessionState.Closed -> "closed", 2L

    let lastActivity (view: SessionView) =
        view.chain
        |> List.tryLast
        |> Option.map _.message.at.ToUnixTimeMilliseconds()
        |> Option.defaultValue 0L

    type private PageCursor = { snapshot: int64; before: int }

    let private encodeCursor (cursor: PageCursor) =
        string<int64> cursor.snapshot + ":" + string<int> cursor.before

    let private decodeCursor (text: string) =
        match text.Split ':' with
        | [| snapshot; before |] ->
            match Int64.TryParse snapshot, Int32.TryParse before with
            | (true, snapshot), (true, before) when snapshot >= 0L && before >= 0 ->
                Ok { snapshot = snapshot; before = before }
            | _ -> Error "Conversation cursor is invalid."
        | _ -> Error "Conversation cursor is invalid."

    let private fits (page: HistoryPage) =
        (HostJson.serializeToUtf8Bytes page).Length <= ClientLimits.maxReplyUtf8Bytes

    /// A page of chain items in `(after, snapshot]`, newest last. The cursor continues toward older items.
    let page context (view: SessionView) (query: ConversationQuery) : Result<HistoryPage, string> =
        result {
            let! cursor = query.cursor |> traverseOption decodeCursor

            let snapshot =
                cursor
                |> Option.map _.snapshot
                |> Option.orElse query.through
                |> Option.defaultValue view.historyPosition

            do!
                check
                    (snapshot <= view.historyPosition
                     && (query.through |> Option.forall ((=) snapshot)))
                    "History upper boundary is outside the Session history."

            do!
                check
                    (snapshot >= view.pathPosition)
                    "Conversation path changed; refresh the Session before reading history."

            do! check (query.query |> Option.forall (fun text -> text.Length <= 256)) "Conversation search is too long."

            let matches (item: HistoryItem) =
                item.sequence <= snapshot
                && (query.after |> Option.forall (fun after -> item.sequence > after))
                && (query.record |> Option.forall (fun record -> item.record = Some record))
                && (query.query
                    |> Option.forall (fun text ->
                        [ Some item.label; item.text; item.arguments ]
                        |> List.choose id
                        |> List.exists (fun value -> value.Contains(text, StringComparison.OrdinalIgnoreCase))))

            let eligible = items context view |> List.filter matches |> Array.ofList

            let ending =
                match cursor, query.around with
                | Some cursor, _ -> min cursor.before eligible.Length
                | None, Some around ->
                    match eligible |> Array.tryFindIndex (fun item -> item.record = Some around) with
                    | Some index -> min eligible.Length (index + 1 + query.pageSize / 2)
                    | None -> eligible.Length
                | None, None -> eligible.Length

            let rec build size =
                let start = max 0 (ending - size)

                let candidate =
                    { snapshot = Some snapshot
                      entries = eligible[start .. ending - 1] |> List.ofArray
                      cursor =
                        if start > 0 then
                            Some(encodeCursor { snapshot = snapshot; before = start })
                        else
                            None }

                if fits candidate || size <= 1 then
                    candidate
                else
                    build (size / 2)

            let built = build query.pageSize
            do! check (fits built) "Conversation record cannot fit within the notification limit."
            return built
        }

    let private uncappedItem context (view: SessionView) (entry: string option) (record: RecordId) =
        items context view
        |> List.tryFind (fun item ->
            match entry with
            | Some id -> item.id = id
            | None -> item.record = Some record)

    /// The full text behind one item field, before any display cap.
    let fieldText context (view: SessionView) (record: RecordId) (entry: string option) (field: RecordField) =
        result {
            let! item =
                uncappedItem context view entry record
                |> ofOption "Conversation record is unavailable."

            let message =
                view.chain
                |> List.tryFind (fun stored -> Some(RecordId.create (messageText stored.message.id)) = item.record)

            let call =
                chainCalls view
                |> List.tryFind (fun entry -> "call:" + callKey entry.assistant.message.id entry.call.id = item.id)

            match field, call, message with
            | RecordField.Arguments, Some entry, _ -> return FieldText.Inline entry.call.arguments
            | RecordField.Text, Some entry, _ ->
                match callStatus entry.task (entry.reply |> Option.map snd) with
                | CallStatus.Settled outcome -> return FieldText.Inline(outcomeText outcome)
                | CallStatus.Live _ -> return! Error "This call has no result yet."
            | RecordField.Text, None, Some stored ->
                match stored.message.body with
                | MessageBody.Assistant turn when item.kind = ItemKind.Reasoning ->
                    return FieldText.Inline(defaultArg turn.reasoning "")
                | MessageBody.Assistant turn -> return FieldText.Inline(textOf turn.parts)
                | MessageBody.Input(_, parts) -> return FieldText.Inline(textOf parts)
                | MessageBody.Summary text ->
                    return FieldText.Inline(compactionPrefix + string<int64> stored.sequence + ".\n\n" + text)
                | MessageBody.Notice text -> return FieldText.Inline text
                | MessageBody.Result _ -> return! Error "This field has no retained text."
            | RecordField.Part index, None, Some stored ->
                match messageParts stored.message |> List.tryItem index with
                | Some(Part.Text text) -> return FieldText.Inline text
                | Some(Part.Saved(reference, _)) -> return FieldText.Stored reference
                | Some(Part.Image _) -> return! Error "This field contains non-text media; open its content separately."
                | None -> return! Error "Part index is invalid."
            | _ -> return! Error "This field has no retained text."
        }

    /// The entry identity a record read answers with.
    let entryOf context (view: SessionView) (record: RecordId) (entry: string option) =
        uncappedItem context view entry record
        |> Option.map _.id
        |> ofOption "Conversation record is unavailable."

    /// A UTF-8 byte range of text that starts and ends on character boundaries.
    let slice entry field (text: string) (offset: int64) (maximum: int) : Result<RecordTextSlice, string> =
        result {
            do! check (offset >= 0L && maximum >= 1 && maximum <= 16_384) "Record text bounds are invalid."
            let bytes = Encoding.UTF8.GetBytes text
            let total = int64 bytes.Length
            do! check (offset <= total) "Record text offset exceeds its length."
            let start = int offset

            let isContinuation index =
                index < bytes.Length && bytes[index] &&& 0xC0uy = 0x80uy

            do! check (not (isContinuation start)) "Record text offset is not on a character boundary."
            let mutable ending = min bytes.Length (start + maximum)

            while ending > start && isContinuation ending do
                ending <- ending - 1

            if ending = start && start < bytes.Length then
                // One character wider than the window still makes progress.
                ending <- start + 1

                while isContinuation ending do
                    ending <- ending + 1

            return
                { entry = entry
                  field = field
                  range_start = offset
                  range_end = int64 ending
                  total_bytes = total
                  complete = int64 ending = total
                  text = Encoding.UTF8.GetString(bytes, start, ending - start) }
        }

    /// A content reply for bytes read from a stored Session file of `length` bytes at `offset`.
    let content (reference: string) (media: string) (offset: int64) (bytes: byte array) (length: int64) =
        let ending = offset + bytes.LongLength

        { ContentSlice.digest = reference
          media_type = media
          byte_length = length
          range_start = offset
          range_end = ending
          complete = ending = length
          text =
            try
                Some(UTF8Encoding(false, true).GetString bytes)
            with :? DecoderFallbackException ->
                None
          base64 = Convert.ToBase64String bytes }

    /// The media type of a stored image the chain refers to.
    let mediaOf (view: SessionView) (reference: string) =
        view.chain
        |> List.tryPick (fun stored ->
            messageParts stored.message
            |> List.tryPick (function
                | Part.Image(FileRef file, media) when file = reference -> Some media
                | _ -> None))
        |> Option.defaultValue "application/octet-stream"

    /// The text of a user input on the active chain, for restoring it to the composer.
    let inputDraft (view: SessionView) (record: RecordId) =
        view.chain
        |> List.tryPick (fun stored ->
            match stored.message.body with
            | MessageBody.Input(Source.User, parts) when messageText stored.message.id = record.value ->
                Some
                    { input = record.value
                      text =
                        parts
                        |> List.choose (function
                            | Part.Text value -> Some value
                            | _ -> None)
                        |> String.concat "\n"
                      references = [] }
            | _ -> None)
        |> ofOption "The input is not on the active conversation path."
