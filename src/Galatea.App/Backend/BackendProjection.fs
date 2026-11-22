namespace Galatea.App.Backend

open System
open System.Text
open Galatea.Protocol
open Galatea.Agent
open Galatea.App
open Galatea.App.Common
open Galatea.App.Common.ResultWorkflow

/// One Session as storage shows it to a client: the full active chain with sequences, its tasks, and positions.
/// `historyPosition` is the latest sequence of any of its messages. `pathPosition` is the latest sequence that
/// left the active chain through a rewind, so it changes whenever a rewind abandons messages.
type internal SessionView =
    { session: Session
      chain: StoredMessage list
      tasks: TaskRecord list
      historyPosition: int64
      pathPosition: int64 }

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
        /// The allow rules for a call in the reviewed Session and working directory.
        suggest: SessionId * string -> string -> string -> string list option
        estimateContext: Session -> Message list -> int64 option
        contextWindow: int64
    }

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

    /// The view of a Session from its message log and tasks.
    let ofLog (session: Session) (log: StoredMessage list) (tasks: TaskRecord list) =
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
          historyPosition = log |> List.fold (fun latest stored -> max latest stored.sequence) 0L
          pathPosition =
            log
            |> List.filter (fun stored -> not stored.queued && not (onChain.Contains stored.message.id))
            |> List.fold (fun latest stored -> max latest stored.sequence) 0L }

    /// The streaming turn of a model request that follows `head`. Assistant turns and summaries
    /// keep this identity in history, so their streamed text and their stored record share one item.
    let turnAfter (session: SessionId) (head: MessageId option) =
        match head with
        | Some(MessageId id) -> id
        | None -> "start-" + sessionText session

    /// A tool call's client identity: its assistant message and provider call ID.
    let callKey (assistant: MessageId) (callId: string) = messageText assistant + "/" + callId

    let textOf parts =
        parts
        |> List.choose (function
            | Part.Text text -> Some text
            | Part.Saved(_, preview) -> Some preview
            | Part.Image _ -> None)
        |> String.concat ""

    let private historyPart (fileLength: FileRef -> int64 option) (part: Part) =
        match part with
        | Part.Text text ->
            let text, cut = capped partTextBytes text

            HistoryPart.Text text, cut
        | Part.Saved(FileRef file as reference, preview) ->
            let preview, cut = capped partTextBytes preview
            HistoryPart.Saved(file, preview, fileLength reference), cut
        | Part.Image(FileRef file as reference, media) -> HistoryPart.Image(file, media, fileLength reference), false

    let private projectParts fileLength parts =
        let projected, cuts =
            parts
            |> List.truncate maximumParts
            |> List.map (historyPart fileLength)
            |> List.unzip

        projected, parts.Length <= maximumParts && not (List.exists id cuts)

    let private outcomeText =
        function
        | Outcome.Returned parts -> textOf parts
        | Outcome.Failed text -> text
        | Outcome.Denied text -> "Denied: " + text
        | Outcome.Cancelled -> "Cancelled before it started."
        | Outcome.Unknown text -> "Result unknown: " + text

    let private summary (context: ProjectionContext) name arguments (outcome: Outcome option) =
        { action = name
          subject =
            context.subject name arguments
            |> Option.map (fun text -> fst (capped 512L (text.ReplaceLineEndings " ")))
          outcome =
            outcome
            |> Option.map (fun value ->
                let line = (outcomeText value).ReplaceLineEndings " "
                fst (capped 512L line)) }

    let private outcomeRecord (outcome: Outcome) : OutcomeRecord =
        let kind =
            match outcome with
            | Outcome.Returned _ -> OutcomeKind.Returned
            | Outcome.Failed _ -> OutcomeKind.Failed
            | Outcome.Denied _ -> OutcomeKind.Denied
            | Outcome.Cancelled -> OutcomeKind.Cancelled
            | Outcome.Unknown _ -> OutcomeKind.Unknown

        let text, cut = capped partTextBytes (outcomeText outcome)

        { kind = kind
          text = text
          complete = not cut }

    let private inputSource =
        function
        | Source.User -> InputSource.User
        | Source.Agent(SessionId id) -> InputSource.Agent id
        | Source.Task(TaskId id) -> InputSource.Task id
        | Source.Harness name -> InputSource.Harness name

    /// A stored message as the protocol carries it, with text members cut at the record text limits.
    let messageRecord (context: ProjectionContext) fileLength (stored: StoredMessage) =
        let message = stored.message

        let partsPreview parts =
            let projected, complete = projectParts fileLength parts

            { parts = projected
              part_count = parts.Length
              complete = complete }

        let textPreview text =
            let value, cut = capped itemTextBytes text
            { text = value; complete = not cut }

        let body =
            match message.body with
            | MessageBody.Input(source, parts) ->
                MessageContent.Input(inputSource source, partsPreview parts, stored.queued)
            | MessageBody.Assistant turn ->
                let content = partsPreview turn.parts

                let reasoning =
                    turn.reasoning
                    |> Option.filter (String.IsNullOrWhiteSpace >> not)
                    |> Option.map (capped itemTextBytes)

                let calls =
                    turn.calls
                    |> List.map (fun call ->
                        let arguments, cut = capped argumentBytes call.arguments

                        { id = call.id
                          name = call.name
                          arguments = arguments
                          arguments_complete = not cut
                          subject =
                            context.subject call.name call.arguments
                            |> Option.map (fun text -> fst (capped 512L (text.ReplaceLineEndings " "))) })

                let complete =
                    content.complete
                    && not (Option.exists snd reasoning)
                    && List.forall _.arguments_complete calls

                MessageContent.Assistant({ content with complete = complete }, reasoning |> Option.map fst, calls)
            | MessageBody.Result(callId, reply) ->
                let projected =
                    match reply with
                    | TaskReply.Finished outcome -> ToolReply.Finished(outcomeRecord outcome)
                    | TaskReply.Started(id, _) -> ToolReply.Started(taskText id)

                MessageContent.Result(callId, projected)
            | MessageBody.Summary text -> MessageContent.Summary(textPreview text)
            | MessageBody.Notice text -> MessageContent.Notice(textPreview text)

        { session = sessionText message.session
          id = messageText message.id
          parent = message.parent |> Option.map messageText
          sequence = stored.sequence
          body = body }

    /// A task as the protocol carries it, with its host-derived display summary.
    let taskRecord (context: ProjectionContext) (task: TaskRecord) : TaskSnapshot =
        let state, outcome =
            match task.state with
            | TaskState.Pending -> TaskRunState.Pending, None
            | TaskState.WaitingForPermission _
            | TaskState.WaitingForAnswer -> TaskRunState.Waiting, None
            | TaskState.Running -> TaskRunState.Running, None
            | TaskState.Done outcome -> TaskRunState.Done(outcomeRecord outcome), Some outcome

        { session = sessionText task.session
          id = taskText task.id
          call_id = task.callId
          name = task.name
          arguments = fst (capped argumentBytes task.arguments)
          state = state
          started_at_ms = task.startedAt |> Option.map _.ToUnixTimeMilliseconds()
          summary = summary context task.name task.arguments outcome }

    /// The identity a permission prompt names: the call's key, as the client derives it from records.
    let questionId (_: SessionView) (task: TaskRecord) =
        task.turn
        |> Option.map (fun turn -> callKey turn task.callId)
        |> Option.defaultValue ("task/" + taskText task.id)

    let private question context (view: SessionView) (task: TaskRecord) : QuestionSnapshot option =
        match task.state with
        | TaskState.WaitingForAnswer ->
            Loop.askUser task.arguments
            |> Result.toOption
            |> Option.map (fun (text, options) ->
                { id = questionId view task
                  text = text
                  options = options })
        | TaskState.WaitingForPermission directory ->
            let arguments, _ = capped 24_576L task.arguments

            let rules = context.suggest (task.session, directory) task.name task.arguments

            let text =
                "Authorize "
                + task.name
                + "?\nWorking directory: "
                + directory
                + "\n"
                + arguments
                + (match rules with
                   | Some rules -> "\n\nAlways allow adds: " + String.concat ", " rules
                   | None -> "")

            Some
                { id = questionId view task
                  text = fst (capped (int64 ClientLimits.maxQuestionUtf8Bytes) text)
                  options = [ denyAnswer; approveAnswer ] @ (if rules.IsSome then [ alwaysAnswer ] else []) }
        | _ -> None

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
    let private estimate (context: ProjectionContext) (view: SessionView) =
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

        context.estimateContext view.session path

    let binding (settings: Settings) : BindingSnapshot =
        { model = settings.model
          reasoning_effort = settings.effort
          workdir = settings.directory
          tools = Set.toList settings.tools
          permission_mode = PermissionModes.ofCore settings.mode }

    let snapshot
        context
        (selector: string option)
        (state: SessionState)
        stepping
        (owner: string option)
        (view: SessionView)
        : SessionSnapshot =
        let session = view.session

        { instance = context.instance
          session = sessionText session.id
          selector = selector |> Option.defaultValue (sessionText session.id)
          title = session.title
          preview = preview view
          parent = session.parent |> Option.map sessionText
          root = sessionText session.root
          head = session.head |> Option.map messageText
          state = runState state
          stepping = stepping
          question = view.tasks |> List.tryPick (question context view)
          binding = binding session.settings
          budget_limit = session.budget
          tokens_charged = Usage.spent session.spent
          owner_host = owner
          context =
            { estimated_tokens = estimate context view
              window_tokens = context.contextWindow } }

    /// How a listing presents a Session: its activity text and priority (0 needs attention, 1 runs, 2 rests).
    let activity (state: SessionState) (view: SessionView) =
        match state with
        | SessionState.WaitingForUser _ ->
            let names =
                view.tasks
                |> List.filter (fun task -> TaskState.isWaiting task.state)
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

    let private fits (page: ConversationPage) =
        (HostJson.serializeToUtf8Bytes page).Length <= ClientLimits.maxReplyUtf8Bytes

    let private searchable (stored: StoredMessage) =
        match stored.message.body with
        | MessageBody.Input(_, parts) -> [ textOf parts ]
        | MessageBody.Assistant turn ->
            textOf turn.parts :: (turn.reasoning |> Option.toList)
            @ (turn.calls |> List.collect (fun call -> [ call.name; call.arguments ]))
        | MessageBody.Result(_, TaskReply.Finished outcome) -> [ outcomeText outcome ]
        | MessageBody.Result _ -> []
        | MessageBody.Summary text
        | MessageBody.Notice text -> [ text ]

    /// The assistant turn on the chain that issued `callId` before `index`.
    let private issuer (chain: StoredMessage array) index callId =
        chain[.. index - 1]
        |> Array.tryFindBack (fun stored ->
            match stored.message.body with
            | MessageBody.Assistant turn -> turn.calls |> List.exists (fun call -> call.id = callId)
            | _ -> false)

    /// A page of chain messages in `(after, snapshot]`, oldest first, with the tasks they refer to.
    /// A search matches message text and keeps each matching result's issuing turn.
    let page context fileLength (view: SessionView) (query: ConversationQuery) : Result<ConversationPage, string> =
        result {
            let! cursor = query.cursor |> traverseOption decodeCursor

            let snapshot =
                cursor |> Option.map _.snapshot |> Option.defaultValue view.historyPosition

            do! check (snapshot <= view.historyPosition) "History upper boundary is outside the Session history."

            do!
                check
                    (snapshot >= view.pathPosition)
                    "Conversation path changed; refresh the Session before reading history."

            do! check (query.query |> Option.forall (fun text -> text.Length <= 256)) "Conversation search is too long."

            let chain =
                view.chain
                |> List.filter (fun stored ->
                    stored.sequence <= snapshot
                    && (query.after |> Option.forall (fun after -> stored.sequence > after)))
                |> Array.ofList

            let textMatch (stored: StoredMessage) =
                match query.query with
                | None -> true
                | Some text ->
                    searchable stored
                    |> List.exists (fun value -> value.Contains(text, StringComparison.OrdinalIgnoreCase))

            let selected =
                chain
                |> Array.mapi (fun index stored ->
                    if textMatch stored then
                        match stored.message.body with
                        | MessageBody.Result(callId, _) when query.query.IsSome ->
                            (issuer chain index callId |> Option.toList) @ [ stored ]
                        | _ -> [ stored ]
                    else
                        [])
                |> List.concat
                |> List.distinctBy _.message.id
                |> Array.ofList

            let ending =
                match cursor, query.around with
                | Some cursor, _ -> min cursor.before selected.Length
                | None, Some around ->
                    match
                        selected
                        |> Array.tryFindIndex (fun stored -> messageText stored.message.id = around.value)
                    with
                    | Some index -> min selected.Length (index + 1 + query.pageSize / 2)
                    | None -> selected.Length
                | None, None -> selected.Length

            let tasksOf (messages: StoredMessage list) =
                let calls =
                    messages
                    |> List.collect (fun stored ->
                        match stored.message.body with
                        | MessageBody.Assistant turn -> turn.calls |> List.map _.id
                        | _ -> [])
                    |> Set.ofList

                let started =
                    messages
                    |> List.choose (fun stored ->
                        match stored.message.body with
                        | MessageBody.Result(_, TaskReply.Started(id, _)) -> Some id
                        | _ -> None)
                    |> Set.ofList

                view.tasks
                |> List.filter (fun task -> started.Contains task.id || calls.Contains task.callId)
                |> List.map (taskRecord context)

            let rec build size =
                let start = max 0 (ending - size)
                let messages = selected[start .. ending - 1] |> List.ofArray

                let candidate =
                    { snapshot = Some snapshot
                      messages = messages |> List.map (messageRecord context fileLength)
                      tasks = tasksOf messages
                      cursor =
                        if start > 0 then
                            Some(encodeCursor { snapshot = snapshot; before = start })
                        else
                            None }

                let candidateFits = fits candidate

                if candidateFits || size <= 1 then
                    candidate, candidateFits
                else
                    build (size / 2)

            let built, builtFits = build query.pageSize
            do! check builtFits "Conversation record cannot fit within the notification limit."
            return built
        }

    /// The stored message a record names, and the call within it when the record is a call key.
    let private locate (view: SessionView) (record: RecordId) =
        let messageId, callId =
            match record.value.Split('/', 2) with
            | [| assistant; call |] -> assistant, Some call
            | _ -> record.value, None

        view.chain
        |> List.tryFind (fun stored -> messageText stored.message.id = messageId)
        |> Option.map (fun stored -> stored, callId)
        |> ofOption "Conversation record is unavailable."

    /// The outcome of a call on the chain, from its result or from the task the result started.
    let private callOutcome (view: SessionView) (assistant: StoredMessage) (callId: string) =
        view.chain
        |> List.skipWhile (fun stored -> stored.message.id <> assistant.message.id)
        |> List.tryPick (fun stored ->
            match stored.message.body with
            | MessageBody.Result(reply, TaskReply.Finished outcome) when reply = callId -> Some outcome
            | MessageBody.Result(reply, TaskReply.Started(task, _)) when reply = callId ->
                view.tasks
                |> List.tryPick (fun record ->
                    match record.state with
                    | TaskState.Done outcome when record.id = task -> Some outcome
                    | _ -> None)
            | _ -> None)

    /// The full text behind one record field, before any record cap.
    let fieldText (view: SessionView) (record: RecordId) (field: RecordField) =
        result {
            let! stored, callId = locate view record

            match field, callId, stored.message.body with
            | RecordField.Arguments, Some callId, MessageBody.Assistant turn ->
                match turn.calls |> List.tryFind (fun call -> call.id = callId) with
                | Some call -> return FieldText.Inline call.arguments
                | None -> return! Error "Conversation record is unavailable."
            | RecordField.Text, Some callId, MessageBody.Assistant _ ->
                match callOutcome view stored callId with
                | Some outcome -> return FieldText.Inline(outcomeText outcome)
                | None -> return! Error "This call has no result yet."
            | RecordField.Reasoning, None, MessageBody.Assistant turn ->
                return FieldText.Inline(defaultArg turn.reasoning "")
            | RecordField.Text, None, MessageBody.Assistant turn -> return FieldText.Inline(textOf turn.parts)
            | RecordField.Text, None, MessageBody.Input(_, parts) -> return FieldText.Inline(textOf parts)
            | RecordField.Text, None, MessageBody.Summary text ->
                return FieldText.Inline(compactionPrefix + string<int64> stored.sequence + ".\n\n" + text)
            | RecordField.Text, None, MessageBody.Notice text -> return FieldText.Inline text
            | RecordField.Part index, None, _ ->
                match messageParts stored.message |> List.tryItem index with
                | Some(Part.Text text) -> return FieldText.Inline text
                | Some(Part.Saved(reference, _)) -> return FieldText.Stored reference
                | Some(Part.Image _) -> return! Error "This field contains non-text media."
                | None -> return! Error "Part index is invalid."
            | _ -> return! Error "This field has no retained text."
        }

    /// A UTF-8 byte range of text that starts and ends on character boundaries.
    let slice record field (text: string) (offset: int64) (maximum: int) : Result<RecordTextSlice, string> =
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
                { record = record
                  field = field
                  range_start = offset
                  range_end = int64 ending
                  total_bytes = total
                  complete = int64 ending = total
                  text = Encoding.UTF8.GetString(bytes, start, ending - start) }
        }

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
                        |> String.concat "\n" }
            | _ -> None)
        |> ofOption "The input is not on the active conversation path."
