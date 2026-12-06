module internal Galatea.Protocol.ProtocolCodecs

open Galatea.App.Common

module J = JsonCodec

open ProtocolFields

let private displayText = J.utf8String SessionSummary.maxDisplayBytes

let handleName = J.string |> J.stringPattern Galatea.GroupHandle.pattern

let nonnegative = J.int64Range 0L System.Int64.MaxValue |> J.refine
let positive = J.int64Range 1L System.Int64.MaxValue |> J.refine

let toolNames =
    J.arrayLength 0 ClientLimits.maxToolNames identity
    |> J.refine
    |> J.imap Array.toList List.toArray
    |> J.uniqueList

let recordIdentity = J.string |> J.stringPattern @"\S"
let recordId = recordIdentity |> J.tryMap RecordId.tryCreate _.value

let recordField =
    let text, writeText = J.record () |> J.case "text" (fun () -> RecordField.Text)

    let reasoning, writeReasoning =
        J.record () |> J.case "reasoning" (fun () -> RecordField.Reasoning)

    let arguments, writeArguments =
        J.record () |> J.case "arguments" (fun () -> RecordField.Arguments)

    let diff, writeDiff = J.record () |> J.case "diff" (fun () -> RecordField.Diff)

    let part, writePart =
        J.record id
        |> J.req
            "index"
            (J.intRange 0 System.Int32.MaxValue
             |> J.refine
             |> J.tryMap PartIndex.tryCreate _.value)
            id
        |> J.case "part" RecordField.Part

    J.tagged "kind" [ text; reasoning; arguments; diff; part ] (function
        | RecordField.Text -> writeText ()
        | RecordField.Reasoning -> writeReasoning ()
        | RecordField.Arguments -> writeArguments ()
        | RecordField.Diff -> writeDiff ()
        | RecordField.Part index -> writePart index)
    |> J.named "RecordField"

let providerKind =
    ProviderKind.values
    |> List.map (fun value -> value, value.key)
    |> J.enumerationWithError "must be a known model dialect."

let availableModel = AvailableModel.codec

let effortChange =
    let keep, writeKeep = J.record () |> J.case "keep" (fun () -> Change.Keep)
    let clear, writeClear = J.record () |> J.case "clear" (fun () -> Change.Clear)

    let set, writeSet =
        J.record id |> J.req "value" identity id |> J.case "set" Change.Set

    J.tagged "action" [ keep; clear; set ] (function
        | Change.Keep -> writeKeep ()
        | Change.Clear -> writeClear ()
        | Change.Set value -> writeSet value)

let sessionRunState =
    [
        SessionRunState.Idle
        SessionRunState.Running
        SessionRunState.Waiting
        SessionRunState.Closed
    ]
    |> List.map (fun value -> value, value.key)
    |> J.enumeration

let sessionPermissionMode =
    [
        SessionPermissionMode.Auto
        SessionPermissionMode.Ask
        SessionPermissionMode.Plan
        SessionPermissionMode.Bypass
    ]
    |> List.map (fun value -> value, value.key)
    |> J.enumeration

let hostTaskState =
    [
        HostTaskState.Pending
        HostTaskState.Running
        HostTaskState.WaitingForPermission
        HostTaskState.WaitingForAnswer
    ]
    |> List.map (fun value -> value, value.key)
    |> J.enumeration

let statusCursor = J.utf8String 4096

let hostTaskStatus: J.Codec<HostTaskStatus> =
    J.record (fun task_id name state elapsed_ms ->
        {
            task_id = task_id
            name = name
            state = state
            elapsed_ms = elapsed_ms
        })
    |> J.req "task_id" J.string (fun (x: HostTaskStatus) -> x.task_id)
    |> J.req "name" displayText _.name
    |> J.req "state" hostTaskState _.state
    |> J.opt "elapsed_ms" J.int64 _.elapsed_ms
    |> J.objectCodec
    |> J.named "HostTaskStatus"

let hostSessionStatus: J.Codec<HostSessionStatus> =
    J.record
        (fun
            session
            selector
            parent
            title
            workdir
            model
            state
            stepping
            turn_steps
            consecutive_tool_failures
            tokens_charged
            budget_limit
            last_activity
            tasks ->
            {
                session = session
                selector = selector
                parent = parent
                title = title
                workdir = workdir
                model = model
                state = state
                stepping = stepping
                turn_steps = turn_steps
                consecutive_tool_failures = consecutive_tool_failures
                tokens_charged = tokens_charged
                budget_limit = budget_limit
                last_activity = last_activity
                tasks = tasks
            })
    |> J.req "session" J.string (fun (x: HostSessionStatus) -> x.session)
    |> J.req "selector" J.string _.selector
    |> J.opt "parent" J.string _.parent
    |> J.opt "title" displayText _.title
    |> J.req "workdir" displayText _.workdir
    |> J.req "model" displayText _.model
    |> J.req "state" sessionRunState _.state
    |> J.req "stepping" J.bool _.stepping
    |> J.req "turn_steps" J.int _.turn_steps
    |> J.req "consecutive_tool_failures" J.int _.consecutive_tool_failures
    |> J.req "tokens_charged" J.int64 _.tokens_charged
    |> J.opt "budget_limit" J.int64 _.budget_limit
    |> J.req "last_activity" J.int64 _.last_activity
    |> J.req "tasks" (J.list hostTaskStatus) _.tasks
    |> J.objectCodec
    |> J.named "HostSessionStatus"

let hostStatusSnapshot: J.Codec<HostStatusSnapshot> =
    J.record
        (fun
            instance
            pid
            uptime_ms
            connected_clients
            db_bytes
            wal_bytes
            sessions_dir_bytes
            leaf_tasks_running
            leaf_tasks_pending
            leaf_tasks_limit
            cursor
            sessions ->
            {
                instance = instance
                pid = pid
                uptime_ms = uptime_ms
                connected_clients = connected_clients
                db_bytes = db_bytes
                wal_bytes = wal_bytes
                sessions_dir_bytes = sessions_dir_bytes
                leaf_tasks_running = leaf_tasks_running
                leaf_tasks_pending = leaf_tasks_pending
                cursor = cursor
                leaf_tasks_limit = leaf_tasks_limit
                sessions = sessions
            })
    |> J.req "instance" J.string (fun (x: HostStatusSnapshot) -> x.instance)
    |> J.req "pid" J.int _.pid
    |> J.req "uptime_ms" J.int64 _.uptime_ms
    |> J.req "connected_clients" J.int _.connected_clients
    |> J.req "db_bytes" J.int64 _.db_bytes
    |> J.req "wal_bytes" J.int64 _.wal_bytes
    |> J.opt "sessions_dir_bytes" J.int64 _.sessions_dir_bytes
    |> J.req "leaf_tasks_running" J.int _.leaf_tasks_running
    |> J.req "leaf_tasks_pending" J.int _.leaf_tasks_pending
    |> J.req "leaf_tasks_limit" J.int _.leaf_tasks_limit
    |> J.opt "cursor" statusCursor _.cursor
    |> J.req "sessions" (J.list hostSessionStatus) _.sessions
    |> J.objectCodec
    |> J.named "HostStatusSnapshot"

let sessionsQuery: J.Codec<SessionsQuery> =
    J.record (fun session_id query directory state include_ended attention_only cursor page_size ->
        {
            session_id = session_id
            query = query
            directory = directory
            state = state
            include_ended = include_ended
            attention_only = attention_only
            cursor = cursor
            page_size = page_size
        })
    |> J.opt "session_id" identity (fun (x: SessionsQuery) -> x.session_id)
    |> J.opt "query" J.string _.query
    |> J.opt "directory" J.string _.directory
    |> J.opt "state" sessionRunState _.state
    |> J.req "include_ended" J.bool _.include_ended
    |> J.req "attention_only" J.bool _.attention_only
    |> J.opt "cursor" J.string _.cursor
    |> J.opt "page_size" (sizedPage 100) _.page_size
    |> J.objectCodec
    |> J.imap SessionsQuery.normalize id
    |> J.named "SessionsQuery"

let toolSummary: J.Codec<ToolSummary> =
    J.record (fun action subject outcome ->
        {
            action = action
            subject = subject
            outcome = outcome
        })
    |> J.req "action" J.string (fun (x: ToolSummary) -> x.action)
    |> J.opt "subject" J.string _.subject
    |> J.opt "outcome" J.string _.outcome
    |> J.objectCodec
    |> J.named "ToolSummary"

let historyRange: J.Codec<HistoryRange> =
    J.record (fun offset maximumBytes ->
        {
            offset = offset
            maximumBytes = maximumBytes
        })
    |> J.req "offset" nonnegative (fun (x: HistoryRange) -> x.offset)
    |> J.req "maximum_bytes" (J.intRange HistoryRange.minBytes HistoryRange.maxBytes |> J.refine) _.maximumBytes
    |> J.objectCodec
    |> J.named "HistoryRange"

let conversationQuery: J.Codec<ConversationQuery> =
    J.record (fun query around cursor after pageSize ->
        {
            query = query
            around = around
            cursor = cursor
            after = after
            pageSize = pageSize
        })
    |> J.opt "query" J.string (fun (x: ConversationQuery) -> x.query)
    |> J.opt "around" recordId _.around
    |> J.opt "cursor" J.string _.cursor
    |> J.opt "after" nonnegative _.after
    |> J.req "page_size" (sizedPage 32) _.pageSize
    |> J.objectCodec
    |> J.named "ConversationQuery"

let historyReadView: J.Codec<HistoryReadView> =
    let inputDraftCase, writeInputDraft =
        J.record (fun record -> record)
        |> J.req "record" recordId id
        |> J.case "input_draft" HistoryReadView.InputDraft

    let contextCase, writeContext =
        J.record () |> J.case "context" (fun () -> HistoryReadView.Context)

    let requestPreviewCase, writeRequestPreview =
        J.record (fun offset -> offset)
        |> J.req "offset" (J.intRange 0 System.Int32.MaxValue |> J.refine) id
        |> J.case "request_preview" HistoryReadView.RequestPreview

    let recordTextCase, writeRecordText =
        J.record (fun record field range -> (record, field, range))
        |> J.req "record" recordId (fun (record, _, _) -> record)
        |> J.req "field" recordField (fun (_, field, _) -> field)
        |> J.req "range" historyRange (fun (_, _, range) -> range)
        |> J.case "record_text" HistoryReadView.RecordText

    let conversationCase, writeConversation =
        J.record (fun conversationQuery -> conversationQuery)
        |> J.req "conversation_query" conversationQuery id
        |> J.case "conversation" HistoryReadView.Conversation

    J.tagged
        "kind"
        [
            inputDraftCase
            contextCase
            requestPreviewCase
            recordTextCase
            conversationCase
        ]
        (function
         | HistoryReadView.InputDraft record -> writeInputDraft record
         | HistoryReadView.Context -> writeContext ()
         | HistoryReadView.RequestPreview offset -> writeRequestPreview offset
         | HistoryReadView.RecordText(record, field, range) -> writeRecordText (record, field, range)
         | HistoryReadView.Conversation conversationQuery -> writeConversation conversationQuery)
    |> J.named "HistoryReadView"

let historyRead: J.Codec<HistoryRead> =
    J.record (fun session view -> { session = session; view = view })
    |> J.req "session" (J.string |> J.stringPattern @"\S") (fun (x: HistoryRead) -> x.session)
    |> J.req "view" historyReadView _.view
    |> J.objectCodec
    |> J.named "HistoryRead"

let bindingRequest: J.Codec<BindingRequest> =
    J.record (fun provider model reasoning_effort workdir tools permission_mode ->
        {
            provider = provider
            model = model
            reasoning_effort = reasoning_effort
            workdir = workdir
            tools = tools
            permission_mode = permission_mode
        })
    |> J.opt "provider" identity (fun (x: BindingRequest) -> x.provider)
    |> J.opt "model" identity _.model
    |> J.optDefault "reasoning_effort" Change.Keep effortChange _.reasoning_effort
    |> J.opt "workdir" AbsolutePath.codec _.workdir
    |> J.opt "tools" toolNames _.tools
    |> J.opt "permission_mode" sessionPermissionMode _.permission_mode
    |> J.objectCodec
    |> J.named "BindingRequest"

let idleOverrides: J.Codec<IdleOverrides> =
    J.record (fun binding max_budget ->
        {
            binding = binding
            max_budget = max_budget
        })
    |> J.opt "binding" bindingRequest (fun (x: IdleOverrides) -> x.binding)
    |> J.opt "max_budget" positive _.max_budget
    |> J.objectCodec
    |> J.named "IdleOverrides"

let controlRequest: J.Codec<ControlRequest> =
    let cancelCase, writeCancel =
        J.record (fun session input -> (session, input))
        |> J.req "session" J.string (fun (session, _) -> session)
        |> J.opt "input" identity (fun (_, input) -> input)
        |> J.case "cancel" ControlRequest.Cancel

    let closeCase, writeClose =
        J.record (fun session -> session)
        |> J.req "session" J.string id
        |> J.case "close" ControlRequest.Close

    let compactCase, writeCompact =
        J.record (fun session focus -> (session, focus))
        |> J.req "session" J.string (fun (session, _) -> session)
        |> J.opt "focus" (boundedNonblank ClientLimits.maxFocusUtf8Bytes) (fun (_, focus) -> focus)
        |> J.case "compact" ControlRequest.Compact

    let rewindCase, writeRewind =
        J.record (fun session beforeInput -> (session, beforeInput))
        |> J.req "session" J.string (fun (session, _) -> session)
        |> J.req "before_input" identity (fun (_, beforeInput) -> beforeInput)
        |> J.case "rewind" ControlRequest.Rewind

    let forkCase, writeFork =
        J.record (fun session selector beforeInput -> (session, selector, beforeInput))
        |> J.req "session" J.string (fun (session, _, _) -> session)
        |> J.req "selector" identity (fun (_, selector, _) -> selector)
        |> J.opt "before_input" identity (fun (_, _, beforeInput) -> beforeInput)
        |> J.case "fork" ControlRequest.Fork

    let budgetCase, writeBudget =
        J.record (fun session tokens -> (session, tokens))
        |> J.req "session" J.string (fun (session, _) -> session)
        |> J.req "tokens" nonnegative (fun (_, tokens) -> tokens)
        |> J.case "budget" ControlRequest.Budget

    let bindCase, writeBind =
        J.record (fun session change -> (session, change))
        |> J.req "session" J.string (fun (session, _) -> session)
        |> J.req "change" bindingRequest (fun (_, change) -> change)
        |> J.case "bind" ControlRequest.Bind

    J.tagged
        "kind"
        [
            cancelCase
            closeCase
            compactCase
            rewindCase
            forkCase
            budgetCase
            bindCase
        ]
        (function
         | ControlRequest.Cancel(session, input) -> writeCancel (session, input)
         | ControlRequest.Close session -> writeClose session
         | ControlRequest.Compact(session, focus) -> writeCompact (session, focus)
         | ControlRequest.Rewind(session, beforeInput) -> writeRewind (session, beforeInput)
         | ControlRequest.Fork(session, selector, beforeInput) -> writeFork (session, selector, beforeInput)
         | ControlRequest.Budget(session, tokens) -> writeBudget (session, tokens)
         | ControlRequest.Bind(session, change) -> writeBind (session, change))
    |> J.named "ControlRequest"

let originKind =
    [ OriginKind.Session; OriginKind.Group ]
    |> List.map (fun value -> value, value.key)
    |> J.enumeration

let inputSource: J.Codec<InputSource> =
    let userCase, writeUser = J.record () |> J.case "user" (fun () -> InputSource.User)

    let peerCase, writePeer =
        J.record (fun origin_kind id -> (origin_kind, id))
        |> J.req "origin_kind" originKind (fun (origin_kind, _) -> origin_kind)
        |> J.req "id" J.string (fun (_, id) -> id)
        |> J.case "peer" InputSource.Peer

    let taskCase, writeTask =
        J.record (fun task -> task)
        |> J.req "task" J.string id
        |> J.case "task" InputSource.Task

    let systemCase, writeSystem =
        J.record (fun name -> name)
        |> J.req "name" J.string id
        |> J.case "system" InputSource.System

    J.tagged "kind" [ userCase; peerCase; taskCase; systemCase ] (function
        | InputSource.User -> writeUser ()
        | InputSource.Peer(origin_kind, id) -> writePeer (origin_kind, id)
        | InputSource.Task task -> writeTask task
        | InputSource.System name -> writeSystem name)
    |> J.named "InputSource"

let historyPart: J.Codec<HistoryPart> =
    let textCase, writeText =
        J.record (fun text -> text)
        |> J.req "text" J.string id
        |> J.case "text" HistoryPart.Text

    let imageCase, writeImage =
        J.record (fun reference media_type byte_length -> (reference, media_type, byte_length))
        |> J.req "reference" J.string (fun (reference, _, _) -> reference)
        |> J.req "media_type" J.string (fun (_, media_type, _) -> media_type)
        |> J.opt "byte_length" J.int64 (fun (_, _, byte_length) -> byte_length)
        |> J.case "image" HistoryPart.Image

    let savedCase, writeSaved =
        J.record (fun reference preview byte_length -> (reference, preview, byte_length))
        |> J.req "reference" J.string (fun (reference, _, _) -> reference)
        |> J.req "preview" J.string (fun (_, preview, _) -> preview)
        |> J.opt "byte_length" J.int64 (fun (_, _, byte_length) -> byte_length)
        |> J.case "saved" HistoryPart.Saved

    J.tagged "kind" [ textCase; imageCase; savedCase ] (function
        | HistoryPart.Text text -> writeText text
        | HistoryPart.Image(reference, media_type, byte_length) -> writeImage (reference, media_type, byte_length)
        | HistoryPart.Saved(reference, preview, byte_length) -> writeSaved (reference, preview, byte_length))
    |> J.named "HistoryPart"

let outcomeKind =
    [
        OutcomeKind.Returned
        OutcomeKind.Failed
        OutcomeKind.Denied
        OutcomeKind.Cancelled
        OutcomeKind.Unknown
    ]
    |> List.map (fun value -> value, value.key)
    |> J.enumeration

let callRecord: J.Codec<CallRecord> =
    J.record (fun id name arguments arguments_complete subject ->
        {
            id = id
            name = name
            arguments = arguments
            arguments_complete = arguments_complete
            subject = subject
        })
    |> J.req "id" J.string (fun (x: CallRecord) -> x.id)
    |> J.req "name" J.string _.name
    |> J.req "arguments" J.string _.arguments
    |> J.req "arguments_complete" J.bool _.arguments_complete
    |> J.opt "subject" J.string _.subject
    |> J.objectCodec
    |> J.named "CallRecord"

let textPreview: J.Codec<TextPreview> =
    J.record (fun text complete -> { text = text; complete = complete })
    |> J.req "text" J.string (fun (x: TextPreview) -> x.text)
    |> J.req "complete" J.bool _.complete
    |> J.objectCodec
    |> J.named "TextPreview"

let outcomeRecord: J.Codec<OutcomeRecord> =
    J.record (fun kind text complete diff summary ->
        {
            kind = kind
            text = text
            complete = complete
            diff = diff
            summary = summary
        })
    |> J.req "kind" outcomeKind (fun (x: OutcomeRecord) -> x.kind)
    |> J.req "text" J.string _.text
    |> J.req "complete" J.bool _.complete
    |> J.opt "diff" textPreview _.diff
    |> J.opt "summary" J.string _.summary
    |> J.objectCodec
    |> J.named "OutcomeRecord"

let toolReply: J.Codec<ToolReply> =
    let finishedCase, writeFinished =
        J.record (fun outcome -> outcome)
        |> J.req "outcome" outcomeRecord id
        |> J.case "finished" ToolReply.Finished

    let startedCase, writeStarted =
        J.record (fun task -> task)
        |> J.req "task" J.string id
        |> J.case "started" ToolReply.Started

    J.tagged "kind" [ finishedCase; startedCase ] (function
        | ToolReply.Finished outcome -> writeFinished outcome
        | ToolReply.Started task -> writeStarted task)
    |> J.named "ToolReply"

let partsPreview: J.Codec<PartsPreview> =
    J.record (fun parts part_count complete ->
        {
            parts = parts
            part_count = part_count
            complete = complete
        })
    |> J.req "parts" (J.list historyPart) (fun (x: PartsPreview) -> x.parts)
    |> J.req "part_count" J.int _.part_count
    |> J.req "complete" J.bool _.complete
    |> J.objectCodec
    |> J.named "PartsPreview"

let messageContent: J.Codec<MessageContent> =
    let inputCase, writeInput =
        J.record (fun source content queued -> (source, content, queued))
        |> J.req "source" inputSource (fun (source, _, _) -> source)
        |> J.req "content" partsPreview (fun (_, content, _) -> content)
        |> J.req "queued" J.bool (fun (_, _, queued) -> queued)
        |> J.case "input" MessageContent.Input

    let assistantCase, writeAssistant =
        J.record (fun content reasoning tool_calls -> (content, reasoning, tool_calls))
        |> J.req "content" partsPreview (fun (content, _, _) -> content)
        |> J.opt "reasoning" J.string (fun (_, reasoning, _) -> reasoning)
        |> J.req "tool_calls" (J.list callRecord) (fun (_, _, tool_calls) -> tool_calls)
        |> J.case "assistant" MessageContent.Assistant

    let resultCase, writeResult =
        J.record (fun call_id reply -> (call_id, reply))
        |> J.req "call_id" J.string (fun (call_id, _) -> call_id)
        |> J.req "reply" toolReply (fun (_, reply) -> reply)
        |> J.case "result" MessageContent.Result

    let summaryCase, writeSummary =
        J.record (fun content -> content)
        |> J.req "content" textPreview id
        |> J.case "summary" MessageContent.Summary

    let noticeCase, writeNotice =
        J.record (fun content -> content)
        |> J.req "content" textPreview id
        |> J.case "notice" MessageContent.Notice

    J.tagged "kind" [ inputCase; assistantCase; resultCase; summaryCase; noticeCase ] (function
        | MessageContent.Input(source, content, queued) -> writeInput (source, content, queued)
        | MessageContent.Assistant(content, reasoning, tool_calls) -> writeAssistant (content, reasoning, tool_calls)
        | MessageContent.Result(call_id, reply) -> writeResult (call_id, reply)
        | MessageContent.Summary content -> writeSummary content
        | MessageContent.Notice content -> writeNotice content)
    |> J.named "MessageContent"

let messageSnapshot: J.Codec<MessageSnapshot> =
    J.record (fun session id parent sequence body ->
        {
            session = session
            id = id
            parent = parent
            sequence = sequence
            body = body
        })
    |> J.req "session" J.string (fun (x: MessageSnapshot) -> x.session)
    |> J.req "id" recordIdentity _.id
    |> J.opt "parent" J.string _.parent
    |> J.req "sequence" J.int64 _.sequence
    |> J.req "body" messageContent _.body
    |> J.objectCodec
    |> J.named "MessageSnapshot"

let taskRunState: J.Codec<TaskRunState> =
    let pendingCase, writePending =
        J.record () |> J.case "pending" (fun () -> TaskRunState.Pending)

    let waitingCase, writeWaiting =
        J.record () |> J.case "waiting" (fun () -> TaskRunState.Waiting)

    let runningCase, writeRunning =
        J.record () |> J.case "running" (fun () -> TaskRunState.Running)

    let doneCase, writeDone =
        J.record (fun outcome -> outcome)
        |> J.req "outcome" outcomeRecord id
        |> J.case "done" TaskRunState.Done

    J.tagged "kind" [ pendingCase; waitingCase; runningCase; doneCase ] (function
        | TaskRunState.Pending -> writePending ()
        | TaskRunState.Waiting -> writeWaiting ()
        | TaskRunState.Running -> writeRunning ()
        | TaskRunState.Done outcome -> writeDone outcome)
    |> J.named "TaskRunState"

let taskFactsSnapshot: J.Codec<TaskFactsSnapshot> =
    let shellCase, writeShell =
        J.record (fun exit_code timed_out -> (exit_code, timed_out))
        |> J.opt "exit_code" J.int (fun (exit_code, _) -> exit_code)
        |> J.req "timed_out" J.bool (fun (_, timed_out) -> timed_out)
        |> J.case "shell" TaskFactsSnapshot.Shell

    J.tagged "kind" [ shellCase ] (function
        | TaskFactsSnapshot.Shell(exit_code, timed_out) -> writeShell (exit_code, timed_out))
    |> J.named "TaskFactsSnapshot"

let taskSnapshot: J.Codec<TaskSnapshot> =
    J.record (fun session id call_id name arguments state facts started_at_ms summary ->
        {
            session = session
            id = id
            call_id = call_id
            name = name
            arguments = arguments
            state = state
            facts = facts
            started_at_ms = started_at_ms
            summary = summary
        })
    |> J.req "session" J.string (fun (x: TaskSnapshot) -> x.session)
    |> J.req "id" J.string _.id
    |> J.req "call_id" J.string _.call_id
    |> J.req "name" J.string _.name
    |> J.req "arguments" J.string _.arguments
    |> J.req "state" taskRunState _.state
    |> J.opt "facts" taskFactsSnapshot _.facts
    |> J.opt "started_at_ms" J.int64 _.started_at_ms
    |> J.req "summary" toolSummary _.summary
    |> J.objectCodec
    |> J.named "TaskSnapshot"

let private providerVariants =
    let api =
        [
            "kind",
            [
                ProviderKind.Anthropic.key
                ProviderKind.OpenAi.key
                ProviderKind.OpenAiCompat.key
            ]
        ]

    [
        api, [ "key_env" ], [ "key_file"; "auth_file" ]
        api, [ "key_file" ], [ "key_env"; "auth_file" ]
        [ "kind", [ ProviderKind.ChatGpt.key ] ], [], [ "key_env"; "key_file" ]
    ]

let providerDto: J.Codec<ProviderDto> =
    J.record (fun kind endpoint env file auth -> kind, endpoint, env, file, auth)
    |> J.req "kind" providerKind (fun (kind, _, _, _, _) -> kind)
    |> J.opt "base_url" J.string (fun (_, endpoint, _, _, _) -> endpoint)
    |> J.opt "key_env" J.string (fun (_, _, env, _, _) -> env)
    |> J.opt "key_file" J.string (fun (_, _, _, file, _) -> file)
    |> J.opt "auth_file" J.string (fun (_, _, _, _, auth) -> auth)
    |> J.objectCodec
    |> J.objectVariants providerVariants
    |> J.tryMap
        (fun (kind, endpoint, env, file, auth) -> ProviderDto.ofFields kind endpoint env file auth)
        (fun value -> value.kind, value.base_url, value.key_env, value.key_file, value.auth_file)
    |> J.named "ProviderDto"

let reasoningSummary =
    ReasoningSummary.values
    |> List.map (fun value -> value, value.key)
    |> J.enumeration

let modelDto: J.Codec<ModelDto> =
    J.record (fun provider model max_tokens context_window reasoning_effort reasoning_summary ->
        {
            provider = provider
            model = model
            max_tokens = max_tokens
            context_window = context_window
            reasoning_effort = reasoning_effort
            reasoning_summary = reasoning_summary
        })
    |> J.req "provider" J.string (fun (x: ModelDto) -> x.provider)
    |> J.req "model" J.string _.model
    |> J.opt "max_tokens" J.int64 _.max_tokens
    |> J.opt "context_window" J.int64 _.context_window
    |> J.opt "reasoning_effort" J.string _.reasoning_effort
    |> J.opt "reasoning_summary" reasoningSummary _.reasoning_summary
    |> J.objectCodec
    |> J.named "ModelDto"

let mcpAuthDto: J.Codec<CredentialSource> =
    J.record (fun env file -> env, file)
    |> J.opt "env" J.string fst
    |> J.opt "file" J.string snd
    |> J.objectCodec
    |> J.objectVariants [ [], [ "env" ], [ "file" ]; [], [ "file" ], [ "env" ] ]
    |> J.tryMap (fun (env, file) -> CredentialSource.tryOfFields env file) (fun source ->
        CredentialSource.environment source, CredentialSource.file source)
    |> J.named "McpAuthDto"

let mcpMountDto: J.Codec<McpMountDto> =
    J.record (fun prefix required auth command args env url -> prefix, required, auth, command, args, env, url)
    |> J.req "prefix" J.string (fun (prefix, _, _, _, _, _, _) -> prefix)
    |> J.opt "required" J.bool (fun (_, required, _, _, _, _, _) -> required)
    |> J.opt "auth" mcpAuthDto (fun (_, _, auth, _, _, _, _) -> auth)
    |> J.opt "command" J.string (fun (_, _, _, command, _, _, _) -> command)
    |> J.opt "args" (J.list J.string) (fun (_, _, _, _, args, _, _) -> args)
    |> J.opt "env" (J.list J.string) (fun (_, _, _, _, _, env, _) -> env)
    |> J.opt "url" J.string (fun (_, _, _, _, _, _, url) -> url)
    |> J.objectCodec
    |> J.objectVariants
        [
            [], [ "command" ], [ "url"; "auth" ]
            [], [ "url" ], [ "command"; "args"; "env" ]
        ]
    |> J.tryMap
        (function
        | prefix, required, None, Some command, args, env, None ->
            Ok(McpMountDto.Stdio(prefix, required, command, args, env))
        | prefix, required, auth, None, None, None, Some url -> Ok(McpMountDto.Http(prefix, required, url, auth))
        | _, _, Some _, Some _, _, _, None -> Error "auth is only supported for HTTP MCP."
        | _, _, _, None, Some _, _, Some _ -> Error "args is not accepted by HTTP MCP."
        | _, _, _, None, _, Some _, Some _ -> Error "env is not accepted by HTTP MCP."
        | _ -> Error "needs exactly one of command or url.")
        (fun value -> value.prefix, value.required, value.auth, value.command, value.args, value.env, value.url)
    |> J.named "McpMountDto"

let permissionsDto: J.Codec<PermissionsDto> =
    J.record (fun mode allow_unsandboxed allow ask deny ->
        {
            mode = mode
            allow_unsandboxed = allow_unsandboxed
            allow = allow
            ask = ask
            deny = deny
        })
    |> J.opt "mode" sessionPermissionMode (fun (x: PermissionsDto) -> x.mode)
    |> J.opt "allow_unsandboxed" J.bool _.allow_unsandboxed
    |> J.opt "allow" (J.list J.string) _.allow
    |> J.opt "ask" (J.list J.string) _.ask
    |> J.opt "deny" (J.list J.string) _.deny
    |> J.objectCodec
    |> J.named "PermissionsDto"

let hookCommandDto: J.Codec<HookCommandDto> =
    J.record (fun matcher command timeout_ms ->
        {
            matcher = matcher
            command = command
            timeout_ms = timeout_ms
        })
    |> J.opt "matcher" J.string (fun (x: HookCommandDto) -> x.matcher)
    |> J.req "command" J.string _.command
    |> J.opt "timeout_ms" J.int64 _.timeout_ms
    |> J.objectCodec
    |> J.named "HookCommandDto"

let hooksDto: J.Codec<HooksDto> =
    J.record (fun pre_tool_use post_tool_use stop ->
        {
            pre_tool_use = pre_tool_use
            post_tool_use = post_tool_use
            stop = stop
        })
    |> J.opt "pre_tool_use" (J.list hookCommandDto) (fun (x: HooksDto) -> x.pre_tool_use)
    |> J.opt "post_tool_use" (J.list hookCommandDto) _.post_tool_use
    |> J.opt "stop" (J.list hookCommandDto) _.stop
    |> J.objectCodec
    |> J.named "HooksDto"

let shellDto: J.Codec<ShellDto> =
    J.record (fun pass_env -> { pass_env = pass_env })
    |> J.opt "pass_env" (J.list J.string) (fun (x: ShellDto) -> x.pass_env)
    |> J.objectCodec
    |> J.named "ShellDto"

let configDto: J.Codec<ConfigDto> =
    J.record (fun providers model classifier_model shell mcp permissions hooks ->
        {
            providers = providers
            model = model
            classifier_model = classifier_model
            shell = shell
            mcp = mcp
            permissions = permissions
            hooks = hooks
        })
    |> J.opt "providers" (J.map providerDto) (fun (x: ConfigDto) -> x.providers)
    |> J.opt "model" modelDto _.model
    |> J.opt "classifier_model" modelDto _.classifier_model
    |> J.opt "shell" shellDto _.shell
    |> J.opt "mcp" (J.list mcpMountDto) _.mcp
    |> J.opt "permissions" permissionsDto _.permissions
    |> J.opt "hooks" hooksDto _.hooks
    |> J.objectCodec
    |> J.named "ConfigDto"

let configurationSection: J.Codec<ConfigurationSection> =
    let providersCase, writeProviders =
        J.record (fun values -> values)
        |> J.opt "values" (J.map providerDto) id
        |> J.case "providers" ConfigurationSection.Providers

    let modelCase, writeModel =
        J.record (fun modelDto -> modelDto)
        |> J.opt "model_dto" modelDto id
        |> J.case "model" ConfigurationSection.Model

    let classifierModelCase, writeClassifierModel =
        J.record (fun modelDto -> modelDto)
        |> J.opt "model_dto" modelDto id
        |> J.case "classifier_model" ConfigurationSection.ClassifierModel

    let permissionsCase, writePermissions =
        J.record (fun permissionsDto -> permissionsDto)
        |> J.opt "permissions_dto" permissionsDto id
        |> J.case "permissions" ConfigurationSection.Permissions

    let shellCase, writeShell =
        J.record (fun shellDto -> shellDto)
        |> J.opt "shell_dto" shellDto id
        |> J.case "shell" ConfigurationSection.Shell

    let mcpCase, writeMcp =
        J.record (fun mcpMountDto -> mcpMountDto)
        |> J.opt "mcp_mount_dto" (J.list mcpMountDto) id
        |> J.case "mcp" ConfigurationSection.Mcp

    let hooksCase, writeHooks =
        J.record (fun hooksDto -> hooksDto)
        |> J.opt "hooks_dto" hooksDto id
        |> J.case "hooks" ConfigurationSection.Hooks

    J.tagged
        "kind"
        [
            providersCase
            modelCase
            classifierModelCase
            permissionsCase
            shellCase
            mcpCase
            hooksCase
        ]
        (function
         | ConfigurationSection.Providers values -> writeProviders values
         | ConfigurationSection.Model modelDto -> writeModel modelDto
         | ConfigurationSection.ClassifierModel modelDto -> writeClassifierModel modelDto
         | ConfigurationSection.Permissions permissionsDto -> writePermissions permissionsDto
         | ConfigurationSection.Shell shellDto -> writeShell shellDto
         | ConfigurationSection.Mcp mcpMountDto -> writeMcp mcpMountDto
         | ConfigurationSection.Hooks hooksDto -> writeHooks hooksDto)
    |> J.named "ConfigurationSection"

let capabilityQuery = CapabilityQuery.codec

let settingsRequest: J.Codec<SettingsRequest> =
    let getCase, writeGet =
        J.record (fun workdir -> workdir)
        |> J.opt "workdir" J.string id
        |> J.case "get" SettingsRequest.Get

    let updateCase, writeUpdate =
        J.record (fun expectedVersion sections -> (expectedVersion, sections))
        |> J.req "expected_version" (J.string |> J.stringPattern @"\S") (fun (expectedVersion, _) -> expectedVersion)
        |> J.req "sections" (J.nonemptyList configurationSection) (fun (_, sections) -> sections)
        |> J.case "update" SettingsRequest.Update

    let reloadCase, writeReload =
        J.record () |> J.case "reload" (fun () -> SettingsRequest.Reload)

    let capabilitiesCase, writeCapabilities =
        J.record (fun capabilityQuery -> capabilityQuery)
        |> J.req "capability_query" capabilityQuery id
        |> J.case "capabilities" SettingsRequest.Capabilities

    let availableModelsCase, writeAvailableModels =
        J.record (fun provider -> provider)
        |> J.opt "provider" ProviderName.codec id
        |> J.case "available_models" SettingsRequest.AvailableModels

    J.tagged "kind" [ getCase; updateCase; reloadCase; capabilitiesCase; availableModelsCase ] (function
        | SettingsRequest.Get workdir -> writeGet workdir
        | SettingsRequest.Update(expectedVersion, sections) -> writeUpdate (expectedVersion, sections)
        | SettingsRequest.Reload -> writeReload ()
        | SettingsRequest.Capabilities capabilityQuery -> writeCapabilities capabilityQuery
        | SettingsRequest.AvailableModels provider -> writeAvailableModels provider)
    |> J.named "SettingsRequest"

let providerSettings: J.Codec<ProviderSettings> =
    J.record (fun provider kind model url env file auth context maximum effort summary ->
        (provider, kind, model, url, env, file, auth, context, maximum, effort, summary))
    |> J.req "provider" J.string (fun (provider, _, _, _, _, _, _, _, _, _, _) -> provider)
    |> J.req "kind" providerKind (fun (_, kind, _, _, _, _, _, _, _, _, _) -> kind)
    |> J.req "model" J.string (fun (_, _, model, _, _, _, _, _, _, _, _) -> model)
    |> J.req "base_url" J.string (fun (_, _, _, url, _, _, _, _, _, _, _) -> url)
    |> J.opt "key_env" J.string (fun (_, _, _, _, env, _, _, _, _, _, _) -> env)
    |> J.opt "key_file" J.string (fun (_, _, _, _, _, file, _, _, _, _, _) -> file)
    |> J.opt "auth_file" J.string (fun (_, _, _, _, _, _, auth, _, _, _, _) -> auth)
    |> J.req "context_window" J.int64 (fun (_, _, _, _, _, _, _, context, _, _, _) -> context)
    |> J.req "max_tokens" J.int64 (fun (_, _, _, _, _, _, _, _, maximum, _, _) -> maximum)
    |> J.opt "reasoning_effort" J.string (fun (_, _, _, _, _, _, _, _, _, effort, _) -> effort)
    |> J.opt "reasoning_summary" reasoningSummary (fun (_, _, _, _, _, _, _, _, _, _, summary) -> summary)
    |> J.objectCodec
    |> J.objectVariants providerVariants
    |> J.tryMap
        (fun (provider, kind, model, url, env, file, auth, context, maximum, effort, summary) ->
            ProviderDto.ofFields kind (Some url) env file auth
            |> Result.map (fun connection ->
                {
                    provider = provider
                    connection = ProviderConnection.Resolve connection
                    model = model
                    context_window = context
                    max_tokens = maximum
                    reasoning_effort = effort
                    reasoning_summary = summary
                }))
        (fun value ->
            value.provider,
            value.kind,
            value.model,
            value.base_url,
            value.key_env,
            value.key_file,
            value.auth_file,
            value.context_window,
            value.max_tokens,
            value.reasoning_effort,
            value.reasoning_summary)
    |> J.named "ProviderSettings"

let projectSettings: J.Codec<ProjectSettings> =
    J.record (fun workdir context_window provider model reasoning_effort ->
        {
            workdir = workdir
            context_window = context_window
            provider = provider
            model = model
            reasoning_effort = reasoning_effort
        })
    |> J.req "workdir" J.string (fun (x: ProjectSettings) -> x.workdir)
    |> J.opt "context_window" J.int64 _.context_window
    |> J.req "provider" J.string _.provider
    |> J.req "model" J.string _.model
    |> J.opt "reasoning_effort" J.string _.reasoning_effort
    |> J.objectCodec
    |> J.named "ProjectSettings"

let providerReadiness: J.Codec<ProviderReadiness> =
    J.record (fun credential_present status ->
        {
            credential_present = credential_present
            status = status
        })
    |> J.req "credential_present" J.bool (fun (x: ProviderReadiness) -> x.credential_present)
    |> J.req "status" J.string _.status
    |> J.objectCodec
    |> J.named "ProviderReadiness"

let chatGptReadiness: J.Codec<ChatGptReadiness> =
    J.record (fun status next_command can_query email ->
        {
            status = status
            next_command = next_command
            can_query = can_query
            email = email
        })
    |> J.req "status" J.string (fun (x: ChatGptReadiness) -> x.status)
    |> J.opt "next_command" J.string _.next_command
    |> J.req "can_query" J.bool _.can_query
    |> J.opt "email" J.string _.email
    |> J.objectCodec
    |> J.named "ChatGptReadiness"

let availableModelsReply: J.Codec<AvailableModelsReply> =
    J.record (fun provider models -> { provider = provider; models = models })
    |> J.opt "provider" J.string (fun (x: AvailableModelsReply) -> x.provider)
    |> J.req "models" (J.list availableModel) _.models
    |> J.objectCodec
    |> J.named "AvailableModelsReply"

let settingsSnapshot: J.Codec<SettingsSnapshot> =
    J.record
        (fun
            version
            saved
            config
            provider_models
            provider_readiness
            default_chatgpt
            preset_env_present
            project
            model_choices
            reasoning_choices
            restart_required
            notices ->
            {
                version = version
                saved = saved
                config = config
                provider_models = provider_models
                provider_readiness = provider_readiness
                default_chatgpt = default_chatgpt
                preset_env_present = preset_env_present
                project = project
                model_choices = model_choices
                reasoning_choices = reasoning_choices
                restart_required = restart_required
                notices = notices
            })
    |> J.req "version" J.string (fun (x: SettingsSnapshot) -> x.version)
    |> J.opt "saved" providerSettings _.saved
    |> J.req "config" configDto _.config
    |> J.req "provider_models" (J.map (J.list J.string)) _.provider_models
    |> J.req "provider_readiness" (J.map providerReadiness) _.provider_readiness
    |> J.opt "default_chatgpt" chatGptReadiness _.default_chatgpt
    |> J.req "preset_env_present" (J.list J.string) _.preset_env_present
    |> J.opt "project" projectSettings _.project
    |> J.req "model_choices" (J.list J.string) _.model_choices
    |> J.req "reasoning_choices" (J.list J.string) _.reasoning_choices
    |> J.req "restart_required" J.bool _.restart_required
    |> J.opt "notices" (J.list J.string) _.notices
    |> J.objectCodec
    |> J.named "SettingsSnapshot"

let recordTextSlice: J.Codec<RecordTextSlice> =
    J.record (fun record field range_start range_end total_bytes complete text ->
        {
            record = record
            field = field
            range_start = range_start
            range_end = range_end
            total_bytes = total_bytes
            complete = complete
            text = text
        })
    |> J.req "record" recordId (fun (x: RecordTextSlice) -> x.record)
    |> J.req "field" recordField _.field
    |> J.req "range_start" J.int64 _.range_start
    |> J.req "range_end" J.int64 _.range_end
    |> J.req "total_bytes" J.int64 _.total_bytes
    |> J.req "complete" J.bool _.complete
    |> J.req "text" J.string _.text
    |> J.objectCodec
    |> J.named "RecordTextSlice"

let conversationPage: J.Codec<ConversationPage> =
    J.record (fun snapshot messages tasks cursor ->
        {
            snapshot = snapshot
            messages = messages
            tasks = tasks
            cursor = cursor
        })
    |> J.opt "snapshot" J.int64 (fun (x: ConversationPage) -> x.snapshot)
    |> J.req "messages" (J.list messageSnapshot) _.messages
    |> J.req "tasks" (J.list taskSnapshot) _.tasks
    |> J.opt "cursor" J.string _.cursor
    |> J.objectCodec
    |> J.named "ConversationPage"

let inputDraft: J.Codec<InputDraft> =
    J.record (fun input text -> { input = input; text = text })
    |> J.req "input" J.string (fun (x: InputDraft) -> x.input)
    |> J.req "text" J.string _.text
    |> J.objectCodec
    |> J.named "InputDraft"

let contextConsumerSnapshot: J.Codec<ContextConsumerSnapshot> =
    J.record (fun kind label estimated_tokens ->
        {
            kind = kind
            label = label
            estimated_tokens = estimated_tokens
        })
    |> J.req "kind" J.string (fun (x: ContextConsumerSnapshot) -> x.kind)
    |> J.req "label" J.string _.label
    |> J.req "estimated_tokens" J.int64 _.estimated_tokens
    |> J.objectCodec
    |> J.named "ContextConsumerSnapshot"

let contextSpendSnapshot: J.Codec<ContextSpendSnapshot> =
    J.record (fun input output cache_read cache_write ->
        {
            input = input
            output = output
            cache_read = cache_read
            cache_write = cache_write
        })
    |> J.req "input" J.int64 (fun (x: ContextSpendSnapshot) -> x.input)
    |> J.req "output" J.int64 _.output
    |> J.req "cache_read" J.int64 _.cache_read
    |> J.req "cache_write" J.int64 _.cache_write
    |> J.objectCodec
    |> J.named "ContextSpendSnapshot"

let cacheAuditSnapshot: J.Codec<CacheAuditSnapshot> =
    J.record
        (fun
            recorded_turns
            comparable_pairs
            latest_hit_rate
            overall_hit_rate
            total_usage
            estimated_prior_input_shortfall
            notable_shortfalls ->
            {
                recorded_turns = recorded_turns
                comparable_pairs = comparable_pairs
                latest_hit_rate = latest_hit_rate
                overall_hit_rate = overall_hit_rate
                total_usage = total_usage
                estimated_prior_input_shortfall = estimated_prior_input_shortfall
                notable_shortfalls = notable_shortfalls
            })
    |> J.req "recorded_turns" J.int (fun (x: CacheAuditSnapshot) -> x.recorded_turns)
    |> J.req "comparable_pairs" J.int _.comparable_pairs
    |> J.opt "latest_hit_rate" J.float _.latest_hit_rate
    |> J.opt "overall_hit_rate" J.float _.overall_hit_rate
    |> J.req "total_usage" contextSpendSnapshot _.total_usage
    |> J.req "estimated_prior_input_shortfall" J.int64 _.estimated_prior_input_shortfall
    |> J.req "notable_shortfalls" J.int _.notable_shortfalls
    |> J.objectCodec
    |> J.named "CacheAuditSnapshot"

let redactedContent: J.Codec<RedactedContent> =
    J.record (fun redaction bytes sha256 ->
        {
            redaction = redaction
            bytes = bytes
            sha256 = sha256
        })
    |> J.req "redaction" J.string (fun (x: RedactedContent) -> x.redaction)
    |> J.req "bytes" J.int64 _.bytes
    |> J.req "sha256" J.string _.sha256
    |> J.objectCodec
    |> J.named "RedactedContent"

let requestToolSnapshot: J.Codec<RequestToolSnapshot> =
    J.record (fun label name_bytes name_sha256 description schema ->
        {
            label = label
            name_bytes = name_bytes
            name_sha256 = name_sha256
            description = description
            schema = schema
        })
    |> J.req "label" J.string (fun (x: RequestToolSnapshot) -> x.label)
    |> J.req "name_bytes" J.int64 _.name_bytes
    |> J.req "name_sha256" J.string _.name_sha256
    |> J.req "description" redactedContent _.description
    |> J.req "schema" redactedContent _.schema
    |> J.objectCodec
    |> J.named "RequestToolSnapshot"

let requestMessageSnapshot: J.Codec<RequestMessageSnapshot> =
    J.record (fun message role cleared text_bytes image_parts media_bytes payload ->
        {
            message = message
            role = role
            cleared = cleared
            text_bytes = text_bytes
            image_parts = image_parts
            media_bytes = media_bytes
            payload = payload
        })
    |> J.req "message" J.string (fun (x: RequestMessageSnapshot) -> x.message)
    |> J.req "role" J.string _.role
    |> J.req "cleared" J.bool _.cleared
    |> J.req "text_bytes" J.int64 _.text_bytes
    |> J.req "image_parts" J.int _.image_parts
    |> J.opt "media_bytes" J.int64 _.media_bytes
    |> J.req "payload" redactedContent _.payload
    |> J.objectCodec
    |> J.named "RequestMessageSnapshot"

let cacheComparisonSnapshot: J.Codec<CacheComparisonSnapshot> =
    let resetCase, writeReset =
        J.record (fun reason -> reason)
        |> J.req "reason" J.string id
        |> J.case "reset" CacheComparisonSnapshot.Reset

    let comparableCase, writeComparable =
        J.record (fun estimated_prior_input_shortfall -> estimated_prior_input_shortfall)
        |> J.req "estimated_prior_input_shortfall" J.int64 id
        |> J.case "comparable" CacheComparisonSnapshot.Comparable

    J.tagged "kind" [ resetCase; comparableCase ] (function
        | CacheComparisonSnapshot.Reset reason -> writeReset reason
        | CacheComparisonSnapshot.Comparable estimated_prior_input_shortfall ->
            writeComparable estimated_prior_input_shortfall)
    |> J.named "CacheComparisonSnapshot"

let cacheTurnSnapshot: J.Codec<CacheTurnSnapshot> =
    J.record (fun message model_sha256 usage hit_rate comparison ->
        {
            message = message
            model_sha256 = model_sha256
            usage = usage
            hit_rate = hit_rate
            comparison = comparison
        })
    |> J.req "message" J.string (fun (x: CacheTurnSnapshot) -> x.message)
    |> J.req "model_sha256" J.string _.model_sha256
    |> J.req "usage" contextSpendSnapshot _.usage
    |> J.opt "hit_rate" J.float _.hit_rate
    |> J.req "comparison" cacheComparisonSnapshot _.comparison
    |> J.objectCodec
    |> J.named "CacheTurnSnapshot"

let requestPreviewHead: J.Codec<RequestPreviewHead> =
    J.record
        (fun
            session
            head
            model
            provider
            permission_mode
            summary_boundary
            prefix_frozen
            instructions
            catalog_sha256
            queued_ids_sha256
            queued_count
            suspended_tool_turn
            prospective_compaction
            estimated_input
            anchored_to_reported
            cutoff
            reserved_output
            context_window
            cache_audit ->
            {
                session = session
                head = head
                model = model
                provider = provider
                permission_mode = permission_mode
                summary_boundary = summary_boundary
                prefix_frozen = prefix_frozen
                instructions = instructions
                catalog_sha256 = catalog_sha256
                queued_ids_sha256 = queued_ids_sha256
                queued_count = queued_count
                suspended_tool_turn = suspended_tool_turn
                prospective_compaction = prospective_compaction
                estimated_input = estimated_input
                anchored_to_reported = anchored_to_reported
                cutoff = cutoff
                reserved_output = reserved_output
                context_window = context_window
                cache_audit = cache_audit
            })
    |> J.req "session" J.string (fun (x: RequestPreviewHead) -> x.session)
    |> J.opt "head" J.string _.head
    |> J.req "model" J.string _.model
    |> J.opt "provider" J.string _.provider
    |> J.req "permission_mode" sessionPermissionMode _.permission_mode
    |> J.opt "summary_boundary" J.string _.summary_boundary
    |> J.req "prefix_frozen" J.bool _.prefix_frozen
    |> J.req "instructions" redactedContent _.instructions
    |> J.req "catalog_sha256" J.string _.catalog_sha256
    |> J.req "queued_ids_sha256" J.string _.queued_ids_sha256
    |> J.req "queued_count" J.int _.queued_count
    |> J.req "suspended_tool_turn" J.bool _.suspended_tool_turn
    |> J.req "prospective_compaction" J.bool _.prospective_compaction
    |> J.req "estimated_input" J.int64 _.estimated_input
    |> J.req "anchored_to_reported" J.bool _.anchored_to_reported
    |> J.opt "cutoff" J.string _.cutoff
    |> J.req "reserved_output" J.int64 _.reserved_output
    |> J.req "context_window" J.int64 _.context_window
    |> J.req "cache_audit" cacheAuditSnapshot _.cache_audit
    |> J.objectCodec
    |> J.named "RequestPreviewHead"

let requestPreviewSnapshot: J.Codec<RequestPreviewSnapshot> =
    J.record (fun preview_at_current_head offset next_offset tools messages queued cache_turns notes ->
        {
            preview_at_current_head = preview_at_current_head
            offset = offset
            next_offset = next_offset
            tools = tools
            messages = messages
            queued = queued
            cache_turns = cache_turns
            notes = notes
        })
    |> J.req "preview_at_current_head" requestPreviewHead (fun (x: RequestPreviewSnapshot) -> x.preview_at_current_head)
    |> J.req "offset" J.int _.offset
    |> J.opt "next_offset" J.int _.next_offset
    |> J.req "tools" (J.list requestToolSnapshot) _.tools
    |> J.req "messages" (J.list requestMessageSnapshot) _.messages
    |> J.req "queued" (J.list requestMessageSnapshot) _.queued
    |> J.req "cache_turns" (J.list cacheTurnSnapshot) _.cache_turns
    |> J.req "notes" (J.list J.string) _.notes
    |> J.objectCodec
    |> J.named "RequestPreviewSnapshot"

let contextBreakdownSnapshot: J.Codec<ContextBreakdownSnapshot> =
    J.record
        (fun
            context_window
            reserved_output
            usable_window
            estimated_input
            anchored_to_reported
            system_instructions_tokens
            builtin_tools_tokens
            mcp_tools_tokens
            user_tokens
            assistant_tokens
            tool_results_tokens
            summary_and_notices_tokens
            microcompacted_results
            image_parts
            cache_audit
            spent
            top_consumers ->
            {
                context_window = context_window
                reserved_output = reserved_output
                usable_window = usable_window
                estimated_input = estimated_input
                anchored_to_reported = anchored_to_reported
                system_instructions_tokens = system_instructions_tokens
                builtin_tools_tokens = builtin_tools_tokens
                mcp_tools_tokens = mcp_tools_tokens
                user_tokens = user_tokens
                assistant_tokens = assistant_tokens
                tool_results_tokens = tool_results_tokens
                summary_and_notices_tokens = summary_and_notices_tokens
                microcompacted_results = microcompacted_results
                image_parts = image_parts
                cache_audit = cache_audit
                spent = spent
                top_consumers = top_consumers
            })
    |> J.req "context_window" J.int64 (fun (x: ContextBreakdownSnapshot) -> x.context_window)
    |> J.req "reserved_output" J.int64 _.reserved_output
    |> J.req "usable_window" J.int64 _.usable_window
    |> J.req "estimated_input" J.int64 _.estimated_input
    |> J.req "anchored_to_reported" J.bool _.anchored_to_reported
    |> J.req "system_instructions_tokens" J.int64 _.system_instructions_tokens
    |> J.req "builtin_tools_tokens" J.int64 _.builtin_tools_tokens
    |> J.req "mcp_tools_tokens" J.int64 _.mcp_tools_tokens
    |> J.req "user_tokens" J.int64 _.user_tokens
    |> J.req "assistant_tokens" J.int64 _.assistant_tokens
    |> J.req "tool_results_tokens" J.int64 _.tool_results_tokens
    |> J.req "summary_and_notices_tokens" J.int64 _.summary_and_notices_tokens
    |> J.req "microcompacted_results" J.int _.microcompacted_results
    |> J.req "image_parts" J.int _.image_parts
    |> J.opt "cache_audit" cacheAuditSnapshot _.cache_audit
    |> J.req "spent" contextSpendSnapshot _.spent
    |> J.req "top_consumers" (J.list contextConsumerSnapshot) _.top_consumers
    |> J.objectCodec
    |> J.named "ContextBreakdownSnapshot"

let historyReply: J.Codec<HistoryReply> =
    let inputDraftCase, writeInputDraft =
        J.record (fun draft -> draft)
        |> J.req "draft" inputDraft id
        |> J.case "input_draft" HistoryReply.InputDraft

    let requestPreviewCase, writeRequestPreview =
        J.record (fun preview -> preview)
        |> J.req "preview" requestPreviewSnapshot id
        |> J.case "request_preview" HistoryReply.RequestPreview

    let contextCase, writeContext =
        J.record (fun breakdown -> breakdown)
        |> J.req "breakdown" contextBreakdownSnapshot id
        |> J.case "context" HistoryReply.Context

    let conversationCase, writeConversation =
        J.record (fun page -> page)
        |> J.req "page" conversationPage id
        |> J.case "conversation" HistoryReply.Conversation

    let recordTextCase, writeRecordText =
        J.record (fun slice -> slice)
        |> J.req "slice" recordTextSlice id
        |> J.case "record_text" HistoryReply.RecordText

    J.tagged
        "kind"
        [
            inputDraftCase
            requestPreviewCase
            contextCase
            conversationCase
            recordTextCase
        ]
        (function
         | HistoryReply.InputDraft draft -> writeInputDraft draft
         | HistoryReply.RequestPreview preview -> writeRequestPreview preview
         | HistoryReply.Context breakdown -> writeContext breakdown
         | HistoryReply.Conversation page -> writeConversation page
         | HistoryReply.RecordText slice -> writeRecordText slice)
    |> J.named "HistoryReply"

let hostSnapshot: J.Codec<HostSnapshot> =
    J.record (fun instance -> { instance = instance })
    |> J.req "instance" J.string (fun (x: HostSnapshot) -> x.instance)
    |> J.objectCodec
    |> J.named "HostSnapshot"

let bindingSnapshot: J.Codec<BindingSnapshot> =
    J.record (fun provider model reasoning_effort tools permission_mode ->
        {
            provider = provider
            model = model
            reasoning_effort = reasoning_effort
            tools = tools
            permission_mode = permission_mode
        })
    |> J.opt "provider" J.string (fun (x: BindingSnapshot) -> x.provider)
    |> J.req "model" J.string _.model
    |> J.opt "reasoning_effort" J.string _.reasoning_effort
    |> J.req "tools" (J.list J.string) _.tools
    |> J.req "permission_mode" sessionPermissionMode _.permission_mode
    |> J.objectCodec
    |> J.named "BindingSnapshot"

let contextSnapshot: J.Codec<ContextSnapshot> =
    J.record (fun estimated_tokens window_tokens ->
        {
            estimated_tokens = estimated_tokens
            window_tokens = window_tokens
        })
    |> J.opt "estimated_tokens" J.int64 (fun (x: ContextSnapshot) -> x.estimated_tokens)
    |> J.req "window_tokens" J.int64 _.window_tokens
    |> J.objectCodec
    |> J.named "ContextSnapshot"

let questionKind =
    [ QuestionKind.Prompt; QuestionKind.Approval ]
    |> List.map (fun value -> value, value.key)
    |> J.enumeration

let questionSnapshot: J.Codec<QuestionSnapshot> =
    J.record (fun id kind text options ->
        {
            id = id
            kind = kind
            text = text
            options = options
        })
    |> J.req "id" J.string (fun (x: QuestionSnapshot) -> x.id)
    |> J.req "kind" questionKind _.kind
    |> J.req "text" J.string _.text
    |> J.req "options" (J.list J.string) _.options
    |> J.objectCodec
    |> J.named "QuestionSnapshot"

let todoItemSnapshot: J.Codec<TodoItemSnapshot> =
    J.record (fun title status -> { title = title; status = status })
    |> J.req "title" J.string (fun (x: TodoItemSnapshot) -> x.title)
    |> J.req
        "status"
        (TodoStatus.values
         |> List.map (fun status -> status, status.key)
         |> J.enumeration)
        _.status
    |> J.objectCodec
    |> J.named "TodoItemSnapshot"

let snapshotAccess =
    [ SnapshotAccess.ReadOnly; SnapshotAccess.ReadWrite ]
    |> List.map (fun value -> value, value.key)
    |> J.enumeration

let snapshotWorktreeState =
    [
        SnapshotWorktreeState.Creating
        SnapshotWorktreeState.Active
        SnapshotWorktreeState.Sealed
        SnapshotWorktreeState.ReclaimPending
        SnapshotWorktreeState.Reclaimed
    ]
    |> List.map (fun value -> value, value.key)
    |> J.enumeration

let workspaceSnapshot: J.Codec<WorkspaceSnapshot> =
    let noneCase, writeNone =
        J.record () |> J.case "none" (fun () -> WorkspaceSnapshot.None)

    let dirCase, writeDir =
        J.record (fun path access -> (path, access))
        |> J.req "path" J.string (fun (path, _) -> path)
        |> J.req "access" snapshotAccess (fun (_, access) -> access)
        |> J.case "dir" WorkspaceSnapshot.Dir

    let worktreeCase, writeWorktree =
        J.record (fun path worktree_id repo_root base_commit state diff_summary access ->
            (path, worktree_id, repo_root, base_commit, state, diff_summary, access))
        |> J.req "path" J.string (fun (path, _, _, _, _, _, _) -> path)
        |> J.req "worktree_id" J.string (fun (_, worktree_id, _, _, _, _, _) -> worktree_id)
        |> J.req "repo_root" J.string (fun (_, _, repo_root, _, _, _, _) -> repo_root)
        |> J.req "base_commit" J.string (fun (_, _, _, base_commit, _, _, _) -> base_commit)
        |> J.req "state" snapshotWorktreeState (fun (_, _, _, _, state, _, _) -> state)
        |> J.opt "diff_summary" J.string (fun (_, _, _, _, _, diff_summary, _) -> diff_summary)
        |> J.req "access" snapshotAccess (fun (_, _, _, _, _, _, access) -> access)
        |> J.case "worktree" WorkspaceSnapshot.Worktree

    J.tagged "kind" [ noneCase; dirCase; worktreeCase ] (function
        | WorkspaceSnapshot.None -> writeNone ()
        | WorkspaceSnapshot.Dir(path, access) -> writeDir (path, access)
        | WorkspaceSnapshot.Worktree(path, worktree_id, repo_root, base_commit, state, diff_summary, access) ->
            writeWorktree (path, worktree_id, repo_root, base_commit, state, diff_summary, access))
    |> J.named "WorkspaceSnapshot"

let sessionDetail: J.Codec<SessionDetail> =
    J.record
        (fun
            instance
            revision
            session
            group_id
            selector
            title
            preview
            parent
            root
            profile
            workspace
            head
            state
            stepping
            question
            todos
            binding
            budget_limit
            tokens_charged
            context ->
            {
                instance = instance
                revision = revision
                session = session
                group_id = group_id
                selector = selector
                title = title
                preview = preview
                parent = parent
                root = root
                profile = profile
                workspace = workspace
                head = head
                state = state
                stepping = stepping
                question = question
                todos = todos
                binding = binding
                budget_limit = budget_limit
                tokens_charged = tokens_charged
                context = context
            })
    |> J.req "instance" J.string (fun (x: SessionDetail) -> x.instance)
    |> J.req "revision" nonnegative _.revision
    |> J.req "session" J.string _.session
    |> J.opt "group_id" J.string _.group_id
    |> J.req "selector" J.string _.selector
    |> J.opt "title" J.string _.title
    |> J.req "preview" J.string _.preview
    |> J.opt "parent" J.string _.parent
    |> J.req "root" J.string _.root
    |> J.opt "profile" J.string _.profile
    |> J.req "workspace" workspaceSnapshot _.workspace
    |> J.opt "head" J.string _.head
    |> J.req "state" sessionRunState _.state
    |> J.req "stepping" J.bool _.stepping
    |> J.opt "question" questionSnapshot _.question
    |> J.opt "todos" (J.list todoItemSnapshot) _.todos
    |> J.req "binding" bindingSnapshot _.binding
    |> J.opt "budget_limit" J.int64 _.budget_limit
    |> J.req "tokens_charged" J.int64 _.tokens_charged
    |> J.req "context" contextSnapshot _.context
    |> J.objectCodec
    |> J.named "SessionDetail"


let sessionSummary: J.Codec<SessionSummary> =
    J.record (fun session group_id selector title preview parent state workspace ->
        {
            session = session
            group_id = group_id
            selector = selector
            title = title
            preview = preview
            parent = parent
            state = state
            workspace = workspace
        })
    |> J.req "session" J.string (fun (x: SessionSummary) -> x.session)
    |> J.opt "group_id" J.string _.group_id
    |> J.req "selector" J.string _.selector
    |> J.opt "title" displayText _.title
    |> J.req "preview" displayText _.preview
    |> J.opt "parent" J.string _.parent
    |> J.req "state" sessionRunState _.state
    |> J.req "workspace" workspaceSnapshot _.workspace
    |> J.objectCodec
    |> J.named "SessionSummary"

let sessionListEntry: J.Codec<SessionListEntry> =
    J.record (fun snapshot activity priority last_activity ->
        {
            snapshot = snapshot
            activity = activity
            priority = priority
            last_activity = last_activity
        })
    |> J.req "summary" sessionSummary (fun (x: SessionListEntry) -> x.snapshot)
    |> J.req "activity" displayText _.activity
    |> J.req "priority" J.int64 _.priority
    |> J.req "last_activity" J.int64 _.last_activity
    |> J.objectCodec
    |> J.named "SessionListEntry"

let sessionPage: J.Codec<SessionPage> =
    let entries =
        J.list sessionListEntry
        |> J.imap (fun rows -> rows, None) fst
        |> J.withCompactBytes snd

    J.record (fun (rows, encoded) cursor -> SessionPage(rows, cursor, encoded))
    |> J.req "entries" entries (fun (x: SessionPage) -> x.entries, x.EncodedEntries)
    |> J.opt "cursor" J.string _.cursor
    |> J.objectCodec
    |> J.named "SessionPage"

let capabilityEntry: J.Codec<CapabilityEntry> =
    J.record (fun name description description_truncated source selected ->
        {
            name = name
            description = description
            description_truncated = description_truncated
            source = source
            selected = selected
        })
    |> J.req "name" J.string (fun (x: CapabilityEntry) -> x.name)
    |> J.req "description" J.string _.description
    |> J.opt "description_truncated" J.bool _.description_truncated
    |> J.req "source" J.string _.source
    |> J.req "selected" J.bool _.selected
    |> J.objectCodec
    |> J.named "CapabilityEntry"

let capabilityPage: J.Codec<CapabilityPage> =
    J.record (fun session entries cursor tools -> session, entries, cursor, tools)
    |> J.opt "session_id" identity (fun (session, _, _, _) -> session)
    |> J.req "entries" (J.list capabilityEntry) (fun (_, entries, _, _) -> entries)
    |> J.opt "cursor" J.string (fun (_, _, cursor, _) -> cursor)
    |> J.opt "inherited_tools" toolNames (fun (_, _, _, tools) -> tools)
    |> J.objectCodec
    |> J.exclusiveFields "session_id" "inherited_tools" (fun (session, _, _, tools) -> session.IsSome && tools.IsSome)
    |> J.imap
        (function
        | Some session, entries, cursor, _ -> CapabilityPage.Session(session, entries, cursor)
        | None, entries, cursor, tools -> CapabilityPage.Draft(entries, cursor, tools))
        (fun page -> page.session_id, page.entries, page.cursor, page.inherited_tools)
    |> J.named "CapabilityPage"

let profile: J.Codec<Profile> =
    J.record (fun name display_name provider model reasoning_effort permission_mode tools raw_prompt system_prompt ->
        {
            name = name
            display_name = display_name
            provider = provider
            model = model
            reasoning_effort = reasoning_effort
            permission_mode = permission_mode
            tools = tools
            raw_prompt = raw_prompt
            system_prompt = system_prompt
        })
    |> J.req "name" profileName (fun (x: Profile) -> x.name)
    |> J.opt "display_name" identity _.display_name
    |> J.opt "provider" identity _.provider
    |> J.opt "model" identity _.model
    |> J.opt "reasoning_effort" identity _.reasoning_effort
    |> J.opt "permission_mode" sessionPermissionMode _.permission_mode
    |> J.opt "tools" toolNames _.tools
    |> J.opt "raw_prompt" J.bool _.raw_prompt
    |> J.req "system_prompt" (J.utf8String ClientLimits.maxInstructionsUtf8Bytes) _.system_prompt
    |> J.objectCodec
    |> J.named "Profile"

let profileRequest: J.Codec<ProfileRequest> =
    let listCase, writeList =
        J.record () |> J.case "list" (fun () -> ProfileRequest.List)

    let getCase, writeGet =
        J.record (fun name -> name)
        |> J.req "name" ProfileName.codec id
        |> J.case "get" ProfileRequest.Get

    let saveCase, writeSave =
        J.record (fun profile -> profile)
        |> J.req "profile" profile id
        |> J.case "save" ProfileRequest.Save

    let deleteCase, writeDelete =
        J.record (fun name -> name)
        |> J.req "name" ProfileName.codec id
        |> J.case "delete" ProfileRequest.Delete

    J.tagged "kind" [ listCase; getCase; saveCase; deleteCase ] (function
        | ProfileRequest.List -> writeList ()
        | ProfileRequest.Get name -> writeGet name
        | ProfileRequest.Save profile -> writeSave profile
        | ProfileRequest.Delete name -> writeDelete name)
    |> J.named "ProfileRequest"

let profileReply: J.Codec<ProfileReply> =
    let listedCase, writeListed =
        J.record (fun names -> names)
        |> J.req "names" (J.list profileName) id
        |> J.case "listed" ProfileReply.Listed

    let foundCase, writeFound =
        J.record (fun profile -> profile)
        |> J.req "profile" profile id
        |> J.case "found" ProfileReply.Found

    let savedCase, writeSaved =
        J.record (fun profile -> profile)
        |> J.req "profile" profile id
        |> J.case "saved" ProfileReply.Saved

    let deletedCase, writeDeleted =
        J.record (fun name -> name)
        |> J.req "name" J.string id
        |> J.case "deleted" ProfileReply.Deleted

    J.tagged "kind" [ listedCase; foundCase; savedCase; deletedCase ] (function
        | ProfileReply.Listed names -> writeListed names
        | ProfileReply.Found profile -> writeFound profile
        | ProfileReply.Saved profile -> writeSaved profile
        | ProfileReply.Deleted name -> writeDeleted name)
    |> J.named "ProfileReply"

let groupOrder =
    [ GroupOrder.Parallel; GroupOrder.Serial ]
    |> List.map (fun value -> value, value.key)
    |> J.enumeration

let groupWorkspace =
    [
        GroupWorkspace.None
        GroupWorkspace.DirRo
        GroupWorkspace.DirRw
        GroupWorkspace.Worktree
    ]
    |> List.map (fun value -> value, value.key)
    |> J.enumeration

let groupPresetMember: J.Codec<GroupPresetMember> =
    J.record (fun handle role_prompt profile is_coordinator workspace provider model reasoning_effort ->
        ({

            handle = handle
            role_prompt = role_prompt
            profile = profile
            is_coordinator = is_coordinator
            workspace = workspace
            provider = provider
            model = model
            reasoning_effort = reasoning_effort
        }
        : GroupPresetMember))
    |> J.req "handle" handleName (fun (x: GroupPresetMember) -> x.handle)
    |> J.opt "role_prompt" (boundedNonblank ClientLimits.maxInstructionsUtf8Bytes) _.role_prompt
    |> J.opt "profile" profileName _.profile
    |> J.req "is_coordinator" J.bool _.is_coordinator
    |> J.req "workspace" groupWorkspace _.workspace
    |> J.opt "provider" identity _.provider
    |> J.opt "model" identity _.model
    |> J.optDefault "reasoning_effort" Change.Keep effortChange _.reasoning_effort
    |> J.objectCodec
    |> J.named "GroupPresetMember"

let groupPreset: J.Codec<GroupPreset> =
    J.record (fun name title members ->
        {
            name = name
            title = title
            members = members
        })
    |> J.req "name" profileName (fun (x: GroupPreset) -> x.name)
    |> J.req "title" identity _.title
    |> J.req "members" (J.list groupPresetMember) _.members
    |> J.objectCodec
    |> J.named "GroupPreset"

let groupPresetRequest: J.Codec<GroupPresetRequest> =
    let listCase, writeList =
        J.record () |> J.case "list" (fun () -> GroupPresetRequest.List)

    let getCase, writeGet =
        J.record (fun name -> name)
        |> J.req "name" ProfileName.codec id
        |> J.case "get" GroupPresetRequest.Get

    let saveCase, writeSave =
        J.record (fun preset -> preset)
        |> J.req "preset" groupPreset id
        |> J.case "save" GroupPresetRequest.Save

    let saveGroupCase, writeSaveGroup =
        J.record (fun name group_id -> (name, group_id))
        |> J.req "name" ProfileName.codec (fun (name, _) -> name)
        |> J.req "group_id" identity (fun (_, group_id) -> group_id)
        |> J.case "save_group" GroupPresetRequest.SaveGroup

    let deleteCase, writeDelete =
        J.record (fun name -> name)
        |> J.req "name" ProfileName.codec id
        |> J.case "delete" GroupPresetRequest.Delete

    J.tagged "kind" [ listCase; getCase; saveCase; saveGroupCase; deleteCase ] (function
        | GroupPresetRequest.List -> writeList ()
        | GroupPresetRequest.Get name -> writeGet name
        | GroupPresetRequest.Save preset -> writeSave preset
        | GroupPresetRequest.SaveGroup(name, group_id) -> writeSaveGroup (name, group_id)
        | GroupPresetRequest.Delete name -> writeDelete name)
    |> J.tryMap GroupPresetRequest.validate id
    |> J.named "GroupPresetRequest"

let groupPresetReply: J.Codec<GroupPresetReply> =
    let listedCase, writeListed =
        J.record (fun names -> names)
        |> J.req "names" (J.list profileName) id
        |> J.case "listed" GroupPresetReply.Listed

    let foundCase, writeFound =
        J.record (fun preset -> preset)
        |> J.req "preset" groupPreset id
        |> J.case "found" GroupPresetReply.Found

    let savedCase, writeSaved =
        J.record (fun preset -> preset)
        |> J.req "preset" groupPreset id
        |> J.case "saved" GroupPresetReply.Saved

    let deletedCase, writeDeleted =
        J.record (fun name -> name)
        |> J.req "name" J.string id
        |> J.case "deleted" GroupPresetReply.Deleted

    J.tagged "kind" [ listedCase; foundCase; savedCase; deletedCase ] (function
        | GroupPresetReply.Listed names -> writeListed names
        | GroupPresetReply.Found preset -> writeFound preset
        | GroupPresetReply.Saved preset -> writeSaved preset
        | GroupPresetReply.Deleted name -> writeDeleted name)
    |> J.named "GroupPresetReply"

let inlineAgentSpec: J.Codec<InlineAgentSpec> =
    J.record (fun handle prompt profile coordinator workspace workdir provider model effort ->
        handle, prompt, profile, coordinator, workspace, workdir, provider, model, effort)
    |> J.req "handle" handleName (fun (handle, _, _, _, _, _, _, _, _) -> handle)
    |> J.opt
        "role_prompt"
        (boundedNonblank ClientLimits.maxInstructionsUtf8Bytes)
        (fun (_, prompt, _, _, _, _, _, _, _) -> prompt)
    |> J.opt "profile" profileName (fun (_, _, profile, _, _, _, _, _, _) -> profile)
    |> J.req "is_coordinator" J.bool (fun (_, _, _, coordinator, _, _, _, _, _) -> coordinator)
    |> J.req "workspace" groupWorkspace (fun (_, _, _, _, workspace, _, _, _, _) -> workspace)
    |> J.opt "workdir" AbsolutePath.codec (fun (_, _, _, _, _, workdir, _, _, _) -> workdir)
    |> J.opt "provider" identity (fun (_, _, _, _, _, _, provider, _, _) -> provider)
    |> J.opt "model" identity (fun (_, _, _, _, _, _, _, model, _) -> model)
    |> J.optDefault "reasoning_effort" Change.Keep effortChange (fun (_, _, _, _, _, _, _, _, effort) -> effort)
    |> J.objectCodec
    |> J.objectVariants
        [
            [ "workspace", [ GroupWorkspace.None.key ] ], [], [ "workdir" ]
            [
                "workspace",
                [
                    GroupWorkspace.DirRo.key
                    GroupWorkspace.DirRw.key
                    GroupWorkspace.Worktree.key
                ]
            ],
            [ "workdir" ],
            []
        ]
    |> J.tryMap
        (fun (handle, prompt, profile, coordinator, workspace, workdir, provider, model, effort) ->
            InlineWorkspace.create workspace workdir
            |> Result.map (fun workspace ->
                {
                    handle = handle
                    role_prompt = prompt
                    profile = profile
                    is_coordinator = coordinator
                    workspace = workspace
                    provider = provider
                    model = model
                    reasoning_effort = effort
                }))
        (fun spec ->
            spec.handle,
            spec.role_prompt,
            spec.profile,
            spec.is_coordinator,
            spec.workspace.kind,
            spec.workspace.directory,
            spec.provider,
            spec.model,
            spec.reasoning_effort)
    |> J.named "InlineAgentSpec"

let groupMemberSpec: J.Codec<GroupMemberSpec> =
    let existingSessionCase, writeExistingSession =
        J.record (fun session_id handle is_coordinator -> (session_id, handle, is_coordinator))
        |> J.req "session_id" identity (fun (session_id, _, _) -> session_id)
        |> J.opt "handle" handleName (fun (_, handle, _) -> handle)
        |> J.req "is_coordinator" J.bool (fun (_, _, is_coordinator) -> is_coordinator)
        |> J.case "existing_session" GroupMemberSpec.ExistingSession

    let inlineAgentCase, writeInlineAgent =
        J.record (fun spec -> spec)
        |> J.req "spec" inlineAgentSpec id
        |> J.case "inline_agent" GroupMemberSpec.InlineAgent

    J.tagged "kind" [ existingSessionCase; inlineAgentCase ] (function
        | GroupMemberSpec.ExistingSession(session_id, handle, is_coordinator) ->
            writeExistingSession (session_id, handle, is_coordinator)
        | GroupMemberSpec.InlineAgent spec -> writeInlineAgent spec)
    |> J.named "GroupMemberSpec"

let groupMember: J.Codec<GroupMember> =
    J.record
        (fun session_id handle is_coordinator worktree_id workspace muted state pending_wakes turn_active question ->
            {
                session_id = session_id
                handle = handle
                is_coordinator = is_coordinator
                worktree_id = worktree_id
                workspace = workspace
                muted = muted
                state = state
                pending_wakes = pending_wakes
                turn_active = turn_active
                question = question
            })
    |> J.req "session_id" J.string (fun (x: GroupMember) -> x.session_id)
    |> J.req "handle" J.string _.handle
    |> J.req "is_coordinator" J.bool _.is_coordinator
    |> J.opt "worktree_id" J.string _.worktree_id
    |> J.req "workspace" groupWorkspace _.workspace
    |> J.req "muted" J.bool _.muted
    |> J.opt "state" sessionRunState _.state
    |> J.req "pending_wakes" J.int _.pending_wakes
    |> J.opt "turn_active" J.bool _.turn_active
    |> J.opt "question" questionSnapshot _.question
    |> J.objectCodec
    |> J.named "GroupMember"

let groupSnapshot: J.Codec<GroupSnapshot> =
    J.record (fun group_id title archived created_at updated_at latest_seq members ->
        {
            group_id = group_id
            title = title
            archived = archived
            created_at = created_at
            updated_at = updated_at
            latest_seq = latest_seq
            members = members
        })
    |> J.req "group_id" J.string (fun (x: GroupSnapshot) -> x.group_id)
    |> J.req "title" J.string _.title
    |> J.req "archived" J.bool _.archived
    |> J.req "created_at" J.int64 _.created_at
    |> J.req "updated_at" J.int64 _.updated_at
    |> J.req "latest_seq" J.int64 _.latest_seq
    |> J.req "members" (J.list groupMember) _.members
    |> J.objectCodec
    |> J.named "GroupSnapshot"

let groupSummary: J.Codec<GroupSummary> =
    J.record (fun group_id title archived member_count updated_at ->
        {
            group_id = group_id
            title = title
            archived = archived
            member_count = member_count
            updated_at = updated_at
        })
    |> J.req "group_id" identity (fun (x: GroupSummary) -> x.group_id)
    |> J.req "title" displayText _.title
    |> J.req "archived" J.bool _.archived
    |> J.req "member_count" nonnegative _.member_count
    |> J.req "updated_at" J.int64 _.updated_at
    |> J.objectCodec
    |> J.named "GroupSummary"

let groupDispatch: J.Codec<GroupDispatch> =
    let noteOnlyCase, writeNoteOnly =
        J.record () |> J.case "note_only" (fun () -> GroupDispatch.NoteOnly)

    let coordinatorCase, writeCoordinator =
        J.record () |> J.case "coordinator" (fun () -> GroupDispatch.Coordinator)

    let allCase, writeAll =
        J.record (fun order -> order)
        |> J.req "order" groupOrder id
        |> J.case "all" GroupDispatch.All

    let handlesCase, writeHandles =
        J.record (fun handles order -> (handles, order))
        |> J.req
            "handles"
            (J.arrayLength 1 System.Int32.MaxValue handleName
             |> J.refine
             |> J.imap Array.toList List.toArray)
            (fun (handles, _) -> handles)
        |> J.req "order" groupOrder (fun (_, order) -> order)
        |> J.case "handles" GroupDispatch.Handles

    J.tagged "kind" [ noteOnlyCase; coordinatorCase; allCase; handlesCase ] (function
        | GroupDispatch.NoteOnly -> writeNoteOnly ()
        | GroupDispatch.Coordinator -> writeCoordinator ()
        | GroupDispatch.All order -> writeAll order
        | GroupDispatch.Handles(handles, order) -> writeHandles (handles, order))
    |> J.named "GroupDispatch"

let groupMessage: J.Codec<GroupMessage> =
    J.record (fun group seq id kind session handle content created ->
        group, seq, id, kind, session, handle, content, created)
    |> J.req "group_id" J.string (fun (group, _, _, _, _, _, _, _) -> group)
    |> J.req "seq" J.int64 (fun (_, seq, _, _, _, _, _, _) -> seq)
    |> J.req "id" J.string (fun (_, _, id, _, _, _, _, _) -> id)
    |> J.req "sender_kind" J.string (fun (_, _, _, kind, _, _, _, _) -> kind)
    |> J.opt "session_id" identity (fun (_, _, _, _, session, _, _, _) -> session)
    |> J.req "handle" J.string (fun (_, _, _, _, _, handle, _, _) -> handle)
    |> J.req "content" J.string (fun (_, _, _, _, _, _, content, _) -> content)
    |> J.req "created_at" J.int64 (fun (_, _, _, _, _, _, _, created) -> created)
    |> J.objectCodec
    |> J.objectVariants
        [
            [ "sender_kind", [ "user" ]; "handle", [ GroupSender.User.handle ] ], [], [ "session_id" ]
            [ "sender_kind", [ "system" ]; "handle", [ GroupSender.System.handle ] ], [], [ "session_id" ]
            [ "sender_kind", [ "agent" ] ], [ "session_id" ], []
        ]
    |> J.tryMap
        (fun (group, seq, id, kind, session, handle, content, created) ->
            let sender =
                match kind, session with
                | "user", None when handle = GroupSender.User.handle -> Ok GroupSender.User
                | "system", None when handle = GroupSender.System.handle -> Ok GroupSender.System
                | "agent", Some session ->
                    GroupHandle.tryCreate handle
                    |> Result.map (fun handle -> GroupSender.Agent(session, handle))
                | _ -> Error "invalid sender_kind, session_id or handle combination."

            sender
            |> Result.map (fun sender ->
                {
                    group_id = group
                    seq = seq
                    id = id
                    sender = sender
                    content = content
                    created_at = created
                }))
        (fun row ->
            let kind =
                match row.sender with
                | GroupSender.User -> "user"
                | GroupSender.System -> "system"
                | GroupSender.Agent _ -> "agent"

            row.group_id, row.seq, row.id, kind, row.sender.sessionId, row.sender.handle, row.content, row.created_at)
    |> J.named "GroupMessage"

let groupHistory: J.Codec<GroupHistory> =
    J.record (fun group_id messages next_after ->
        {
            group_id = group_id
            messages = messages
            next_after = next_after
        })
    |> J.req "group_id" J.string (fun (x: GroupHistory) -> x.group_id)
    |> J.req "messages" (J.list groupMessage) _.messages
    |> J.opt "next_after" J.int64 _.next_after
    |> J.objectCodec
    |> J.named "GroupHistory"

let groupMemberEdit: J.Codec<GroupMemberEdit> =
    let removeCase, writeRemove =
        J.record (fun session_id -> session_id)
        |> J.req "session_id" identity id
        |> J.case "remove" GroupMemberEdit.Remove

    let setMutedCase, writeSetMuted =
        J.record (fun session_id muted -> (session_id, muted))
        |> J.req "session_id" identity (fun (session_id, _) -> session_id)
        |> J.req "muted" J.bool (fun (_, muted) -> muted)
        |> J.case "set_muted" GroupMemberEdit.SetMuted

    J.tagged "kind" [ removeCase; setMutedCase ] (function
        | GroupMemberEdit.Remove session_id -> writeRemove session_id
        | GroupMemberEdit.SetMuted(session_id, muted) -> writeSetMuted (session_id, muted))
    |> J.named "GroupMemberEdit"

let groupCoordinatorChange =
    let keep, writeKeep =
        J.record () |> J.case "keep" (fun () -> GroupCoordinatorChange.Keep)

    let clear, writeClear =
        J.record () |> J.case "clear" (fun () -> GroupCoordinatorChange.Clear)

    let set, writeSet =
        J.record id
        |> J.req "session_id" identity id
        |> J.case "set" GroupCoordinatorChange.Set

    J.tagged "kind" [ keep; clear; set ] (function
        | GroupCoordinatorChange.Keep -> writeKeep ()
        | GroupCoordinatorChange.Clear -> writeClear ()
        | GroupCoordinatorChange.Set id -> writeSet id)

let groupEdit: J.Codec<GroupEdit> =
    J.record (fun title coordinator archived additions members ->
        {
            title = title
            coordinator = coordinator
            archived = archived
            additions = additions
            members = members
        })
    |> J.opt "title" identity (fun (x: GroupEdit) -> x.title)
    |> J.req "coordinator" groupCoordinatorChange _.coordinator
    |> J.opt "archived" J.bool _.archived
    |> J.req "additions" (J.list groupMemberSpec) _.additions
    |> J.req "members" (J.list groupMemberEdit) _.members
    |> J.objectCodec
    |> J.named "GroupEdit"

let groupRequest: J.Codec<GroupRequest> =
    let listCase, writeList =
        J.record (fun query cursor -> query, cursor)
        |> J.opt "query" J.string fst
        |> J.opt "cursor" identity snd
        |> J.case "list" GroupRequest.List

    let createCase, writeCreate =
        J.record (fun title members -> (title, members))
        |> J.req "title" identity (fun (title, _) -> title)
        |> J.req "members" (J.list groupMemberSpec) (fun (_, members) -> members)
        |> J.case "create" GroupRequest.Create

    let createFromPresetCase, writeCreateFromPreset =
        J.record (fun name workdir -> (name, workdir))
        |> J.req "name" ProfileName.codec (fun (name, _) -> name)
        |> J.req "workdir" AbsolutePath.codec (fun (_, workdir) -> workdir)
        |> J.case "create_from_preset" GroupRequest.CreateFromPreset

    let editCase, writeEdit =
        J.record (fun group_id changes -> (group_id, changes))
        |> J.req "group_id" identity (fun (group_id, _) -> group_id)
        |> J.req "changes" groupEdit (fun (_, changes) -> changes)
        |> J.case "edit" GroupRequest.Edit

    let deleteCase, writeDelete =
        J.record (fun group_id -> group_id)
        |> J.req "group_id" identity id
        |> J.case "delete" GroupRequest.Delete

    let postCase, writePost =
        J.record (fun group_id content dispatch -> (group_id, content, dispatch))
        |> J.req "group_id" identity (fun (group_id, _, _) -> group_id)
        |> J.req "content" (boundedNonblank (int GroupLimits.maximumContentBytes)) (fun (_, content, _) -> content)
        |> J.req "dispatch" groupDispatch (fun (_, _, dispatch) -> dispatch)
        |> J.case "post" GroupRequest.Post

    let continueCase, writeContinue =
        J.record (fun group_id -> group_id)
        |> J.req "group_id" identity id
        |> J.case "continue" GroupRequest.Continue

    let historyCase, writeHistory =
        J.record (fun group_id after -> (group_id, after))
        |> J.req "group_id" identity (fun (group_id, _) -> group_id)
        |> J.opt "after" nonnegative (fun (_, after) -> after)
        |> J.case "history" GroupRequest.History

    let subscribeCase, writeSubscribe =
        J.record (fun group_id -> group_id)
        |> J.opt "group_id" identity id
        |> J.case "subscribe" GroupRequest.Subscribe

    J.tagged
        "kind"
        [
            listCase
            createCase
            createFromPresetCase
            editCase
            deleteCase
            postCase
            continueCase
            historyCase
            subscribeCase
        ]
        (function
         | GroupRequest.List(query, cursor) -> writeList (query, cursor)
         | GroupRequest.Create(title, members) -> writeCreate (title, members)
         | GroupRequest.CreateFromPreset(name, workdir) -> writeCreateFromPreset (name, workdir)
         | GroupRequest.Edit(group_id, changes) -> writeEdit (group_id, changes)
         | GroupRequest.Delete group_id -> writeDelete group_id
         | GroupRequest.Post(group_id, content, dispatch) -> writePost (group_id, content, dispatch)
         | GroupRequest.Continue group_id -> writeContinue group_id
         | GroupRequest.History(group_id, after) -> writeHistory (group_id, after)
         | GroupRequest.Subscribe group_id -> writeSubscribe group_id)
    |> J.tryMap GroupRequest.validate id
    |> J.named "GroupRequest"

let groupReply: J.Codec<GroupReply> =
    let listedCase, writeListed =
        J.record (fun groups next_cursor -> (groups, next_cursor))
        |> J.req "groups" (J.list groupSummary) (fun (groups, _) -> groups)
        |> J.opt "next_cursor" identity (fun (_, next_cursor) -> next_cursor)
        |> J.case "listed" GroupReply.Listed

    let savedCase, writeSaved =
        J.record id |> J.req "group_id" J.string id |> J.case "saved" GroupReply.Saved

    let deletedCase, writeDeleted =
        J.record (fun group_id -> group_id)
        |> J.req "group_id" J.string id
        |> J.case "deleted" GroupReply.Deleted

    let postedCase, writePosted =
        J.record (fun message -> message)
        |> J.req "message" groupMessage id
        |> J.case "posted" GroupReply.Posted

    let continuedCase, writeContinued =
        J.record (fun group_id -> group_id)
        |> J.req "group_id" J.string id
        |> J.case "continued" GroupReply.Continued

    let historyCase, writeHistory =
        J.record (fun page -> page)
        |> J.req "page" groupHistory id
        |> J.case "history" GroupReply.History

    let subscribedCase, writeSubscribed =
        J.record (fun snapshot -> snapshot)
        |> J.opt "snapshot" groupSnapshot id
        |> J.case "subscribed" GroupReply.Subscribed

    J.tagged
        "kind"
        [
            listedCase
            savedCase
            deletedCase
            postedCase
            continuedCase
            historyCase
            subscribedCase
        ]
        (function
         | GroupReply.Listed(groups, next_cursor) -> writeListed (groups, next_cursor)
         | GroupReply.Saved group -> writeSaved group
         | GroupReply.Deleted group_id -> writeDeleted group_id
         | GroupReply.Posted message -> writePosted message
         | GroupReply.Continued group_id -> writeContinued group_id
         | GroupReply.History page -> writeHistory page
         | GroupReply.Subscribed snapshot -> writeSubscribed snapshot)
    |> J.named "GroupReply"

let worktreeStatus =
    [
        WorktreeStatus.Creating
        WorktreeStatus.Active
        WorktreeStatus.Clean
        WorktreeStatus.Merged
        WorktreeStatus.Dirty
        WorktreeStatus.Unmerged
        WorktreeStatus.Missing
        WorktreeStatus.Reclaimed
        WorktreeStatus.Foreign
    ]
    |> List.map (fun value -> value, value.key)
    |> J.enumeration

let worktreeSnapshot: J.Codec<WorktreeSnapshot> =
    J.record
        (fun
            id
            owner_session
            owner_title
            repo_root
            path
            base_commit
            state
            status
            ahead_commits
            borrowers
            diff_summary
            created_at
            updated_at ->
            {
                id = id
                owner_session = owner_session
                owner_title = owner_title
                repo_root = repo_root
                path = path
                base_commit = base_commit
                state = state
                status = status
                ahead_commits = ahead_commits
                borrowers = borrowers
                diff_summary = diff_summary
                created_at = created_at
                updated_at = updated_at
            })
    |> J.req "id" J.string (fun (x: WorktreeSnapshot) -> x.id)
    |> J.opt "owner_session" J.string _.owner_session
    |> J.opt "owner_title" J.string _.owner_title
    |> J.req "repo_root" J.string _.repo_root
    |> J.req "path" J.string _.path
    |> J.req "base_commit" J.string _.base_commit
    |> J.req "state" snapshotWorktreeState _.state
    |> J.req "status" worktreeStatus _.status
    |> J.opt "ahead_commits" J.int _.ahead_commits
    |> J.req "borrowers" J.int _.borrowers
    |> J.opt "diff_summary" J.string _.diff_summary
    |> J.req "created_at" J.int64 _.created_at
    |> J.req "updated_at" J.int64 _.updated_at
    |> J.objectCodec
    |> J.named "WorktreeSnapshot"

let worktreeRequest: J.Codec<WorktreeRequest> =
    let listCase, writeList =
        J.record (fun cursor page_size -> (cursor, page_size))
        |> J.opt "cursor" identity (fun (cursor, _) -> cursor)
        |> J.opt "page_size" (sizedPage 100) (fun (_, page_size) -> page_size)
        |> J.case "list" WorktreeRequest.List

    let applyCase, writeApply =
        J.record (fun worktree_id target_dir reclaim -> (worktree_id, target_dir, reclaim))
        |> J.req "worktree_id" WorktreeId.codec (fun (worktree_id, _, _) -> worktree_id)
        |> J.req "target_dir" (J.utf8String 4096 |> AbsolutePath.refine) (fun (_, target_dir, _) -> target_dir)
        |> J.req "reclaim" J.bool (fun (_, _, reclaim) -> reclaim)
        |> J.case "apply" WorktreeRequest.Apply

    let reclaimCase, writeReclaim =
        J.record (fun worktree_id -> worktree_id)
        |> J.req "worktree_id" WorktreeId.codec id
        |> J.case "reclaim" WorktreeRequest.Reclaim

    let pruneCase, writePrune =
        J.record (fun all_sealed -> all_sealed)
        |> J.req "all_sealed" J.bool id
        |> J.case "prune" WorktreeRequest.Prune

    J.tagged "kind" [ listCase; applyCase; reclaimCase; pruneCase ] (function
        | WorktreeRequest.List(cursor, page_size) -> writeList (cursor, page_size)
        | WorktreeRequest.Apply(worktree_id, target_dir, reclaim) -> writeApply (worktree_id, target_dir, reclaim)
        | WorktreeRequest.Reclaim worktree_id -> writeReclaim worktree_id
        | WorktreeRequest.Prune all_sealed -> writePrune all_sealed)
    |> J.named "WorktreeRequest"

let worktreePruneFailure: J.Codec<WorktreePruneFailure> =
    J.record (fun worktree_id reason ->
        {
            worktree_id = worktree_id
            reason = reason
        })
    |> J.req "worktree_id" J.string (fun (x: WorktreePruneFailure) -> x.worktree_id)
    |> J.req "reason" J.string _.reason
    |> J.objectCodec
    |> J.named "WorktreePruneFailure"

let worktreeReply: J.Codec<WorktreeReply> =
    let listedCase, writeListed =
        J.record (fun worktrees cursor -> (worktrees, cursor))
        |> J.req "worktrees" (J.list worktreeSnapshot) (fun (worktrees, _) -> worktrees)
        |> J.opt "cursor" J.string (fun (_, cursor) -> cursor)
        |> J.case "listed" WorktreeReply.Listed

    let appliedCase, writeApplied =
        J.record (fun worktree target_dir stat -> (worktree, target_dir, stat))
        |> J.req "worktree" worktreeSnapshot (fun (worktree, _, _) -> worktree)
        |> J.req "target_dir" J.string (fun (_, target_dir, _) -> target_dir)
        |> J.req "stat" J.string (fun (_, _, stat) -> stat)
        |> J.case "applied" WorktreeReply.Applied

    let reclaimedCase, writeReclaimed =
        J.record (fun worktree -> worktree)
        |> J.req "worktree" worktreeSnapshot id
        |> J.case "reclaimed" WorktreeReply.Reclaimed

    let prunedCase, writePruned =
        J.record (fun reclaimed_ids skipped_ids failed -> (reclaimed_ids, skipped_ids, failed))
        |> J.req "reclaimed_ids" (J.list J.string) (fun (reclaimed_ids, _, _) -> reclaimed_ids)
        |> J.req "skipped_ids" (J.list J.string) (fun (_, skipped_ids, _) -> skipped_ids)
        |> J.req "failed" (J.list worktreePruneFailure) (fun (_, _, failed) -> failed)
        |> J.case "pruned" WorktreeReply.Pruned

    J.tagged "kind" [ listedCase; appliedCase; reclaimedCase; prunedCase ] (function
        | WorktreeReply.Listed(worktrees, cursor) -> writeListed (worktrees, cursor)
        | WorktreeReply.Applied(worktree, target_dir, stat) -> writeApplied (worktree, target_dir, stat)
        | WorktreeReply.Reclaimed worktree -> writeReclaimed worktree
        | WorktreeReply.Pruned(reclaimed_ids, skipped_ids, failed) -> writePruned (reclaimed_ids, skipped_ids, failed))
    |> J.named "WorktreeReply"

let sessionSetup: J.Codec<SessionSetup> =
    J.record
        (fun workdir provider model reasoning_effort instructions profile raw_prompt tools permission_mode max_budget ->
            {
                workdir = workdir
                provider = provider
                model = model
                reasoning_effort = reasoning_effort
                instructions = instructions
                profile = profile
                raw_prompt = raw_prompt
                tools = tools
                permission_mode = permission_mode
                max_budget = max_budget
            })
    |> J.opt "workdir" AbsolutePath.codec (fun (x: SessionSetup) -> x.workdir)
    |> J.opt "provider" identity _.provider
    |> J.opt "model" identity _.model
    |> J.optDefault "reasoning_effort" Change.Keep effortChange _.reasoning_effort
    |> J.opt "instructions" (J.utf8String ClientLimits.maxInstructionsUtf8Bytes) _.instructions
    |> J.opt "profile" profileName _.profile
    |> J.opt "raw_prompt" J.bool _.raw_prompt
    |> J.opt "tools" toolNames _.tools
    |> J.opt "permission_mode" sessionPermissionMode _.permission_mode
    |> J.opt "max_budget" positive _.max_budget
    |> J.objectCodec
    |> J.named "SessionSetup"

let messageTarget: J.Codec<MessageTarget> =
    let selectorCase, writeSelector =
        J.record (fun selector setup -> (selector, setup))
        |> J.req "selector" identity (fun (selector, _) -> selector)
        |> J.req "setup" sessionSetup (fun (_, setup) -> setup)
        |> J.case "selector" MessageTarget.Selector

    let sessionCase, writeSession =
        J.record (fun id -> id)
        |> J.req "id" identity id
        |> J.case "session" MessageTarget.Session

    J.tagged "kind" [ selectorCase; sessionCase ] (function
        | MessageTarget.Selector(selector, setup) -> writeSelector (selector, setup)
        | MessageTarget.Session id -> writeSession id)
    |> J.named "MessageTarget"

let renameRequest: J.Codec<RenameRequest> =
    J.record (fun session_id title ->
        {
            session_id = session_id
            title = title
        })
    |> J.req "session_id" identity (fun (x: RenameRequest) -> x.session_id)
    |> J.req "title" J.string _.title
    |> J.objectCodec
    |> J.named "RenameRequest"

let problemCode =
    [
        ProblemCode.InvalidRequest
        ProblemCode.Refused
        ProblemCode.Conflict
        ProblemCode.NotFound
        ProblemCode.ActiveSubtree
        ProblemCode.TooLarge
        ProblemCode.Unavailable
        ProblemCode.Internal
    ]
    |> List.map (fun value -> value, value.key)
    |> J.enumeration
