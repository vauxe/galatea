namespace Galatea.Server

open System
open System.Buffers
open System.IO
open System.IO.Pipelines
open System.Text
open System.Text.Json
open System.Threading
open Galatea.Core
open Galatea.Engine
open Galatea.Engine.JsonPrimitives

type HealthInfo =
    {
        protocolVersion: int
        binaryHash: string
        activeSessions: int
        draining: bool
        hasTcpListener: bool
    }

module internal Api =
    let jsonLimit = 1024 * 1024
    let mediaLimit = 10 * jsonLimit
    let responseLimit = 64 * jsonLimit

    let encode write value = writeBytes (fun w -> write w value)

    let decode read bytes =
        parseObject (ReadOnlyMemory bytes) read
        |> Result.defaultWith (JsonException >> raise)

    let private nested w name write value = fields w name (fun w -> write w value)
    let private tag w = str w "kind"
    let private kind e = getString "kind" e
    let writeError w = str w "error"
    let error e = getString "error" e

    let writeHealth w h =
        number w "protocolVersion" (int64 h.protocolVersion)
        str w "binaryHash" h.binaryHash
        number w "activeSessions" (int64 h.activeSessions)
        flag w "draining" h.draining
        flag w "hasTcpListener" h.hasTcpListener

    let health e =
        {
            protocolVersion = (property "protocolVersion" e).GetInt32()
            binaryHash = getString "binaryHash" e
            activeSessions = (property "activeSessions" e).GetInt32()
            draining = getBool "draining" e
            hasTcpListener = getBool "hasTcpListener" e
        }

    let writeModels w (models: ModelInfo list) =
        objects w "models" models (fun w m ->
            str w "name" m.name
            str w "provider" m.provider
            str w "model" m.model)

    let models e =
        getList
            "models"
            (fun m ->
                {
                    name = getString "name" m
                    provider = getString "provider" m
                    model = getString "model" m
                })
            e

    let private writeStatus w status =
        str
            w
            "status"
            (match status with
             | SessionStatus.Idle -> "idle"
             | SessionStatus.Working -> "working"
             | SessionStatus.NeedsApproval -> "needs_approval")

    let private status e =
        match getString "status" e with
        | "idle" -> SessionStatus.Idle
        | "working" -> SessionStatus.Working
        | "needs_approval" -> SessionStatus.NeedsApproval
        | _ -> invalid "Invalid session status."

    let writeSummary w (s: SessionSummary) =
        writeStatus w s.status
        nested w "meta" SessionMeta.write s.meta

    let summary e : SessionSummary =
        {
            status = status e
            meta = SessionMeta.read true (property "meta" e)
        }

    let writeSessions w sessions =
        objects w "sessions" sessions writeSummary

    let sessions e = getList "sessions" summary e

    let private validRunId (id: string) =
        if not (RunId.isValid id) then
            invalid "Invalid run ID."

        id

    let private runId e = getString "runId" e |> validRunId

    let private writeApproval w (a: ApprovalRequest) =
        str w "runId" a.runId
        str w "approvalId" a.approvalId
        str w "sessionId" a.sessionId
        str w "agentName" a.agentName
        str w "callId" a.callId
        str w "toolName" a.toolName
        str w "action" a.action
        str w "reason" a.reason

    let private approval e =
        let t name = getString name e

        {
            runId = runId e
            approvalId = t "approvalId"
            sessionId = t "sessionId"
            agentName = t "agentName"
            callId = t "callId"
            toolName = t "toolName"
            action = t "action"
            reason = t "reason"
        }

    let private writeQuestion w (q: QuestionRequest) =
        str w "questionId" q.questionId
        str w "sessionId" q.sessionId
        str w "agentName" q.agentName
        str w "prompt" q.prompt
        strings w "options" q.options

    let private question e =
        {
            questionId = getString "questionId" e
            sessionId = getString "sessionId" e
            agentName = getString "agentName" e
            prompt = getString "prompt" e
            options = getList "options" asString e
        }

    let private writeChild w (c: ActiveChildSummary) =
        str w "name" c.name
        str w "sessionId" c.sessionId
        str w "parentId" c.parentId

    let private writeProc w (p: ProcessSummary) =
        str w "procId" p.procId
        str w "launchCommand" p.launchCommand

    let private child c =
        {
            name = getString "name" c
            sessionId = getString "sessionId" c
            parentId = getString "parentId" c
        }

    let private proc p =
        {
            procId = getString "procId" p
            launchCommand = getString "launchCommand" p
        }

    let writeHistory w (h: HistorySnapshot) =
        nested w "meta" SessionMeta.write h.meta
        writeStatus w h.status
        optStr w "activeRunId" h.activeRunId
        number w "snapshotSeq" h.snapshotSeq
        optStr w "latestNote" h.latestNote
        fields w "pendingApprovals" (fun w -> h.pendingApprovals |> Map.iter (fun k -> nested w k writeApproval))

        fields w "pendingQuestions" (fun w -> h.pendingQuestions |> Map.iter (fun k -> nested w k writeQuestion))
        objects w "activeChildren" h.activeChildren writeChild
        objects w "activeProcs" h.activeProcs writeProc
        objects w "entries" h.entries Entry.write

    let history e =
        {
            meta = SessionMeta.read true (property "meta" e)
            status = status e
            activeRunId = tryGetString "activeRunId" e |> Option.map validRunId
            snapshotSeq = getInt64 "snapshotSeq" e
            latestNote = tryGetString "latestNote" e
            entries = getList "entries" Entry.read e
            activeChildren = getList "activeChildren" child e
            activeProcs = getList "activeProcs" proc e
            pendingQuestions =
                [
                    for p in (property "pendingQuestions" e).EnumerateObject() do
                        let q = question p.Value

                        if p.Name <> q.questionId then
                            invalid "Mismatched question ID."

                        yield p.Name, q
                ]
                |> Map.ofList
            pendingApprovals =
                [
                    for p in (property "pendingApprovals" e).EnumerateObject() -> p.Name, approval p.Value
                ]
                |> Map.ofList
        }

    let private taggedString w kind name text =
        tag w kind
        str w name text

    let writeCommand w command =
        let value = taggedString w

        match command with
        | SessionCommand.UserInput(t, ms) ->
            value "user" "text" t
            objects w "media" ms MediaRef.write
        | SessionCommand.NoticeInput text -> value "notice" "text" text
        | SessionCommand.Print req ->
            value "print" "text" req.prompt
            objects w "media" req.media MediaRef.write
            optStr w "jsonSchema" req.jsonSchema

            req.maxTime
            |> Option.iter (fun t -> number w "maxTimeMs" (int64 t.TotalMilliseconds))

            req.maxTokens |> Option.iter (number w "maxTokens")
            strings w "fallbackModels" req.fallbackModels
        | SessionCommand.Steer t -> value "steer" "text" t
        | SessionCommand.AnswerQuestion(id, answer) ->
            value "answer_question" "questionId" id
            str w "answer" answer
        | SessionCommand.Approve(id, d) ->
            value "approve" "approvalId" id

            match d with
            | Approve -> str w "decision" "approve"
            | Deny reason ->
                str w "decision" "deny"
                optStr w "reason" reason
        | SessionCommand.Cancel -> tag w "cancel"
        | SessionCommand.CancelRun id -> value "cancel_run" "runId" id
        | SessionCommand.Compact focus ->
            tag w "compact"
            optStr w "focus" focus
        | SessionCommand.Rewind n ->
            tag w "rewind"
            number w "toSeq" n
        | SessionCommand.Fork n ->
            tag w "fork"
            number w "cutSeq" n
        | SessionCommand.Rename t -> value "rename" "title" t
        | SessionCommand.KillProc id -> value "kill_proc" "procId" id
        | SessionCommand.Btw q -> value "btw" "question" q
        | SessionCommand.UpdateSettings settings ->
            tag w "update_settings"

            objects w "settings" settings (fun w setting ->
                let settingName = str w "setting"

                match setting with
                | Setting.Plan enabled ->
                    settingName "plan"
                    flag w "enabled" enabled
                | Setting.Model m ->
                    settingName "model"
                    str w "model" m
                | Setting.Autonomy a ->
                    settingName "autonomy"
                    str w "autonomy" (Config.autonomyName a)
                | Setting.AddDir(path, ro) ->
                    settingName "addDir"
                    str w "path" path
                    flag w "readOnly" ro)

    let command sessionId e =
        let t k = getString k e

        match kind e with
        | "user" -> SessionCommand.UserInput(t "text", getList "media" MediaRef.read e)
        | "notice" -> SessionCommand.NoticeInput(t "text")
        | "print" ->
            let limit = tryGetInt64 "maxTokens" e

            if limit |> Option.exists (fun n -> n <= 0L) then
                invalid "Invalid token limit."

            let duration ms =
                if ms <= 0L || ms >= int64 UInt32.MaxValue then
                    invalid "Invalid time limit."

                TimeSpan.FromMilliseconds(float ms)

            SessionCommand.Print
                {
                    sessionId = sessionId
                    prompt = t "text"
                    media = getList "media" MediaRef.read e
                    jsonSchema = tryGetString "jsonSchema" e
                    maxTime = tryGetInt64 "maxTimeMs" e |> Option.map duration
                    maxTokens = limit
                    fallbackModels = getList "fallbackModels" asString e
                }
        | "steer" -> SessionCommand.Steer(t "text")
        | "answer_question" -> SessionCommand.AnswerQuestion(t "questionId", t "answer")
        | "approve" ->
            let d =
                match t "decision" with
                | "approve" -> Approve
                | "deny" -> Deny(tryGetString "reason" e)
                | _ -> invalid "Invalid approval decision."

            SessionCommand.Approve(t "approvalId", d)
        | "cancel" -> SessionCommand.Cancel
        | "cancel_run" -> SessionCommand.CancelRun(runId e)
        | "compact" -> SessionCommand.Compact(tryGetString "focus" e)
        | "rewind" -> SessionCommand.Rewind(getInt64 "toSeq" e)
        | "fork" -> SessionCommand.Fork(getInt64 "cutSeq" e)
        | "rename" -> SessionCommand.Rename(t "title")
        | "kill_proc" -> SessionCommand.KillProc(t "procId")
        | "btw" -> SessionCommand.Btw(t "question")
        | "update_settings" ->
            let setting item =
                let text k = getString k item

                match text "setting" with
                | "plan" -> Setting.Plan(getBool "enabled" item)
                | "model" -> Setting.Model(text "model")
                | "autonomy" -> Setting.Autonomy(Config.parseAutonomy (text "autonomy"))
                | "addDir" -> Setting.AddDir(text "path", getBool "readOnly" item)
                | _ -> invalid "Unknown setting."

            SessionCommand.UpdateSettings(getList "settings" setting e)
        | _ -> invalid "Unknown command."

    let writeReply w =
        function
        | CommandReply.Accepted -> tag w "accepted"
        | CommandReply.Started id -> taggedString w "started" "runId" id
        | CommandReply.Refused reason -> taggedString w "refused" "reason" reason
        | CommandReply.Answer text -> taggedString w "answer" "text" text
        | CommandReply.Forked s ->
            tag w "forked"
            writeSummary w s

    let reply e =
        match kind e with
        | "accepted" -> CommandReply.Accepted
        | "started" -> CommandReply.Started(runId e)
        | "refused" -> CommandReply.Refused(getString "reason" e)
        | "answer" -> CommandReply.Answer(getString "text" e)
        | "forked" -> CommandReply.Forked(summary e)
        | _ -> invalid "Unknown command reply."

    let writeSchedules w =
        function
        | ScheduleReply.Entries entries ->
            tag w "entries"
            objects w "entries" entries ScheduleJson.writeEntry
        | ScheduleReply.Started id -> taggedString w "started" "sessionId" id
        | ScheduleReply.Refused reason -> taggedString w "refused" "reason" reason

    let schedules e =
        match kind e with
        | "entries" -> ScheduleReply.Entries(getList "entries" ScheduleJson.entry e)
        | "started" -> ScheduleReply.Started(getString "sessionId" e)
        | "refused" -> ScheduleReply.Refused(getString "reason" e)
        | _ -> invalid "Unknown schedule reply."

    let private writeRunResult w (result: RunResult) =
        str w "runId" result.runId
        number w "spentTokens" result.spentTokens

        match result.outcome with
        | Outcome.Finished t -> str w "finished" t
        | Outcome.NeedsUser t -> str w "needsUser" t
        | Outcome.Failed t -> str w "failed" t
        | Outcome.Exhausted -> flag w "exhausted" true
        | Outcome.Cancelled -> flag w "cancelled" true

    let private runResult e =
        let outcome =
            match
                tryGetString "finished" e,
                tryGetString "needsUser" e,
                tryGetString "failed" e,
                tryGetBool "exhausted" e,
                tryGetBool "cancelled" e
            with
            | Some t, None, None, None, None -> Outcome.Finished t
            | None, Some t, None, None, None -> Outcome.NeedsUser t
            | None, None, Some t, None, None -> Outcome.Failed t
            | None, None, None, Some true, None -> Outcome.Exhausted
            | None, None, None, None, Some true -> Outcome.Cancelled
            | _ -> invalid "Invalid outcome."

        {
            runId = runId e
            outcome = outcome
            spentTokens = getInt64 "spentTokens" e
        }

    let writeRunState w =
        function
        | RunState.Running -> tag w "running"
        | RunState.Unknown -> tag w "unknown"
        | RunState.Completed result ->
            tag w "completed"
            writeRunResult w result

    let runState e =
        match kind e with
        | "running" -> RunState.Running
        | "unknown" -> RunState.Unknown
        | "completed" -> RunState.Completed(runResult e)
        | _ -> invalid "Unknown run state."

    let private eventFields =
        function
        | ServerEvent.MetadataChanged m -> "metadata_changed", fun w -> nested w "meta" SessionMeta.write m
        | ServerEvent.ChildStarted c -> "child_started", fun w -> writeChild w c
        | ServerEvent.ChildStopped id -> "child_stopped", fun w -> str w "sessionId" id
        | ServerEvent.ProcStarted p -> "proc_started", fun w -> writeProc w p
        | ServerEvent.ProcStopped id -> "proc_stopped", fun w -> str w "procId" id
        | ServerEvent.QuestionRequired q -> "question_required", fun w -> writeQuestion w q
        | ServerEvent.QuestionResolved id -> "question_resolved", fun w -> str w "questionId" id
        | ServerEvent.Snapshot h -> "snapshot", fun w -> writeHistory w h
        | ServerEvent.Delta(id, agentId, a, t) ->
            "delta",
            fun w ->
                str w "runId" id
                str w "agentId" agentId
                str w "agentName" a
                str w "text" t
        | ServerEvent.ToolEvent(id, agentId, a, tool) ->
            "tool",
            fun w ->
                str w "runId" id
                str w "agentId" agentId
                str w "agentName" a

                match tool with
                | ToolEvent.Started c -> nested w "started" ToolCall.write c
                | ToolEvent.Finished r -> nested w "finished" ToolResult.write r
        | ServerEvent.EntryCommitted r -> "entry_committed", fun w -> Entry.write w r
        | ServerEvent.ApprovalRequired a -> "approval_required", fun w -> writeApproval w a
        | ServerEvent.ApprovalResolved id -> "approval_resolved", fun w -> str w "approvalId" id
        | ServerEvent.StatusChanged s -> "status_changed", fun w -> writeStatus w s
        | ServerEvent.Completed result -> "completed", fun w -> writeRunResult w result
        | ServerEvent.Error message -> "error", fun w -> writeError w message

    let private agentId e =
        let id = getString "agentId" e

        if String.IsNullOrWhiteSpace id then
            invalid "Invalid agent ID."

        id

    let private event name e =
        match name with
        | "metadata_changed" -> ServerEvent.MetadataChanged(SessionMeta.read true (property "meta" e))
        | "child_started" -> ServerEvent.ChildStarted(child e)
        | "child_stopped" -> ServerEvent.ChildStopped(getString "sessionId" e)
        | "proc_started" -> ServerEvent.ProcStarted(proc e)
        | "proc_stopped" -> ServerEvent.ProcStopped(getString "procId" e)
        | "question_required" -> ServerEvent.QuestionRequired(question e)
        | "question_resolved" -> ServerEvent.QuestionResolved(getString "questionId" e)
        | "snapshot" -> ServerEvent.Snapshot(history e)
        | "delta" -> ServerEvent.Delta(runId e, agentId e, getString "agentName" e, getString "text" e)
        | "tool" ->
            let tool =
                match tryGetProperty "started" e with
                | Some c -> ToolEvent.Started(ToolCall.read c)
                | None -> ToolEvent.Finished(ToolResult.read (property "finished" e))

            ServerEvent.ToolEvent(runId e, agentId e, getString "agentName" e, tool)
        | "entry_committed" -> ServerEvent.EntryCommitted(Entry.read e)
        | "approval_required" -> ServerEvent.ApprovalRequired(approval e)
        | "approval_resolved" -> ServerEvent.ApprovalResolved(getString "approvalId" e)
        | "status_changed" -> ServerEvent.StatusChanged(status e)
        | "completed" -> ServerEvent.Completed(runResult e)
        | "error" -> ServerEvent.Error(error e)
        | _ -> invalid "Unknown server event."

    let frame value =
        let name, write = eventFields value
        Array.concat [ Encoding.UTF8.GetBytes($"event: {name}\ndata: "); writeBytes write; "\n\n"B ]

    // Retain at most one bounded, unfinished frame. Never ReadLine on an untrusted stream.
    let private parseFrame (lines: ReadOnlySequence<byte>) =
        let mutable lines = SequenceReader<byte>(lines)
        let mutable line = ReadOnlySequence<byte>()
        let mutable name = ""
        let data = ArrayBufferWriter<byte>()

        while lines.TryReadTo(&line, 10uy) do
            let mutable field = SequenceReader<byte>(line)

            if field.IsNext("event:"B, true) then
                field.IsNext(32uy, true) |> ignore
                name <- Encoding.UTF8.GetString(field.UnreadSequence.ToArray()).TrimEnd '\r'
            elif field.IsNext("data:"B, true) then
                field.IsNext(32uy, true) |> ignore
                let count = int field.Remaining
                let target = data.GetSpan(count + 1)
                field.UnreadSequence.CopyTo target
                target[count] <- 10uy
                data.Advance(count + 1)

        if data.WrittenCount = 0 then
            None
        else
            parseObject data.WrittenMemory (event name)
            |> Result.defaultWith (JsonException >> raise)
            |> Some

    // Search only newly received bytes, including when a single JSON line spans many reads.
    let private findEnd (buffer: ReadOnlySequence<byte>) (scanned: int64) start =
        let mutable reader = SequenceReader<byte>(buffer.Slice scanned)
        let mutable lineStart = start
        let mutable found = false

        while not found && reader.TryAdvanceTo(10uy, true) do
            let next = scanned + reader.Consumed
            let length = next - lineStart - 1L
            found <- length = 0L || (length = 1L && buffer.Slice(lineStart).FirstSpan[0] = 13uy)
            lineStart <- next

        struct (found, lineStart)

    let nextEvent limit (pipe: PipeReader) (ct: CancellationToken) =
        task {
            let mutable value = None
            let mutable reading = true
            let mutable scanned = 0L
            let mutable lineStart = 0L

            while reading && value.IsNone do
                let! result = pipe.ReadAsync ct
                let buffer = result.Buffer
                let struct (found, endAt) = findEnd buffer scanned lineStart

                if (if found then endAt else buffer.Length) > int64 limit then
                    raise (InvalidDataException "SSE frame too large.")

                if found then
                    value <- parseFrame (buffer.Slice(0L, endAt))
                    pipe.AdvanceTo(buffer.GetPosition endAt)
                    scanned <- 0L
                    lineStart <- 0L
                elif result.IsCompleted then
                    if not buffer.IsEmpty then
                        raise (EndOfStreamException "Truncated SSE frame.")

                    reading <- false
                    pipe.AdvanceTo buffer.End
                else
                    scanned <- buffer.Length
                    lineStart <- endAt
                    pipe.AdvanceTo(buffer.Start, buffer.End)

            return value
        }
