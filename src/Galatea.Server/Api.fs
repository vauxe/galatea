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
open Galatea.Server.ScheduleJson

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
            // Older daemons may have a TCP listener whose configuration we cannot recover.
            hasTcpListener = tryGetBool "hasTcpListener" e |> Option.defaultValue true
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
        let m = s.meta

        fields w "meta" (fun w ->
            str w "id" m.id

            str
                w
                "role"
                (match m.role with
                 | SessionRole.Root -> "root"
                 | SessionRole.Child -> "child")

            optStr w "parentId" m.parentId
            optStr w "childName" m.childName
            optStr w "template" m.template
            str w "title" m.title
            str w "cwd" m.cwd
            str w "model" m.model
            flag w "readOnly" m.readOnly
            str w "autonomy" (autonomy m.autonomy)
            writeDirs w m.addDirs
            w.WriteString("createdAt", m.createdAt)
            w.WriteString("updatedAt", m.updatedAt)

            m.worktree
            |> Option.iter (fun t ->
                fields w "worktree" (fun w ->
                    str w "path" t.path
                    str w "branch" t.branch
                    str w "baseRepo" t.baseRepo
                    str w "baseCommit" t.baseCommit)))

    let summary e =
        let m = property "meta" e
        let text k = getString k m
        let opt k = tryGetString k m

        let tree t =
            {
                path = getString "path" t
                branch = getString "branch" t
                baseRepo = getString "baseRepo" t
                baseCommit = getString "baseCommit" t
            }

        let role =
            match text "role" with
            | "root" -> SessionRole.Root
            | "child" -> SessionRole.Child
            | _ -> invalid "Invalid session role."

        {
            status = status e
            meta =
                {
                    id = text "id"
                    role = role
                    parentId = opt "parentId"
                    childName = opt "childName"
                    template = opt "template"
                    title = text "title"
                    cwd = text "cwd"
                    model = text "model"
                    readOnly = getBool "readOnly" m
                    autonomy = parseAutonomy (text "autonomy")
                    addDirs = dirs m
                    createdAt = (property "createdAt" m).GetDateTimeOffset()
                    updatedAt = (property "updatedAt" m).GetDateTimeOffset()
                    worktree = Option.map tree (tryGetProperty "worktree" m)
                }
        }

    let writeSessions w sessions =
        objects w "sessions" sessions writeSummary

    let sessions e = getList "sessions" summary e

    let writeMedia w (m: MediaRef) =
        str w "fileId" m.fileId
        str w "mimeType" m.mimeType
        number w "bytes" m.bytes

    let media e =
        {
            fileId = getString "fileId" e
            mimeType = getString "mimeType" e
            bytes = getInt64 "bytes" e
        }

    let private writeCall w (c: ToolCall) =
        str w "id" c.id
        str w "name" c.name
        str w "args" c.args

    let private call e =
        {
            id = getString "id" e
            name = getString "name" e
            args = getString "args" e
        }

    let private writeResult w (r: ToolResult) =
        str w "callId" r.callId
        str w "content" r.output.content
        objects w "images" r.output.images writeMedia
        flag w "isError" r.output.isError
        optStr w "spillId" r.output.spillId

    let private result e =
        {
            callId = getString "callId" e
            output =
                {
                    content = getString "content" e
                    images = getList "images" media e
                    isError = getBool "isError" e
                    spillId = tryGetString "spillId" e
                }
        }

    let private writeContent w =
        function
        | ContentBlock.Text t -> str w "text" t
        | ContentBlock.Opaque(s, p) ->
            str w "opaque" p
            str w "provider" s.provider
            str w "model" s.model
            str w "accountDigest" s.accountDigest
            optStr w "prefixDigest" s.prefixDigest

    let private content e =
        match tryGetString "text" e with
        | Some t -> ContentBlock.Text t
        | None ->
            ContentBlock.Opaque(
                {
                    provider = getString "provider" e
                    model = getString "model" e
                    accountDigest = getString "accountDigest" e
                    prefixDigest = tryGetString "prefixDigest" e
                },
                getString "opaque" e
            )

    let private writeRecord w (r: Entry) =
        let usage =
            Option.iter (fun (u: Usage) ->
                fields w "usage" (fun w ->
                    number w "input" u.input
                    number w "cachedInput" u.cachedInput
                    number w "output" u.output))

        number w "seq" r.seq
        let event = str w "event"

        match r.event with
        | Event.Input(source, t, images) ->
            event "input"

            str
                w
                "source"
                (match source with
                 | User -> "user"
                 | Notice -> "notice")

            str w "text" t
            objects w "images" images writeMedia
        | Event.ToolResult r ->
            event "toolResult"
            writeResult w r
        | Event.Rewind n ->
            event "rewind"
            number w "toSeq" n
        | Event.Compaction(n, text, u) ->
            event "compaction"
            number w "uptoSeq" n
            str w "summary" text
            usage u
        | Event.ModelTurn(turn, u) ->
            event "modelTurn"
            usage u

            match turn with
            | TurnContent.FinalText bs -> objects w "finalText" bs writeContent
            | TurnContent.Truncated bs -> objects w "truncated" bs writeContent
            | TurnContent.Refused reason -> str w "refused" reason
            | TurnContent.ToolCalls bs ->
                objects w "toolCalls" bs (fun w ->
                    function
                    | TurnBlock.Call c -> writeCall w c
                    | TurnBlock.Content b -> writeContent w b)

    let private record e =
        let text k = getString k e

        let usage =
            tryGetProperty "usage" e
            |> Option.map (fun u ->
                {
                    input = getInt64 "input" u
                    cachedInput = getInt64 "cachedInput" u
                    output = getInt64 "output" u
                })

        let block b =
            if (tryGetProperty "id" b).IsSome then
                TurnBlock.Call(call b)
            else
                TurnBlock.Content(content b)

        let event =
            match text "event" with
            | "input" ->
                let source =
                    match text "source" with
                    | "user" -> User
                    | "notice" -> Notice
                    | _ -> invalid "Invalid source."

                Event.Input(source, text "text", getList "images" media e)
            | "toolResult" -> Event.ToolResult(result e)
            | "compaction" -> Event.Compaction(getInt64 "uptoSeq" e, text "summary", usage)
            | "rewind" -> Event.Rewind(getInt64 "toSeq" e)
            | "modelTurn" ->
                let turn =
                    match
                        tryGetProperty "toolCalls" e,
                        tryGetProperty "finalText" e,
                        tryGetProperty "truncated" e,
                        tryGetString "refused" e
                    with
                    | Some bs, None, None, None -> TurnContent.ToolCalls(items block bs)
                    | None, Some bs, None, None -> TurnContent.FinalText(items content bs)
                    | None, None, Some bs, None -> TurnContent.Truncated(items content bs)
                    | None, None, None, Some t -> TurnContent.Refused t
                    | _ -> invalid "Invalid turn."

                Event.ModelTurn(turn, usage)
            | _ -> invalid "Unknown history event."

        {
            seq = getInt64 "seq" e
            event = event
        }

    let private writeApproval w (a: ApprovalRequest) =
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
            approvalId = t "approvalId"
            sessionId = t "sessionId"
            agentName = t "agentName"
            callId = t "callId"
            toolName = t "toolName"
            action = t "action"
            reason = t "reason"
        }

    let writeHistory w (h: HistorySnapshot) =
        writeStatus w h.status
        number w "snapshotSeq" h.snapshotSeq
        optStr w "latestNote" h.latestNote
        fields w "pendingApprovals" (fun w -> h.pendingApprovals |> Map.iter (fun k -> nested w k writeApproval))

        objects w "activeChildren" h.activeChildren (fun w c ->
            str w "name" c.name
            str w "sessionId" c.sessionId
            str w "parentId" c.parentId)

        objects w "activeProcs" h.activeProcs (fun w p ->
            str w "procId" p.procId
            str w "launchCommand" p.launchCommand
            p.notifyAt |> Option.iter (fun t -> w.WriteString("notifyAt", t)))

        objects w "entries" h.entries writeRecord

    let history e =
        let child c =
            {
                name = getString "name" c
                sessionId = getString "sessionId" c
                parentId = getString "parentId" c
            }

        let proc p =
            {
                procId = getString "procId" p
                launchCommand = getString "launchCommand" p
                notifyAt = tryGetProperty "notifyAt" p |> Option.map _.GetDateTimeOffset()
            }

        {
            status = status e
            snapshotSeq = getInt64 "snapshotSeq" e
            latestNote = tryGetString "latestNote" e
            entries = getList "entries" record e
            activeChildren = getList "activeChildren" child e
            activeProcs = getList "activeProcs" proc e
            pendingApprovals =
                [
                    for p in (property "pendingApprovals" e).EnumerateObject() -> p.Name, approval p.Value
                ]
                |> Map.ofList
        }

    let writeBoard w entries =
        objects w "entries" entries BoardEntry.write

    let board e = getList "entries" BoardEntry.read e

    let writeCommand w command =
        let value k name s =
            tag w k
            str w name s

        match command with
        | SessionCommand.UserInput(t, ms) ->
            value "user" "text" t
            objects w "media" ms writeMedia
        | SessionCommand.NoticeInput text -> value "notice" "text" text
        | SessionCommand.Print req ->
            value "print" "text" req.prompt
            objects w "media" req.media writeMedia
            optStr w "jsonSchema" req.jsonSchema

            req.maxTime
            |> Option.iter (fun t -> number w "maxTimeMs" (int64 t.TotalMilliseconds))

            req.maxTokens |> Option.iter (number w "maxTokens")
            strings w "fallbackModels" req.fallbackModels
        | SessionCommand.BoardPost(mentions, text) ->
            value "board_post" "text" text
            strings w "mentions" mentions
        | SessionCommand.Steer t -> value "steer" "text" t
        | SessionCommand.Approve(id, d) ->
            value "approve" "approvalId" id

            match d with
            | Approve -> str w "decision" "approve"
            | Deny reason ->
                str w "decision" "deny"
                optStr w "reason" reason
        | SessionCommand.Cancel -> tag w "cancel"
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
        | SessionCommand.UpdateSettings setting ->
            let settingName = value "update_settings" "setting"

            match setting with
            | Setting.Plan enabled ->
                settingName "plan"
                flag w "enabled" enabled
            | Setting.Model m ->
                settingName "model"
                str w "model" m
            | Setting.Autonomy a ->
                settingName "autonomy"
                str w "autonomy" (autonomy a)
            | Setting.AddDir(path, ro) ->
                settingName "addDir"
                str w "path" path
                flag w "readOnly" ro

    let command sessionId e =
        let t k = getString k e

        match kind e with
        | "user" -> SessionCommand.UserInput(t "text", listOrEmpty "media" media e)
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
                    media = listOrEmpty "media" media e
                    jsonSchema = tryGetString "jsonSchema" e
                    maxTime = tryGetInt64 "maxTimeMs" e |> Option.map duration
                    maxTokens = limit
                    fallbackModels = listOrEmpty "fallbackModels" asString e
                }
        | "board_post" -> SessionCommand.BoardPost(listOrEmpty "mentions" asString e, t "text")
        | "steer" -> SessionCommand.Steer(t "text")
        | "approve" ->
            let d =
                match t "decision" with
                | "approve" -> Approve
                | "deny" -> Deny(tryGetString "reason" e)
                | _ -> invalid "Invalid approval decision."

            SessionCommand.Approve(t "approvalId", d)
        | "cancel" -> SessionCommand.Cancel
        | "compact" -> SessionCommand.Compact(tryGetString "focus" e)
        | "rewind" -> SessionCommand.Rewind(getInt64 "toSeq" e)
        | "fork" -> SessionCommand.Fork(getInt64 "cutSeq" e)
        | "rename" -> SessionCommand.Rename(t "title")
        | "kill_proc" -> SessionCommand.KillProc(t "procId")
        | "btw" -> SessionCommand.Btw(t "question")
        | "update_settings" ->
            match t "setting" with
            | "plan" -> Setting.Plan(getBool "enabled" e)
            | "model" -> Setting.Model(t "model")
            | "autonomy" -> Setting.Autonomy(parseAutonomy (t "autonomy"))
            | "addDir" -> Setting.AddDir(t "path", getBool "readOnly" e)
            | _ -> invalid "Unknown setting."
            |> SessionCommand.UpdateSettings
        | _ -> invalid "Unknown command."

    let writeReply w =
        function
        | CommandReply.Accepted -> tag w "accepted"
        | CommandReply.Refused reason ->
            tag w "refused"
            str w "reason" reason
        | CommandReply.Answer text ->
            tag w "answer"
            str w "text" text
        | CommandReply.BoardPosted(entry, notified, offline) ->
            tag w "board_posted"
            nested w "entry" BoardEntry.write entry
            strings w "notified" notified
            strings w "offline" offline
        | CommandReply.Forked s ->
            tag w "forked"
            writeSummary w s

    let reply e =
        match kind e with
        | "accepted" -> CommandReply.Accepted
        | "refused" -> CommandReply.Refused(getString "reason" e)
        | "answer" -> CommandReply.Answer(getString "text" e)
        | "board_posted" ->
            CommandReply.BoardPosted(
                BoardEntry.read (property "entry" e),
                getList "notified" asString e,
                getList "offline" asString e
            )
        | "forked" -> CommandReply.Forked(summary e)
        | _ -> invalid "Unknown command reply."

    let writeSchedules w =
        function
        | ScheduleReply.Entries entries ->
            tag w "entries"
            objects w "entries" entries writeEntry
        | ScheduleReply.Started id ->
            tag w "started"
            str w "sessionId" id
        | ScheduleReply.Refused reason ->
            tag w "refused"
            str w "reason" reason

    let schedules e =
        match kind e with
        | "entries" -> ScheduleReply.Entries(getList "entries" entry e)
        | "started" -> ScheduleReply.Started(getString "sessionId" e)
        | "refused" -> ScheduleReply.Refused(getString "reason" e)
        | _ -> invalid "Unknown schedule reply."

    let private eventFields =
        function
        | ServerEvent.Snapshot h -> "snapshot", fun w -> writeHistory w h
        | ServerEvent.Delta(a, t) ->
            "delta",
            fun w ->
                str w "agentName" a
                str w "text" t
        | ServerEvent.ToolEvent(a, tool) ->
            "tool",
            fun w ->
                str w "agentName" a

                match tool with
                | ToolEvent.Started c -> nested w "started" writeCall c
                | ToolEvent.Finished r -> nested w "finished" writeResult r
        | ServerEvent.BoardPosted entry -> "board_posted", fun w -> BoardEntry.write w entry
        | ServerEvent.EntryCommitted r -> "entry_committed", fun w -> writeRecord w r
        | ServerEvent.ApprovalRequired a -> "approval_required", fun w -> writeApproval w a
        | ServerEvent.ApprovalResolved id -> "approval_resolved", fun w -> str w "approvalId" id
        | ServerEvent.StatusChanged s -> "status_changed", fun w -> writeStatus w s
        | ServerEvent.Completed outcome ->
            "completed",
            fun w ->
                match outcome with
                | Outcome.Finished t -> str w "finished" t
                | Outcome.NeedsUser t -> str w "needsUser" t
                | Outcome.Failed t -> str w "failed" t
                | Outcome.Exhausted -> flag w "exhausted" true
                | Outcome.Cancelled -> flag w "cancelled" true
        | ServerEvent.Error message -> "error", fun w -> writeError w message

    let private event name e =
        match name with
        | "snapshot" -> ServerEvent.Snapshot(history e)
        | "delta" -> ServerEvent.Delta(getString "agentName" e, getString "text" e)
        | "tool" ->
            let tool =
                match tryGetProperty "started" e with
                | Some c -> ToolEvent.Started(call c)
                | None -> ToolEvent.Finished(result (property "finished" e))

            ServerEvent.ToolEvent(getString "agentName" e, tool)
        | "board_posted" -> ServerEvent.BoardPosted(BoardEntry.read e)
        | "entry_committed" -> ServerEvent.EntryCommitted(record e)
        | "approval_required" -> ServerEvent.ApprovalRequired(approval e)
        | "approval_resolved" -> ServerEvent.ApprovalResolved(getString "approvalId" e)
        | "status_changed" -> ServerEvent.StatusChanged(status e)
        | "completed" ->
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
            |> ServerEvent.Completed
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
