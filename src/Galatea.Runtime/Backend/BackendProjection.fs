namespace Galatea.App.Backend

open System
open System.Buffers.Text
open System.Globalization
open System.Text
open System.Text.Json
open Galatea.Protocol
open Galatea.Agent
open Galatea.App
open Galatea.App.Common
open Galatea.App.Common.ResultWorkflow
open Galatea.App.Tools

/// The full active chain with sequences and tasks, for operations such as forking.
type internal SessionView =
    {
        session: Session
        chain: StoredMessage list
        tasks: TaskRecord list
    }

/// Where the full text of an item field lives.
[<RequireQualifiedAccess>]
type internal FieldText =
    | Inline of string
    | Stored of FileRef
    | Parts of FieldText list

/// Backend facts the projection reads.
[<NoEquality; NoComparison>]
type internal ProjectionContext =
    {
        instance: string
        group: GroupId option
        worktree: WorktreeRecord option
        /// What a call acts on, for summaries: a path or command extracted by its tool.
        subject: string -> string -> string option
        inlineToolFacts: StoredMessage -> string -> TaskFacts option
        toolKind: string -> ToolKind option
        /// The allow rules for a call in the reviewed Session and working directory.
        suggest: Session * string option -> string -> string -> string list option
        providerName: Settings -> string option
        contextWindow: Session -> int64
    }

module internal CallArguments =
    /// The target exactly as the call wrote it, when its arguments name one.
    let displaySubject (arguments: string) =
        try
            use document = JsonDocument.Parse arguments

            match document.RootElement.ValueKind with
            | JsonValueKind.Object ->
                [
                    "command"
                    "path"
                    "file_path"
                    "url"
                    "pattern"
                    "prompt"
                    "query"
                    "skill"
                    "name"
                    "title"
                    "role"
                    "selector"
                    "session"
                    "group_id"
                ]
                |> List.tryPick (fun name ->
                    match document.RootElement.TryGetProperty name with
                    | true, value when value.ValueKind = JsonValueKind.String ->
                        value.GetString()
                        |> Option.ofObj
                        |> Option.filter (String.IsNullOrWhiteSpace >> not)
                    | _ -> None)
            | _ -> None
        // Arguments are model output; text that is not JSON simply has no subject.
        with :? JsonException ->
            None

module internal BackendProjection =
    /// Display text that introduces a compaction summary.
    let compactionPrefix = "Conversation summary through position "

    let approveAnswer = QuestionSnapshot.approveAnswer
    let denyAnswer = QuestionSnapshot.denyAnswer
    let alwaysAnswer = QuestionSnapshot.alwaysAnswer

    let sessionText (SessionId id) = id
    let messageText (MessageId id) = id
    let taskText (TaskId id) = id

    let groupWorkspace =
        function
        | Workspace.None -> GroupWorkspace.None
        | Workspace.Dir(_, WorkspaceAccess.ReadOnly) -> GroupWorkspace.DirRo
        | Workspace.Dir(_, WorkspaceAccess.ReadWrite) -> GroupWorkspace.DirRw
        | Workspace.Worktree(_, WorkspaceAccess.ReadOnly) -> GroupWorkspace.DirRo
        | Workspace.Worktree(_, WorkspaceAccess.ReadWrite) -> GroupWorkspace.Worktree

    let spend (usage: Usage) : ContextSpendSnapshot =
        {
            input = usage.input
            output = usage.output
            cache_read = usage.cacheRead
            cache_write = usage.cacheWrite
        }

    let cacheAudit (summary: CacheAuditSummary) : CacheAuditSnapshot =
        {
            recorded_turns = summary.recordedTurns
            comparable_pairs = summary.comparablePairs
            latest_hit_rate = summary.latestHitRate
            overall_hit_rate = summary.overallHitRate
            total_usage = spend summary.totalUsage
            estimated_prior_input_shortfall = summary.estimatedShortfall
            notable_shortfalls = summary.notableShortfalls
        }

    let contextBreakdown (value: ContextBreakdown) : ContextBreakdownSnapshot =
        {
            context_window = value.contextWindow
            reserved_output = value.reservedOutput
            usable_window = value.usableWindow
            estimated_input = value.estimatedInput
            anchored_to_reported = value.anchoredToReported
            system_instructions_tokens = value.systemInstructionsTokens
            builtin_tools_tokens = value.builtinToolsTokens
            mcp_tools_tokens = value.mcpToolsTokens
            user_tokens = value.userTokens
            assistant_tokens = value.assistantTokens
            tool_results_tokens = value.toolResultsTokens
            summary_and_notices_tokens = value.summaryAndNoticesTokens
            microcompacted_results = value.microcompactedResults
            image_parts = value.imageParts
            cache_audit =
                if value.cacheAudit.totalUsage = Usage.zero then
                    None
                else
                    Some(cacheAudit value.cacheAudit)
            spent = spend value.spent
            top_consumers =
                value.topConsumers
                |> List.map (fun consumer ->
                    {
                        kind = consumer.kind
                        label = UnicodeText.prefixUtf8Bytes 256L consumer.label
                        estimated_tokens = consumer.estimatedTokens
                    })
        }

    let private itemTextBytes = 16_384L
    let private partTextBytes = ClientLimits.recordPartPreviewUtf8Bytes
    let private argumentBytes = 4_096L
    let private maximumParts = BackendContent.maximumAttachments + 1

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
        // Accepted input waiting for the next step boundary follows the chain, so clients show it at once.
        let queued = log |> List.filter _.queued

        {
            session = session
            chain = attached @ queued
            tasks = tasks
        }

    /// A tool call's client identity: its assistant message and provider call ID.
    let callKey (assistant: MessageId) (callId: string) = messageText assistant + "/" + callId

    let textOf = Part.displayText

    let private historyPart (fileLength: FileRef -> int64 option) (part: Part) =
        match part with
        | Part.TodoList items -> HistoryPart.Text(TodoItem.confirmation items), false
        | Part.Diff(text, None)
        | Part.Text text ->
            let text, cut = capped partTextBytes text

            HistoryPart.Text text, cut
        | Part.Diff(preview, Some(FileRef file as reference))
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

    let private outcomeDiff =
        function
        | Outcome.Returned parts ->
            parts
            |> List.tryPick (function
                | Part.Diff(preview, saved) -> Some(preview, saved)
                | _ -> None)
        | _ -> None

    let private outcomeText =
        function
        | Outcome.Returned parts -> textOf parts
        | Outcome.Failed text -> text
        | Outcome.Denied text -> "Denied: " + text
        | Outcome.Cancelled -> "Cancelled before it started."
        | Outcome.Unknown text -> "Result unknown: " + text

    let private todoSnapshot (item: TodoItem) : TodoItemSnapshot =
        {
            title = item.title
            status =
                match item.status with
                | Galatea.Agent.TodoStatus.Pending -> Galatea.Protocol.TodoStatus.Pending
                | Galatea.Agent.TodoStatus.InProgress -> Galatea.Protocol.TodoStatus.InProgress
                | Galatea.Agent.TodoStatus.Done -> Galatea.Protocol.TodoStatus.Done
                | Galatea.Agent.TodoStatus.Skipped -> Galatea.Protocol.TodoStatus.Skipped
                | Galatea.Agent.TodoStatus.Failed -> Galatea.Protocol.TodoStatus.Failed
        }

    let private todoSummary =
        function
        | Outcome.Returned [ Part.TodoList [] ] -> Some "Cleared"
        | Outcome.Returned [ Part.TodoList items ] ->
            let _, counts, title = List.map todoSnapshot items |> TodoItemSnapshot.summary

            Some(
                counts
                + (title |> Option.map (fun title -> " · " + title) |> Option.defaultValue "")
            )
        | _ -> None

    let private subject (context: ProjectionContext) name arguments =
        context.subject name arguments
        |> Option.map (fun text -> fst (capped 512L (text.ReplaceLineEndings " ")))

    let private returnedSummary complete (text: string) =
        let body = text.Trim()

        let shortLine (value: string) =
            value.Length <= 80 && not (value.Contains('\n') || value.Contains('\r'))

        let count size unit =
            let plural = if size = 1 then "" else "s"
            $"%d{size} %s{unit}%s{plural}"

        let textSummary () =
            let mutable lines = 0
            let mutable lastEmpty = false

            for line in text.AsSpan().EnumerateLines() do
                lines <- lines + 1
                lastEmpty <- line.IsEmpty

            let lines = if lastEmpty then lines - 1 else lines

            if lines > 1 then
                count lines "line"
            elif complete && shortLine body && body[0] <> '{' && body[0] <> '[' then
                body
            else
                count text.Length "char"

        if body = "" then
            None
        else
            let summary =
                if body[0] = '{' || body[0] = '[' then
                    try
                        use document = JsonDocument.Parse body
                        let root = document.RootElement

                        if root.ValueKind = JsonValueKind.Array then
                            count (root.GetArrayLength()) "item"
                        else
                            [ "message"; "status" ]
                            |> List.tryPick (fun name ->
                                match root.TryGetProperty name with
                                | true, value ->
                                    let scalar =
                                        match value.ValueKind with
                                        | JsonValueKind.String -> (value.GetString() |> nonNull).Trim()
                                        | JsonValueKind.Number
                                        | JsonValueKind.True
                                        | JsonValueKind.False -> value.GetRawText()
                                        | _ -> ""

                                    if scalar <> "" && shortLine scalar then
                                        Some scalar
                                    else
                                        None
                                | _ -> None)
                            |> Option.defaultWith (fun () -> count (root.GetPropertyCount()) "field")
                    with :? JsonException ->
                        if complete then textSummary ()
                        elif body[0] = '{' then "JSON object"
                        else "JSON array"
                else
                    textSummary ()

            Some(summary + (if complete then "" else " (partial)"))

    let private failureSummary (reason: string) =
        let text = reason.AsSpan().TrimStart()

        if text.IsEmpty then
            None
        else
            // Preserve StringReader's CR/LF boundaries for embedded Unicode separators.
            let ending = text.IndexOfAny('\r', '\n')
            let line = if ending < 0 then text else text.Slice(0, ending)
            Some(fst (capped 512L (line.TrimEnd().ToString())))

    let private outcomeRecord facts (outcome: Outcome) : OutcomeRecord =
        let kind =
            match outcome with
            | Outcome.Returned _ -> OutcomeKind.Returned
            | Outcome.Failed _ -> OutcomeKind.Failed
            | Outcome.Denied _ -> OutcomeKind.Denied
            | Outcome.Cancelled -> OutcomeKind.Cancelled
            | Outcome.Unknown _ -> OutcomeKind.Unknown

        let hasSaved =
            match outcome with
            | Outcome.Returned parts ->
                parts
                |> List.exists (function
                    | Part.Saved _ -> true
                    | _ -> false)
            | _ -> false

        let text, cut = capped partTextBytes (outcomeText outcome)
        let complete = not hasSaved && not cut

        let summary =
            match facts, outcome with
            | Some(TaskFacts.Shell(Some code, timedOut)), _ ->
                Some($"exit %d{code}" + (if timedOut then " · timed out" else ""))
            | Some(TaskFacts.Shell(None, true)), _ -> Some "timed out"
            | _, Outcome.Returned _ ->
                todoSummary outcome
                |> Option.orElseWith (fun () -> returnedSummary complete text)
            | _, (Outcome.Failed reason | Outcome.Denied reason | Outcome.Unknown reason) -> failureSummary reason
            | _, Outcome.Cancelled -> Some text

        {
            kind = kind
            text = text
            complete = complete
            summary = summary
            diff =
                outcomeDiff outcome
                |> Option.map (fun (preview, saved) ->
                    let text, cut = capped partTextBytes preview

                    {
                        text = text
                        complete = saved.IsNone && not cut
                    })
        }

    let private inputSource =
        function
        | Source.User -> InputSource.User
        | Source.Peer(PeerOrigin.Session(SessionId id)) -> InputSource.Peer(OriginKind.Session, id)
        | Source.Peer(PeerOrigin.Group(GroupId id)) -> InputSource.Peer(OriginKind.Group, id)
        | Source.Task(TaskId id) -> InputSource.Task id
        | Source.System name -> InputSource.System name

    /// A stored message as the protocol carries it, with text members cut at the record text limits.
    let messageRecord (context: ProjectionContext) fileLength (stored: StoredMessage) =
        let message = stored.message

        let partsPreview parts =
            let projected, complete = projectParts fileLength parts

            {
                parts = projected
                part_count = parts.Length
                complete = complete
            }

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
                    |> Option.map (capped ClientLimits.recordReasoningPreviewUtf8Bytes)

                let calls =
                    turn.calls
                    |> List.map (fun call ->
                        let arguments, cut = capped argumentBytes call.arguments

                        {
                            id = call.id
                            name = call.name
                            arguments = arguments
                            arguments_complete = not cut
                            subject = subject context call.name call.arguments
                        })

                MessageContent.Assistant(content, reasoning |> Option.map fst, calls)
            | MessageBody.Result(callId, reply) ->
                let projected =
                    match reply with
                    | TaskReply.Finished outcome ->
                        ToolReply.Finished(outcomeRecord (context.inlineToolFacts stored callId) outcome)
                    | TaskReply.Started(id, _) -> ToolReply.Started(taskText id)

                MessageContent.Result(callId, projected)
            | MessageBody.Summary text -> MessageContent.Summary(textPreview text)
            | MessageBody.Notice text -> MessageContent.Notice(textPreview text)

        {
            session = sessionText message.session
            id = messageText message.id
            parent = message.parent |> Option.map messageText
            sequence = stored.sequence
            body = body
        }

    /// A task as the protocol carries it, with its host-derived display summary.
    let taskRecord (context: ProjectionContext) (task: TaskRecord) : TaskSnapshot =
        let state, outcome =
            match task.state with
            | ((TaskState.Active ActiveTaskState.Pending) | (TaskState.Active ActiveTaskState.Approved)) ->
                TaskRunState.Pending, None
            | (TaskState.Active(ActiveTaskState.WaitingForPermission _))
            | (TaskState.Active ActiveTaskState.WaitingForAnswer) -> TaskRunState.Waiting, None
            | (TaskState.Active ActiveTaskState.Running) -> TaskRunState.Running, None
            | TaskState.Done outcome ->
                let outcome = outcomeRecord task.facts outcome
                TaskRunState.Done outcome, outcome.summary

        {
            session = sessionText task.session
            id = taskText task.id
            call_id = task.callId
            name = task.name
            arguments = fst (capped argumentBytes task.arguments)
            state = state
            facts =
                task.facts
                |> Option.map (function
                    | TaskFacts.Shell(code, timeout) -> TaskFactsSnapshot.Shell(code, timeout))
            started_at_ms = task.startedAt |> Option.map _.ToUnixTimeMilliseconds()
            summary =
                {
                    action = task.name
                    subject = subject context task.name task.arguments
                    outcome = outcome
                }
        }

    /// The identity a permission prompt names: the call's key, as the client derives it from records.
    let questionId (task: TaskRecord<_>) = callKey task.turn task.callId

    let private hostCommand (task: TaskRecord<_>) =
        if task.name <> "shell" then
            None
        else
            ToolJson.parseAnyObject task.arguments
            |> Result.toOption
            |> Option.bind (fun root ->
                match ToolJson.optionalBool root "unsandboxed" with
                | Ok(Some true) -> Some root
                | _ -> None)

    let private suggestedRules context (session: Session) (task: TaskRecord<_>) directory =
        if
            session.settings.mode = PermissionMode.Plan
            && context.toolKind task.name = Some ToolKind.External
        then
            None
        else
            context.suggest (session, directory) task.name task.arguments

    let persistableRules context session task directory =
        if (hostCommand task).IsSome then
            None
        else
            suggestedRules context session task directory

    let question context (session: Session) (task: ActiveTaskRecord) : QuestionSnapshot option =
        match task.state with
        | ActiveTaskState.WaitingForAnswer ->
            Loop.askUser task.arguments
            |> Result.toOption
            |> Option.map (fun (text, options) ->
                {
                    id = questionId task
                    kind = QuestionKind.Prompt
                    text = text
                    options = options
                })
        | ActiveTaskState.WaitingForPermission directory ->
            let text, rules =
                match hostCommand task with
                | Some root ->
                    let field name limit =
                        let value = ToolJson.requiredString root name |> Result.defaultValue "(missing)"
                        let prefix, truncated = capped limit value
                        if truncated then prefix + " […]" else prefix

                    let cwd, truncated = capped 4_096L (defaultArg directory "(none)")
                    let cwd = if truncated then cwd + " […]" else cwd

                    String.concat
                        "\n"
                        [
                            "UNSANDBOXED SHELL — run as the host user?"
                            "This command can access host files, Galatea data including credentials, host.sock, and the network."
                            "Working directory: " + cwd
                            "Command: " + field "command" 20_480L
                            "Justification: " + field "description" 7_168L
                        ],
                    None
                | None ->
                    let arguments, _ = capped 24_576L task.arguments
                    let rules = suggestedRules context session task directory

                    let text =
                        "Authorize "
                        + task.name
                        + "?\nWorking directory: "
                        + defaultArg directory "(none)"
                        + "\n"
                        + arguments
                        + (match rules with
                           | Some rules -> "\n\nAlways allow adds: " + String.concat ", " rules
                           | None -> "")

                    text, rules

            Some
                {
                    id = questionId task
                    kind = QuestionKind.Approval
                    text = fst (capped (int64 ClientLimits.maxQuestionUtf8Bytes) text)
                    options = [ denyAnswer; approveAnswer ] @ (if rules.IsSome then [ alwaysAnswer ] else [])
                }
        | _ -> None

    let runState =
        function
        | SessionState.Idle -> SessionRunState.Idle
        | SessionState.Running -> SessionRunState.Running
        | SessionState.WaitingForUser _ -> SessionRunState.Waiting
        | SessionState.Closed -> SessionRunState.Closed

    let previewText = Part.previewText

    let preview firstUserParts =
        firstUserParts
        |> Option.map (fun parts -> fst (capped 256L (previewText parts)))
        |> Option.defaultValue ""

    let binding provider (settings: Settings) : BindingSnapshot =
        {
            provider = provider
            model = settings.model
            reasoning_effort = settings.effort
            tools = Set.difference settings.tools Host.AutomaticToolNames |> Set.toList
            permission_mode = PermissionModes.ofCore settings.mode
        }

    let worktreeState =
        function
        | WorktreeState.Creating -> SnapshotWorktreeState.Creating
        | WorktreeState.Active -> SnapshotWorktreeState.Active
        | WorktreeState.Sealed -> SnapshotWorktreeState.Sealed
        | WorktreeState.ReclaimPending -> SnapshotWorktreeState.ReclaimPending
        | WorktreeState.Reclaimed -> SnapshotWorktreeState.Reclaimed

    let snapshotSummary
        instance
        group
        worktree
        window
        provider
        question
        (state: SessionState)
        stepping
        (summary: SessionSummaryRecord)
        : SessionDetail =
        let session = summary.session

        {
            revision = 0L
            instance = instance
            session = sessionText session.id
            group_id = group |> Option.map (fun (GroupId id) -> id)
            selector = session.selector |> Option.defaultValue (sessionText session.id)
            title =
                session.title
                |> Option.map (UnicodeText.prefixUtf8Bytes SessionDetail.maxTitleBytes)
            preview = preview summary.firstUserParts
            parent = session.parent |> Option.map sessionText
            root = sessionText session.root
            profile = session.settings.profile
            workspace =
                match session.settings.workspace with
                | Workspace.None -> WorkspaceSnapshot.None
                | Workspace.Dir(path, access) ->
                    WorkspaceSnapshot.Dir(
                        path,
                        if access = WorkspaceAccess.ReadOnly then
                            SnapshotAccess.ReadOnly
                        else
                            SnapshotAccess.ReadWrite
                    )
                | Workspace.Worktree(wt, access) ->
                    match (worktree: WorktreeRecord option) with
                    | None -> WorkspaceSnapshot.Dir(wt.path, SnapshotAccess.ReadOnly)
                    | Some record ->
                        WorkspaceSnapshot.Worktree(
                            wt.path,
                            wt.id,
                            wt.repoRoot,
                            wt.baseCommit,
                            worktreeState record.state,
                            record.diffSummary,
                            if access = WorkspaceAccess.ReadOnly then
                                SnapshotAccess.ReadOnly
                            else
                                SnapshotAccess.ReadWrite
                        )
            head = session.head |> Option.map messageText
            state = runState state
            stepping = stepping
            question = question
            todos =
                summary.todos
                |> Option.filter (List.isEmpty >> not)
                |> Option.map (List.map todoSnapshot)
            binding = binding provider session.settings
            budget_limit = session.budget
            tokens_charged = Usage.spent session.spent
            context =
                {
                    estimated_tokens = None
                    window_tokens = window
                }
        }

    let snapshot context (observation: SessionObservation) =
        let summary = observation.summary

        let state =
            SessionState.derive summary.session summary.unfinishedTasks observation.stepping

        let row =
            snapshotSummary
                context.instance
                context.group
                context.worktree
                (context.contextWindow summary.session)
                (context.providerName summary.session.settings)
                (summary.unfinishedTasks |> List.tryPick (question context summary.session))
                state
                observation.stepping
                summary

        { row with
            context =
                { row.context with
                    estimated_tokens = Some observation.estimatedTokens
                }
        }

    /// How a listing presents a Session: its activity text and priority (0 needs attention, 1 runs, 2 rests).
    let private activity state (tasks: ActiveTaskRecord list) =
        match state with
        | SessionRunState.Waiting ->
            let names =
                tasks
                |> List.filter (fun task -> ActiveTaskState.isWaiting task.state)
                |> List.map _.name
                |> List.distinct
                |> String.concat ", "

            "waiting for approval: " + names, 0L
        | SessionRunState.Running -> "running", 1L
        | SessionRunState.Idle -> "idle", 2L
        | SessionRunState.Closed -> "closed", 2L

    let listEntry (snapshot: SessionDetail) (summary: SessionSummaryRecord) =
        let activity, priority = activity snapshot.state summary.unfinishedTasks

        {
            snapshot = SessionSummary.ofDetail snapshot
            activity = UnicodeText.prefixUtf8Bytes (int64 SessionSummary.maxDisplayBytes) activity
            priority = priority
            last_activity = summary.lastActivityAt.ToUnixTimeMilliseconds()
        }

    type PageCursor =
        {
            session: SessionId
            position: ConversationPosition
            after: int64
            query: string option
        }

    let private cursorFields = JsonCodec.array JsonCodec.string

    let private encodeCursor tag (cursor: PageCursor) =
        let segment =
            match cursor.position.before.segment with
            | ConversationSegment.Attached -> "attached"
            | ConversationSegment.Queued -> "queued"

        let fields =
            [|
                sessionText cursor.session
                cursor.position.tip |> Option.map messageText |> Option.defaultValue ""
                string<int64> cursor.position.watermark
                messageText cursor.position.before.message
                segment
                match cursor.position.checkpoint with
                | Some anchor ->
                    (if anchor.segment = ConversationSegment.Queued then
                         "q"
                     else
                         "a")
                    + messageText anchor.message
                | None -> ""
                string<int64> cursor.after
                if cursor.position.afterOnTip then "attached" else ""
                cursor.query |> Option.map (fun text -> "1" + text) |> Option.defaultValue "0"
            |]

        let payload = JsonCodec.encodeToBytes cursorFields fields

        Base64Url.EncodeToString(payload.AsSpan())
        + "."
        + Base64Url.EncodeToString((tag payload: byte array).AsSpan())

    let decodeCursor tag (text: string) =
        let invalid = Error(ProblemCode.InvalidRequest, "Conversation cursor is invalid.")

        try
            let separator = text.IndexOf('.')

            if text.Length > 4096 || separator < 1 || separator = text.Length - 1 then
                invalid
            else
                let raw = Base64Url.DecodeFromChars(text.AsSpan(0, separator))
                let signature = Base64Url.DecodeFromChars(text.AsSpan(separator + 1))
                let expected: byte array = tag raw

                // An issued anchor already belonged to the frozen tip. After a restart SQLite proves membership again.
                let issued =
                    Security.Cryptography.CryptographicOperations.FixedTimeEquals(expected.AsSpan(), signature.AsSpan())

                match JsonCodec.decodeBytes 4096 cursorFields (ReadOnlyMemory raw) with
                | Ok [| session; tip; watermark; before; segment; checkpoint; after; afterOnTip; filter |] when
                    signature.Length = expected.Length
                    && not (String.IsNullOrWhiteSpace session)
                    && not (String.IsNullOrWhiteSpace before)
                    && (checkpoint = ""
                        || (checkpoint.Length > 1 && (checkpoint[0] = 'q' || checkpoint[0] = 'a')))
                    && (afterOnTip = "" || afterOnTip = "attached")
                    && not (String.IsNullOrEmpty filter)
                    ->
                    let segment =
                        match segment with
                        | "attached" -> Some ConversationSegment.Attached
                        | "queued" -> Some ConversationSegment.Queued
                        | _ -> None

                    match
                        Int64.TryParse(watermark, CultureInfo.InvariantCulture),
                        Int64.TryParse(after, CultureInfo.InvariantCulture),
                        segment
                    with
                    | (true, watermark), (true, after), Some segment when
                        after >= 0L && watermark > after && (filter = "0" || filter[0] = '1')
                        ->
                        Ok(
                            {
                                session = SessionId session
                                position =
                                    {
                                        tip = if tip = "" then None else Some(MessageId tip)
                                        watermark = watermark
                                        afterOnTip = afterOnTip = "attached"
                                        checkpoint =
                                            if checkpoint = "" then
                                                None
                                            else
                                                Some
                                                    {
                                                        message = MessageId(checkpoint.Substring 1)
                                                        segment =
                                                            if checkpoint[0] = 'q' then
                                                                ConversationSegment.Queued
                                                            else
                                                                ConversationSegment.Attached
                                                    }
                                        before =
                                            {
                                                message = MessageId before
                                                segment = segment
                                            }
                                    }
                                after = after
                                query = if filter = "0" then None else Some(filter.Substring 1)
                            },
                            issued
                        )
                    | _ -> invalid
                | _ -> invalid
        with :? FormatException ->
            invalid

    let private fits (page: ConversationPage) =
        (JsonCodec.encodeToBytes ProtocolCodecs.conversationPage page).Length
        <= ClientLimits.maxReplyUtf8Bytes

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

    let matchesSearch (text: string) (stored: StoredMessage) =
        searchable stored
        |> List.exists (fun value -> value.Contains(text, StringComparison.OrdinalIgnoreCase))

    let projectPage tag context fileLength session (query: ConversationQuery) (window: ConversationWindow) fetchTasks =
        let after = defaultArg query.after 0L

        let rec build size =
            let rows = window.newestFirst |> List.truncate size |> List.rev
            let messages = List.map fst rows

            let boundary =
                if window.newestFirst.Length > size then
                    let oldest, checkpoint = List.head rows
                    Some(StoreMessages.pageAnchor oldest, checkpoint)
                else
                    window.continuation

            let next =
                boundary
                |> Option.map (fun (anchor, checkpoint) ->
                    encodeCursor
                        tag
                        {
                            session = session
                            position =
                                {
                                    tip = window.tip
                                    checkpoint = checkpoint
                                    afterOnTip = window.afterOnTip
                                    watermark = window.watermark
                                    before = anchor
                                }
                            after = after
                            query = query.query
                        })

            let page =
                {
                    snapshot = Some window.watermark
                    messages = messages |> List.map (messageRecord context fileLength)
                    tasks = fetchTasks messages |> List.map (taskRecord context)
                    cursor = next
                }

            if fits page then
                Ok page
            elif size <= 1 then
                Error(ProblemCode.TooLarge, "Conversation record cannot fit within the notification limit.")
            else
                build (size / 2)

        build query.pageSize

    let historyCursorTag () =
        let key = Security.Cryptography.RandomNumberGenerator.GetBytes 32
        fun (payload: byte array) -> Security.Cryptography.HMACSHA256.HashData(key, payload)

    let readPage tag (store: Store) context fileLength session (query: ConversationQuery) =
        result {
            let! decoded = query.cursor |> traverseOption (decodeCursor tag)
            let cursor = decoded |> Option.map fst
            let after = defaultArg query.after 0L

            let validScope cursor =
                cursor.session = session && cursor.after = after && cursor.query = query.query

            do!
                check
                    (query.pageSize >= 1 && query.pageSize <= 32)
                    (ProblemCode.InvalidRequest, "Conversation page size is invalid.")

            do!
                check
                    (query.query |> Option.forall (fun text -> text.Length <= 256))
                    (ProblemCode.InvalidRequest, "Conversation search is too long.")

            do!
                check
                    (cursor |> Option.forall validScope)
                    (ProblemCode.Refused, "Conversation path changed; refresh the Session before reading history.")

            return!
                store.ReadConversation(
                    session,
                    after,
                    cursor |> Option.map _.position,
                    query.around |> Option.map (fun record -> MessageId record.value),
                    query.pageSize,
                    query.query |> Option.map matchesSearch,
                    (fun window tasks inlineToolFacts ->
                        projectPage
                            tag
                            { context with
                                inlineToolFacts = inlineToolFacts
                            }
                            fileLength
                            session
                            query
                            window
                            tasks),
                    issuedCursor = (decoded |> Option.exists snd)
                )
                |> Result.mapError (fun reason -> ProblemCode.Refused, reason)
                |> Result.bind id
        }

    let recordKey (record: RecordId) =
        match record.value.Split('/', 2) with
        | [| assistant; call |] -> MessageId assistant, Some call
        | _ -> MessageId record.value, None

    /// The full text behind one record field, before any record cap.
    let fieldText storedRecord callId field =
        result {
            let! stored, outcome = storedRecord |> ofOption "Conversation record is unavailable."

            match field, callId, stored.message.body with
            | RecordField.Arguments, Some callId, MessageBody.Assistant turn ->
                match turn.calls |> List.tryFind (fun call -> call.id = callId) with
                | Some call -> return FieldText.Inline call.arguments
                | None -> return! Error "Conversation record is unavailable."
            | RecordField.Text, Some _, MessageBody.Assistant _ ->
                match outcome with
                | Some(Outcome.Returned parts) ->
                    return
                        FieldText.Parts(
                            parts
                            |> List.choose (function
                                | Part.Text text -> Some(FieldText.Inline text)
                                | Part.TodoList items -> Some(FieldText.Inline(TodoItem.confirmation items))
                                | Part.Saved(reference, _) -> Some(FieldText.Stored reference)
                                | Part.Image _
                                | Part.Diff _ -> None)
                        )
                | Some outcome -> return FieldText.Inline(outcomeText outcome)
                | None -> return! Error "This call has no result yet."
            | RecordField.Diff, Some _, MessageBody.Assistant _ ->
                match outcome |> Option.bind outcomeDiff with
                | Some(_, Some reference) -> return FieldText.Stored reference
                | Some(preview, None) -> return FieldText.Inline preview
                | None -> return! Error "This call has no retained diff."
            | RecordField.Reasoning, None, MessageBody.Assistant turn ->
                return FieldText.Inline(defaultArg turn.reasoning "")
            | RecordField.Text, None, MessageBody.Assistant turn -> return FieldText.Inline(textOf turn.parts)
            | RecordField.Text, None, MessageBody.Input(_, parts) -> return FieldText.Inline(textOf parts)
            | RecordField.Text, None, MessageBody.Summary text ->
                return FieldText.Inline(compactionPrefix + string<int64> stored.sequence + ".\n\n" + text)
            | RecordField.Text, None, MessageBody.Notice text -> return FieldText.Inline text
            | RecordField.Part index, None, _ ->
                match messageParts stored.message |> List.tryItem index.value with
                | Some(Part.Text text) -> return FieldText.Inline text
                | Some(Part.TodoList items) -> return FieldText.Inline(TodoItem.confirmation items)
                | Some(Part.Saved(reference, _)) -> return FieldText.Stored reference
                | Some(Part.Diff(text, None)) -> return FieldText.Inline text
                | Some(Part.Diff(_, Some reference)) -> return FieldText.Stored reference
                | Some(Part.Image _) -> return! Error "This field contains non-text media."
                | None -> return! Error "Part index is invalid."
            | _ -> return! Error "This field has no retained text."
        }

    let validTextRange offset maximum =
        check (HistoryRange.valid offset maximum) "Record text bounds are invalid."

    let sliceWindow
        record
        field
        offset
        maximum
        total
        (bytes: byte array)
        start
        count
        : Result<RecordTextSlice, string> =
        result {
            let limit = start + count

            let isContinuation index =
                index < limit && bytes[index] &&& 0xC0uy = 0x80uy

            do! check (not (isContinuation start)) "Record text offset is not on a character boundary."
            let mutable ending = start + min count maximum

            while ending > start && isContinuation ending do
                ending <- ending - 1

            let next = offset + int64 (ending - start)

            let! text =
                try
                    Ok(Utf8.decodeSpan (ReadOnlySpan(bytes, start, ending - start)))
                with :? DecoderFallbackException ->
                    Error "Saved content is not valid UTF-8."

            return
                {
                    record = record
                    field = field
                    range_start = offset
                    range_end = next
                    total_bytes = total
                    complete = next = total
                    text = text
                }
        }

    /// A UTF-8 byte range of text that starts and ends on character boundaries.
    let slice record field (text: string) (offset: int64) (maximum: int) =
        result {
            do! validTextRange offset maximum
            let bytes = Encoding.UTF8.GetBytes text
            let total = int64 bytes.Length
            do! check (offset <= total) "Record text offset exceeds its length."
            let start = int offset
            return! sliceWindow record field offset maximum total bytes start (bytes.Length - start)
        }

    /// The text of a user input on the active chain, for restoring it to the composer.
    let inputDraft (storedRecord: (StoredMessage * Outcome option) option) (record: RecordId) =
        storedRecord
        |> Option.bind (fun (stored, _) ->
            match stored.message.body with
            | MessageBody.Input(Source.User, parts) ->
                Some
                    {
                        input = record.value
                        text =
                            parts
                            |> List.choose (function
                                | Part.Text value -> Some value
                                | _ -> None)
                            |> String.concat "\n"
                    }
            | _ -> None)
        |> ofOption "The input is not on the active conversation path."
