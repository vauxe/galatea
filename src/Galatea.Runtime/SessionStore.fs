namespace Galatea.Runtime

open System
open System.Globalization
open System.Text
open System.Text.RegularExpressions
open Galatea.Core
open StoreRecords

/// Committed Session facts sampled in one transaction.
type SessionStatus =
    { session: Session
      preview: string
      historyPosition: int64
      pathPosition: int64
      state: string
      goal: Goal option
      question: UserQuestion option
      budgetOwner: SessionId
      budgetLimit: int64 option
      tokensCharged: int64
      blockedCalls: CallId list
      runningCalls: int
      activeCalls: (Call * CallObservation option * CallState) list
      approvals: Map<CallId, ToolApproval> }

type SessionListEntry =
    { session: Session
      state: string
      activity: string
      lastActivity: int64
      priority: int }

type SessionPage =
    { sessions: SessionListEntry list
      continuation: string option }

type private SessionCursor =
    { filter: string
      sessionSnapshot: int64
      historySnapshot: int64
      revision: string
      beforePriority: int
      beforeActivity: int64
      beforeRow: int64 }

[<AutoOpen>]
module SessionStore =
    let private normalizedPreviewText (value: string) =
        let text = Regex.Replace(value, @"\s+", " ").Trim()

        if String.IsNullOrWhiteSpace text then
            None
        else
            let elements = StringInfo.ParseCombiningCharacters text
            let mutable length = 0
            let mutable count = 0
            let mutable bytes = 0
            let utf8 = UTF8Encoding(false, true)

            while count < elements.Length && count < 160 do
                let start = elements[count]

                let finish =
                    if count + 1 < elements.Length then
                        elements[count + 1]
                    else
                        text.Length

                let elementBytes = utf8.GetByteCount(text.AsSpan(start, finish - start))

                if bytes + elementBytes > 512 then
                    count <- elements.Length
                else
                    bytes <- bytes + elementBytes
                    length <- finish
                    count <- count + 1

            if length = 0 then
                None
            else
                Some(text.Substring(0, length).TrimEnd())

    let private normalizedPreview (content: AgentContent) =
        content
        |> AgentContent.parts
        |> List.choose (function
            | ContentPart.Text value -> Some(ExactText.value value)
            | _ -> None)
        |> String.concat " "
        |> normalizedPreviewText

    let private sessionPreviewIn (session: Session) =
        match session.preview, session.assignment with
        | Some preview, _ -> Some preview
        | None, Some assignment -> normalizedPreviewText (ExactText.value assignment.definition)
        | None, None -> None

    let private validatedTitle (title: string) =
        if
            title
            |> Seq.exists (fun character ->
                Char.IsControl character
                || Char.GetUnicodeCategory character = UnicodeCategory.LineSeparator
                || Char.GetUnicodeCategory character = UnicodeCategory.ParagraphSeparator)
        then
            Dispatch.reject "Session title must be a single line."

        let title = title.Trim()

        if String.IsNullOrWhiteSpace title then
            Dispatch.reject "Session title cannot be blank."

        if StringInfo(title).LengthInTextElements > 80 then
            Dispatch.reject "Session title cannot exceed 80 text elements."

        try
            UTF8Encoding(false, true).GetByteCount title |> ignore
        with :? EncoderFallbackException ->
            Dispatch.reject "Session title must contain valid Unicode text."

        title

    // State, activity, and ordering are one projection of the same committed facts.
    type private Activity =
        | Ended
        | Blocked of string
        | Paused
        | Stopped
        | Running of string
        | Runnable
        | Waiting of string
        | Idle

        member this.describe =
            match this with
            | Ended -> "ended", 2, "Ended"
            | Blocked target -> "blocked", 0, "Needs resolution: " + target
            | Paused -> "paused", 0, "Paused"
            | Stopped -> "stopped", 0, "Stopped; pending guidance is retained"
            | Running target -> "running", 1, "Running " + target
            | Runnable -> "runnable", 1, "Ready to respond"
            | Waiting reason -> "waiting", 0, "Waiting: " + reason
            | Idle -> "idle", 2, "Idle"

    let private sessionActivityIn transaction session =
        let controls = dispatchControlsIn transaction session

        let target payload =
            match (Serialization.decode<Call> payload).target with
            | CallTarget.Model -> "model request"
            | CallTarget.Tool(tool, _) -> tool.name

        let active =
            query
                transaction
                "SELECT payload, state FROM calls WHERE session_id = @session AND (state IN ('running', 'admitted') OR (state = 'blocked' AND initial_result = 0)) ORDER BY CASE state WHEN 'blocked' THEN 0 WHEN 'running' THEN 1 ELSE 2 END, position DESC LIMIT 1;"
                [ "@session", box (SessionId.toText session) ]
                (fun reader ->
                    let target = target (reader.GetFieldValue<byte[]> 0)

                    match reader.GetString 1 with
                    | "blocked" -> Blocked target
                    | "running" -> Running target
                    | _ -> Runnable)
            |> List.tryHead

        let activity =
            if controls.ended then
                Ended
            else
                match active with
                | Some(Blocked _ as activity) -> activity
                | _ when controls.paused || controls.budgetPaused -> Paused
                | _ when controls.stopped -> Stopped
                | Some(Running _ as activity) -> activity
                | _ ->
                    let pending =
                        scalar
                            transaction
                            "SELECT EXISTS(SELECT 1 FROM entries WHERE session_id = @session AND consumed_by IS NULL AND retired = 0 AND useful = 1);"
                            [ "@session", box (SessionId.toText session) ]
                        |> unbox<int64>

                    if pending <> 0L || controls.compactRequested || active.IsSome then
                        Runnable
                    else
                        match GoalRecords.read transaction session with
                        | Some goal when goal.state = GoalState.Waiting ->
                            Waiting(ExactText.value goal.reason |> ContentPreview.text 512L)
                        | _ -> Idle

        // An observed unknown result needs attention without blocking further dispatch.
        let unknown =
            query
                transaction
                "SELECT payload FROM calls WHERE session_id = @session AND state = 'blocked' AND initial_result = 1 ORDER BY position DESC LIMIT 1;"
                [ "@session", box (SessionId.toText session) ]
                (fun reader -> target (reader.GetFieldValue<byte[]> 0))
            |> List.tryHead

        let state, priority, description = activity.describe

        match unknown with
        | Some target -> state, 0, description + "; unknown outcome: " + target
        | None -> state, priority, description

    let internal schedulingSessionsIn transaction =
        // Keep this a conservative candidate query. Dispatch owns readiness,
        // authority, cancellation, and capacity checks.
        query transaction """
            SELECT s.id FROM sessions s
            WHERE EXISTS(SELECT 1 FROM calls c WHERE c.session_id = s.id
                         AND (c.state IN ('admitted', 'running', 'blocked')
                              OR (c.kind = 'tool' AND c.initial_result = 0)))
               OR (s.ended = 0 AND (
                   EXISTS(SELECT 1 FROM entries i WHERE i.session_id = s.id
                          AND i.consumed_by IS NULL AND i.retired = 0 AND i.useful = 1)
                   OR json_extract(s.controls, '$.compactRequested') = 1
                   OR EXISTS(SELECT 1 FROM goals g WHERE g.session_id = s.id
                             AND g.state IN ('active', 'waiting'))
                   OR EXISTS(SELECT 1 FROM sessions child JOIN calls source ON source.id = child.execution_call
                             WHERE source.session_id = s.id AND source.cancelled <> @revoked AND child.report_input IS NULL)
               ))
            ORDER BY s.id;
            """ [ "@revoked", box (CallCancellation.code CallCancellation.AuthorityRevoked) ] (fun reader ->
            SessionId.tryParse (reader.GetString 0)
            |> Result.mapError _.Message
            |> Stored.corruptOnError)

    let private messageIdentity
        (admission: MessageAdmission)
        attachments
        captures
        (target: SessionId option)
        contextOnly
        requestedModel
        requestedReasoningEffort
        =
        let meaning =
            Canonical.encodeFields
                [ admission.selector
                  Canonical.encodeOptionalString admission.requestedWorkdir
                  Serialization.encode admission.content |> Convert.ToBase64String
                  Canonical.encodeFields attachments
                  Canonical.encodeFields captures
                  target |> Option.map SessionId.toText |> Canonical.encodeOptionalString
                  Canonical.encodeOptionalString contextOnly
                  if Option.isSome requestedModel || Option.isSome requestedReasoningEffort then
                      Canonical.encodeOptionalString requestedModel
                      Canonical.encodeOptionalString requestedReasoningEffort ]
            |> Utf8.encode
            |> ContentDigest.compute
            |> ContentDigest.toText

        // The selector and request identity are caller input, so a bad value refuses this request.
        let session =
            match target with
            | Some session -> Ok session
            | None -> SessionId.ofSelector admission.selector |> Result.mapError _.Message

        let input =
            InputSource.request InputSource.User admission.requestId
            |> Result.mapError _.Message

        match session, input with
        | Ok session, Ok input -> Ok(session, input, meaning)
        | Error reason, _
        | _, Error reason -> Error reason

    let private controlRequestIn transaction sessionId requestId source control =
        requireAdmission transaction

        let session =
            sessionIn transaction sessionId
            |> Option.defaultWith (fun () -> Dispatch.reject "Session not found.")

        Admission.source source |> Dispatch.rejectOnError |> ignore

        // The user and Runtime control every Session. A parent controls only its child's lifecycle.
        let authorized =
            match source, session.assignment, control with
            | InputSource.User, _, _
            | InputSource.Runtime _, _, _ -> true
            | InputSource.Session parent,
              Some assignment,
              (SessionControl.Pause | SessionControl.Resume | SessionControl.Cancel | SessionControl.Compact) ->
                assignment.parent = parent
            | _ -> false

        if not authorized then
            Dispatch.reject "Control source does not own this Session."

        let id =
            InputSource.request source requestId
            |> Result.mapError _.Message
            |> Dispatch.rejectOnError

        let meaning =
            Serialization.encode (sessionId, source, control)
            |> ContentDigest.compute
            |> ContentDigest.toText

        session, id, meaning

    type Store with
        member private this.AdmitPreparedMessage
            (
                limits,
                admission: MessageAdmission,
                sessionId,
                inputId,
                meaning,
                (target: SessionId option),
                (contextOnly: string option),
                (question: CallId option),
                expectedBinding
            ) =
            this.Transact(fun transaction ->
                requireAdmission transaction

                if
                    String.IsNullOrWhiteSpace admission.requestId
                    || String.IsNullOrWhiteSpace admission.selector
                then
                    Dispatch.reject "Request identity and Session selector are required."

                Admission.message limits InputSource.User (AgentContent.parts admission.content)
                |> Dispatch.rejectOnError
                |> ignore

                match
                    EntryReceipt.duplicateIn
                        transaction
                        inputId
                        meaning
                        (Some sessionId)
                        "Request identity was reused for different content or a different target."
                with
                | Some receipt -> receipt
                | None ->
                    let currentBinding =
                        effectiveSessionIn transaction sessionId |> Option.map _.binding

                    if currentBinding <> expectedBinding then
                        Dispatch.reject "Session binding changed during message preparation. Submit the message again."

                    question
                    |> Option.iter (fun id ->
                        let call, state = callIn transaction id
                        let controls = dispatchControlsIn transaction sessionId

                        if call.session <> sessionId || call.position <= controls.cancelPosition then
                            Dispatch.reject
                                "Question is unavailable or predates the current stop boundary. Submit a new message instead."

                        match call.target, (observationIn transaction id).outcome with
                        | CallTarget.Tool(tool, _), Some(CallOutcome.Returned _) when
                            tool.name = UserQuestions.toolName && state = CallState.Settled
                            ->
                            ()
                        | CallTarget.Tool _, _ when
                            state = CallState.Running
                            && (toolApprovalIn transaction id
                                |> Option.exists (fun approval -> approval.status = ApprovalStatus.AwaitingUser))
                            ->
                            ()
                        | _ -> Dispatch.reject "The selected invocation is not awaiting a user answer."

                        let answered =
                            scalar
                                transaction
                                "SELECT json_extract(metadata, '$.answer_entry') FROM calls WHERE id = @id;"
                                [ "@id", box (CallId.toText id) ]

                        if answered <> null && answered <> box System.DBNull.Value then
                            Dispatch.reject "This question already has an answer. Submit a new message to correct it.")

                    if not (ChildMessages.capacity transaction sessionId) then
                        Dispatch.reject "Pending input capacity is full."

                    match sessionIn transaction sessionId with
                    | Some _ when (controlsIn transaction sessionId).ended -> Dispatch.reject "Session has ended."
                    | Some _ when admission.requestedWorkdir.IsSome ->
                        Dispatch.reject "workdir is accepted only when creating a Session."
                    | Some session ->
                        GoalRecords.requireOpenAssignment transaction session

                        if contextOnly.IsNone && session.preview.IsNone then
                            match normalizedPreview admission.content with
                            | Some preview ->
                                execute
                                    transaction
                                    "UPDATE sessions SET payload = @payload WHERE id = @id;"
                                    [ "@id", box (SessionId.toText sessionId)
                                      "@payload", Database.blob { session with preview = Some preview } ]
                                |> ignore
                            | None -> ()
                    | None ->
                        if target.IsSome then
                            Dispatch.reject "Session is unavailable."

                        let active =
                            query transaction "SELECT controls FROM sessions WHERE id = root_id;" [] (fun reader ->
                                Serialization.decode<ControlState> (reader.GetFieldValue<byte[]> 0))
                            |> List.filter (fun control -> not control.ended)

                        if active.Length >= transaction.limits.maxRootSessions then
                            Dispatch.reject "Root Session capacity is full."

                        let session =
                            { id = sessionId
                              selector = admission.selector
                              title = None
                              preview =
                                if contextOnly.IsNone then
                                    normalizedPreview admission.content
                                else
                                    None
                              binding = admission.binding
                              assignment = None }

                        execute
                            transaction
                            "INSERT INTO conversation_paths DEFAULT VALUES; INSERT INTO sessions(id, root_id, selector, controls, payload, history_path) VALUES (@id, @id, @selector, @controls, @payload, last_insert_rowid());"
                            [ "@id", box (SessionId.toText sessionId)
                              "@selector", box session.selector
                              "@controls", Database.blob ControlState.initial
                              "@payload", Database.blob session ]
                        |> ignore

                    let input =
                        { id = inputId
                          session = sessionId
                          position = nextPosition transaction
                          source = InputSource.User
                          kind =
                            contextOnly
                            |> Option.map InputKind.ContextOnly
                            |> Option.defaultValue InputKind.Message
                          content = admission.content }

                    if contextOnly.IsNone then
                        ChildMessages.activate transaction sessionId input.position

                    appendInput transaction input meaning

                    question
                    |> Option.iter (fun id ->
                        execute
                            transaction
                            "UPDATE calls SET metadata = CAST(json_set(metadata, '$.answer_entry', @answer) AS BLOB) WHERE id = @id;"
                            [ "@id", box (CallId.toText id); "@answer", box (EntryId.toText input.id) ]
                        |> ignore)

                    if contextOnly.IsNone then
                        let controls = controlsIn transaction input.session
                        saveControls transaction input.session { controls with stopped = false }
                        GoalRecords.resume transaction input.session

                    { entry = input.id
                      session = input.session
                      position = input.position
                      duplicate = false })

        member this.AdmitMessage
            (
                limits,
                admission: MessageAdmission,
                ?attachments: string list,
                ?captures: string list,
                ?capture: unit -> Result<AgentContent, string>,
                ?target: SessionId,
                ?contextOnly: string,
                ?requestedModel: string,
                ?requestedReasoningEffort: string,
                ?question: CallId
            ) =
            // Protect preparation without holding Store locks. Commit checks both the
            // receipt and the binding snapshot before publishing captured content.
            use captureScope = this.BeginContentCapture()
            let attachments = defaultArg attachments []
            let captures = defaultArg captures []

            if (not attachments.IsEmpty || not captures.IsEmpty) && capture.IsNone then
                Error "Attachments need a content capture."
            else
                messageIdentity
                    admission
                    attachments
                    captures
                    target
                    contextOnly
                    requestedModel
                    requestedReasoningEffort
                |> Result.bind (fun (sessionId, inputId, meaning) ->
                    this.Transact(fun transaction ->
                        requireAdmission transaction

                        let receipt =
                            EntryReceipt.duplicateIn
                                transaction
                                inputId
                                meaning
                                (Some sessionId)
                                "Request identity was reused for different content or a different target."

                        receipt, (effectiveSessionIn transaction sessionId |> Option.map _.binding))
                    |> Result.bind (function
                        | Some receipt, _ -> Ok receipt
                        | None, expectedBinding ->
                            if
                                attachments.Length + captures.Length > limits.maxParts
                                                                       - (AgentContent.parts admission.content).Length
                            then
                                Error "Too many attachments."
                            else
                                let content =
                                    match capture with
                                    | Some read -> read ()
                                    | None -> Ok admission.content

                                content
                                |> Result.bind (fun content ->
                                    this.AdmitPreparedMessage(
                                        limits,
                                        { admission with content = content },
                                        sessionId,
                                        inputId,
                                        meaning,
                                        target,
                                        contextOnly,
                                        question,
                                        expectedBinding
                                    ))))

        member this.Session(id) =
            this.Transact(fun transaction -> effectiveSessionIn transaction id)

        member this.RootWorkingDirectory(id) =
            this.Transact(fun transaction ->
                rootSessionIn transaction id
                |> sessionIn transaction
                |> Option.defaultWith (fun () -> Dispatch.reject "Root Session is unavailable.")
                |> _.binding.workingDirectory)

        member this.SessionStatus(id) =
            this.Transact(fun transaction ->
                effectiveSessionIn transaction id
                |> Option.map (fun session ->
                    let active =
                        query
                            transaction
                            "SELECT c.payload, c.state, (SELECT a.payload FROM observations a WHERE a.id = c.id ORDER BY a.position DESC LIMIT 1) FROM calls c WHERE c.session_id = @session AND c.position > (SELECT path_position FROM sessions WHERE id = @session) AND c.state <> 'settled' AND COALESCE(json_extract(c.metadata, '$.purpose'), '') <> 'host_review' ORDER BY c.position;"
                            [ "@session", box (SessionId.toText id) ]
                            (fun reader ->
                                let call = Serialization.decode<Call> (reader.GetFieldValue<byte[]> 0)

                                let observation =
                                    if reader.IsDBNull 2 then
                                        None
                                    else
                                        Some(Serialization.decode<CallObservation> (reader.GetFieldValue<byte[]> 2))

                                let state = CallState.parse (reader.GetString 1) |> Stored.corruptOnError

                                call, observation, state)

                    { session = session
                      activeCalls = active
                      approvals =
                        active
                        |> List.choose (fun (call, _, _) ->
                            toolApprovalIn transaction call.id
                            |> Option.map (fun approval -> call.id, approval))
                        |> Map.ofList
                      preview = sessionPreviewIn session |> Option.defaultValue ""
                      pathPosition =
                        scalar
                            transaction
                            "SELECT path_position FROM sessions WHERE id = @id;"
                            [ "@id", box (SessionId.toText id) ]
                        |> unbox<int64>
                      historyPosition =
                        scalar transaction "SELECT next_position - 1 FROM metadata WHERE id = 1;" []
                        |> unbox<int64>
                      state = let state, _, _ = sessionActivityIn transaction id in state
                      goal = GoalRecords.read transaction id
                      question = pendingQuestionDataIn transaction id 1 |> List.tryHead
                      budgetOwner = rootSessionIn transaction id
                      budgetLimit = (dispatchControlsIn transaction id).budget
                      tokensCharged = budgetUsageIn transaction id
                      blockedCalls =
                        active
                        |> List.choose (fun (call, _, state) ->
                            if state = CallState.Blocked then Some call.id else None)
                      runningCalls =
                        active
                        |> List.filter (fun (_, _, state) -> state = CallState.Running)
                        |> List.length }))

        member this.SessionPreview(id) =
            this.Transact(fun transaction ->
                sessionIn transaction id
                |> Option.defaultWith (fun () -> Dispatch.reject "Session not found.")
                |> sessionPreviewIn
                |> Option.defaultValue "")

        member this.SetSessionTitle(id, title: string) =
            this.Transact(fun transaction ->
                requireAdmission transaction

                let title = validatedTitle title

                let session =
                    sessionIn transaction id
                    |> Option.defaultWith (fun () -> Dispatch.reject "Session not found.")

                if session.title = Some title then
                    false
                else
                    execute
                        transaction
                        "UPDATE sessions SET payload = @payload WHERE id = @id;"
                        [ "@id", box (SessionId.toText id)
                          "@payload", Database.blob { session with title = Some title } ]
                    |> ignore

                    true)

        member this.Goal(id) =
            this.Transact(fun transaction -> GoalRecords.read transaction id)

        member this.Sessions() =
            this.Transact(fun transaction ->
                query transaction "SELECT id FROM sessions WHERE ended = 0 ORDER BY id;" [] (fun reader ->
                    SessionId.tryParse (reader.GetString 0)
                    |> Result.mapError _.Message
                    |> Stored.corruptOnError)
                |> List.choose (effectiveSessionIn transaction))

        member internal this.SchedulingSessions() = this.Transact schedulingSessionsIn

        member this.ListSessions
            (
                includeEnded: bool,
                search: string option,
                directoryFilter: string option,
                stateFilter: string option,
                cursorText: string option,
                pageSize: int,
                ?attentionOnly: bool,
                ?sessionId: SessionId
            ) =
            this.Transact(fun transaction ->
                if pageSize < 1 || pageSize > 100 then
                    Dispatch.reject "Session page size must be between 1 and 100."

                if search |> Option.exists (fun value -> value.Length > 256) then
                    Dispatch.reject "Session search is too long."

                if
                    stateFilter
                    |> Option.exists (fun value ->
                        not (
                            List.contains
                                value
                                [ "ended"
                                  "blocked"
                                  "paused"
                                  "stopped"
                                  "waiting"
                                  "running"
                                  "runnable"
                                  "idle" ]
                        ))
                then
                    Dispatch.reject "Unknown Session state filter."

                if
                    directoryFilter
                    |> Option.exists (fun value ->
                        value.Length > 4096 || not (System.IO.Path.IsPathFullyQualified value))
                then
                    Dispatch.reject "Session directory filter must be an absolute path."

                let attentionOnly = defaultArg attentionOnly false

                let filter =
                    Serialization.encode (includeEnded, attentionOnly, search, directoryFilter, stateFilter, sessionId)
                    |> ContentDigest.compute
                    |> ContentDigest.toText

                let sessionMaximum =
                    scalar transaction "SELECT COALESCE(MAX(rowid), 0) FROM sessions;" []
                    |> unbox<int64>

                let historyMaximum =
                    scalar transaction "SELECT next_position - 1 FROM metadata WHERE id = 1;" []
                    |> unbox<int64>

                let cursor =
                    match cursorText with
                    | None ->
                        { filter = filter
                          sessionSnapshot = sessionMaximum
                          historySnapshot = historyMaximum
                          revision = ""
                          beforePriority = -1
                          beforeActivity = 0L
                          beforeRow = 0L }
                    | Some value ->
                        let parsed = Serialization.decodeCursor<SessionCursor> "Session" value

                        if
                            parsed.filter <> filter
                            || parsed.sessionSnapshot < 0L
                            || parsed.sessionSnapshot > sessionMaximum
                            || parsed.historySnapshot < 0L
                            || parsed.historySnapshot > historyMaximum
                            || parsed.beforePriority < -1
                            || parsed.beforePriority > 2
                            || parsed.beforeActivity < 0L
                            || parsed.beforeActivity > parsed.historySnapshot
                            || parsed.beforeRow < 0L
                            || parsed.beforeRow > parsed.sessionSnapshot
                        then
                            Dispatch.reject "Session cursor does not match this query."

                        parsed

                let rows =
                    query
                        transaction
                        """
                        SELECT s.rowid, s.id,
                          max(
                            COALESCE((SELECT MAX(position) FROM entries WHERE session_id = s.id AND position <= @history), 0),
                            COALESCE((SELECT MAX(position) FROM calls WHERE session_id = s.id AND position <= @history), 0),
                            COALESCE((SELECT MAX(a.position) FROM observations a JOIN calls c ON c.id = a.id WHERE c.session_id = s.id AND a.position <= @history), 0)
                          )
                        FROM sessions s WHERE s.rowid <= @sessions
                          AND (@session IS NULL OR s.id = @session)
                          AND (@ended = 1 OR s.ended = 0);
                        """
                        [ "@history", box cursor.historySnapshot
                          "@sessions", box cursor.sessionSnapshot
                          "@session",
                          (sessionId
                           |> Option.map (SessionId.toText >> box)
                           |> Option.defaultValue (box DBNull.Value))
                          "@ended", box (if includeEnded then 1 else 0) ]
                        (fun reader ->
                            reader.GetInt64 0,
                            SessionId.tryParse (reader.GetString 1)
                            |> Result.mapError _.Message
                            |> Stored.corruptOnError,
                            reader.GetInt64 2)

                let ordered =
                    rows
                    |> List.choose (fun (row, id, lastActivity) ->
                        effectiveSessionIn transaction id
                        |> Option.bind (fun session ->
                            let state, priority, activity = sessionActivityIn transaction id

                            if
                                (attentionOnly && priority <> 0)
                                || (not includeEnded && state = "ended")
                                || (directoryFilter
                                    |> Option.exists (fun value -> session.binding.workingDirectory <> value))
                                || (stateFilter |> Option.exists ((<>) state))
                                || (search
                                    |> Option.exists (fun value ->
                                        not (
                                            (SessionId.toText session.id).Contains value
                                            || session.selector.Contains value
                                            || (session.title |> Option.exists _.Contains(value))
                                            || (sessionPreviewIn session |> Option.exists _.Contains(value))
                                        )))
                            then
                                None
                            else
                                Some(
                                    row,
                                    { session = session
                                      state = state
                                      activity = activity
                                      lastActivity = lastActivity
                                      priority = priority }
                                )))
                    |> List.sortBy (fun (row, entry) -> entry.priority, -entry.lastActivity, -row)

                let revision =
                    ordered
                    |> List.map (fun (row, entry) ->
                        row,
                        SessionId.toText entry.session.id,
                        entry.state,
                        entry.activity,
                        entry.priority,
                        entry.lastActivity,
                        entry.session.title,
                        entry.session.preview)
                    |> Serialization.encode
                    |> ContentDigest.compute
                    |> ContentDigest.toText

                if cursor.revision <> "" && cursor.revision <> revision then
                    Dispatch.reject "Session list changed; refresh the list before loading more."

                let remaining =
                    ordered
                    |> List.filter (fun (row, entry) ->
                        cursor.beforePriority = -1
                        || (entry.priority, -entry.lastActivity, -row) > (cursor.beforePriority,
                                                                          -cursor.beforeActivity,
                                                                          -cursor.beforeRow))

                let page = remaining |> List.truncate pageSize

                { sessions = page |> List.map snd
                  continuation =
                    if remaining.Length > pageSize then
                        let row, last = List.last page

                        { cursor with
                            revision = revision
                            beforePriority = last.priority
                            beforeActivity = last.lastActivity
                            beforeRow = row }
                        |> Serialization.encode
                        |> Convert.ToBase64String
                        |> Some
                    else
                        None })

        member this.BudgetOwner(session) =
            this.Transact(fun transaction -> rootSessionIn transaction session)

        member this.PauseBudget(session) =
            this.Transact(fun transaction ->
                let session = rootSessionIn transaction session
                let controls = controlsIn transaction session
                saveControls transaction session { controls with budgetPaused = true })

        member this.RecordContextNotice(limits, session, detail, suspend) =
            this.Transact(fun transaction ->
                let controls = controlsIn transaction session

                saveControls
                    transaction
                    session
                    { controls with
                        paused = controls.paused || suspend
                        compactRequested = false }

                let position = nextPosition transaction
                let body = notice limits detail

                let input =
                    { id =
                        EntryId.derive [ "context-problem"; SessionId.toText session; string position ]
                        |> Result.mapError _.Message
                        |> Stored.corruptOnError
                      session = session
                      position = position
                      source = InputSource.Runtime "context"
                      kind = InputKind.Notice
                      content = body }

                appendInput transaction input "runtime"
                input)

        member this.Controls(session) =
            this.Transact(fun transaction -> dispatchControlsIn transaction session)

        member this.SessionState(session) =
            this.Transact(fun transaction -> let state, _, _ = sessionActivityIn transaction session in state)

        member this.PendingInputs(session) =
            this.Transact(fun transaction ->
                query
                    transaction
                    "SELECT payload FROM entries WHERE session_id = @session AND consumed_by IS NULL AND retired = 0 ORDER BY position;"
                    [ "@session", box (SessionId.toText session) ]
                    (fun reader -> Serialization.decode<Input> (reader.GetFieldValue<byte[]> 0)))

        member this.HasUsefulInput(session) =
            this.Transact(fun transaction ->
                scalar
                    transaction
                    "SELECT EXISTS(SELECT 1 FROM entries WHERE session_id = @session AND consumed_by IS NULL AND retired = 0 AND useful = 1);"
                    [ "@session", box (SessionId.toText session) ]
                |> unbox<int64>
                <> 0L)

        member private this.ApplyPreparedControl
            (
                contentLimits,
                sessionId,
                requestId,
                source: InputSource,
                control,
                now,
                preparedBinding: (SessionBinding * SessionBinding) option,
                ?sourceCall: CallId
            ) =
            this.Transact(fun transaction ->
                let session, id, meaning =
                    controlRequestIn transaction sessionId requestId source control

                match
                    EntryReceipt.duplicateIn
                        transaction
                        id
                        meaning
                        None
                        "Request identity was reused for a different control."
                with
                | Some receipt -> receipt
                | None ->
                    sourceCall
                    |> Option.iter (fun callId ->
                        let call = requireDelegationCall transaction callId

                        match source with
                        | InputSource.Session parent when parent = call.session -> ()
                        | _ ->
                            Dispatch.reject
                                "The originating delegation invocation can no longer control this Session.")

                    let original = sessionId

                    let sessionId, session, prefix =
                        match control with
                        | SessionControl.Fork(selector, before) ->
                            if String.IsNullOrWhiteSpace selector then
                                Dispatch.reject "A fork requires a nonblank Session selector."

                            if source <> InputSource.User || session.assignment.IsSome then
                                Dispatch.reject "Only the user can fork a root Session."

                            let target =
                                SessionId.ofSelector selector
                                |> Result.mapError _.Message
                                |> Dispatch.rejectOnError

                            if sessionIn transaction target |> Option.isSome then
                                Dispatch.reject "The fork selector already exists."

                            let count = ConversationPath.boundary transaction original before

                            let roots =
                                scalar transaction "SELECT COUNT(*) FROM sessions WHERE id = root_id AND ended = 0;" []
                                |> unbox<int64>

                            if roots >= int64 transaction.limits.maxRootSessions then
                                Dispatch.reject "Root Session capacity is full."

                            let fork =
                                { session with
                                    id = target
                                    selector = selector
                                    title = None
                                    preview = None
                                    assignment = None }

                            execute
                                transaction
                                "INSERT INTO sessions(id, root_id, selector, controls, payload, history_path) SELECT @id, @id, @selector, @controls, @payload, history_path FROM sessions WHERE id = @source;"
                                [ "@id", box (SessionId.toText target)
                                  "@source", box (SessionId.toText original)
                                  "@selector", box selector
                                  "@controls",
                                  Database.blob
                                      { ControlState.initial with
                                          budget = (controlsIn transaction original).budget }
                                  "@payload", Database.blob fork ]
                            |> ignore

                            target, fork, Some count
                        | SessionControl.Rewind before ->
                            if source <> InputSource.User || session.assignment.IsSome then
                                Dispatch.reject "Only the user can rewind a root Session."

                            sessionId, session, Some(ConversationPath.boundary transaction sessionId (Some before))
                        | _ -> sessionId, session, None

                    let controls = controlsIn transaction sessionId

                    if controls.ended then
                        Dispatch.reject "Session has ended."

                    match control with
                    | SessionControl.Goal(expected, _) ->
                        let revision = GoalRecords.revision transaction sessionId

                        if expected < 0L || expected <> revision then
                            Dispatch.reject "Goal changed. Review its current definition before applying this draft."
                    | _ -> ()

                    let position = nextPosition transaction

                    let updated =
                        match control with
                        | SessionControl.Fork _ -> controls
                        | SessionControl.Rewind _ ->
                            { controls with
                                cancelPosition = position
                                stopped = true
                                compactRequested = false
                                outputRepairs = 0 }
                        | SessionControl.Compact ->
                            { controls with
                                compactRequested = true }
                        | SessionControl.WithdrawInput inputId ->
                            let row =
                                query
                                    transaction
                                    "SELECT payload, dispatched_by, consumed_by, retired FROM entries WHERE id = @input AND session_id = @session AND kind = 'message';"
                                    [ "@input", box (EntryId.toText inputId)
                                      "@session", box (SessionId.toText sessionId) ]
                                    (fun reader ->
                                        (if reader.IsDBNull 0 then
                                             None
                                         else
                                             Some(Serialization.decode<Input> (reader.GetFieldValue<byte[]> 0))),
                                        not (reader.IsDBNull 1) || not (reader.IsDBNull 2),
                                        reader.GetInt64 3 = 1L)
                                |> List.tryHead
                                |> Option.defaultWith (fun () ->
                                    Dispatch.reject "User input is unavailable in this Session.")

                            let input, dispatched, _ = row

                            if input |> Option.forall (fun input -> input.source <> InputSource.User) then
                                Dispatch.reject "Only retained user messages can be withdrawn."

                            if dispatched then
                                Dispatch.reject
                                    "Input was already reserved for model dispatch and cannot be withdrawn."

                            execute
                                transaction
                                "UPDATE entries SET retired = 1 WHERE id = @input;"
                                [ "@input", box (EntryId.toText inputId) ]
                            |> ignore

                            controls
                        | SessionControl.Pause -> { controls with paused = true }
                        | SessionControl.Resume ->
                            let pending =
                                scalar
                                    transaction
                                    "SELECT COUNT(*) FROM entries WHERE session_id = @session AND kind IN ('message', 'observation') AND consumed_by IS NULL AND retired = 0;"
                                    [ "@session", box (SessionId.toText sessionId) ]
                                |> unbox<int64>

                            if pending > 0L then
                                ChildMessages.activate transaction sessionId position

                            execute
                                transaction
                                "UPDATE entries SET useful = 1 WHERE session_id = @session AND kind IN ('message', 'observation') AND consumed_by IS NULL AND retired = 0;"
                                [ "@session", box (SessionId.toText sessionId) ]
                            |> ignore

                            { controls with
                                paused = false
                                stopped = false
                                outputRepairs = 0 }
                        | SessionControl.Cancel ->
                            { controls with
                                cancelPosition = position
                                stopped = true
                                compactRequested = false }
                        | SessionControl.Close ->
                            { controls with
                                cancelPosition = position
                                stopped = true
                                ended = true
                                compactRequested = false }
                        | SessionControl.Budget amount ->
                            if session.assignment.IsSome then
                                Dispatch.reject "Set the token budget on the root Session."

                            if amount < 0L || controls.budget |> Option.exists (fun prior -> amount < prior) then
                                Dispatch.reject "Budget must be nonnegative and cannot decrease."

                            { controls with
                                budget = Some amount
                                budgetPaused = false }
                        | SessionControl.Goal(_, Some _) ->
                            ChildMessages.activate transaction sessionId position
                            { controls with stopped = false }
                        | SessionControl.Goal(_, None) -> controls
                        | SessionControl.Bind _ ->
                            let binding =
                                match preparedBinding with
                                | Some(expected, binding) when session.binding = expected -> binding
                                | _ ->
                                    Dispatch.reject
                                        "Session binding changed during validation. Submit the change again."

                            if
                                String.IsNullOrWhiteSpace binding.model
                                || not (IO.Path.IsPathFullyQualified binding.workingDirectory)
                            then
                                Dispatch.reject "A binding requires a model and an absolute working directory."

                            match session.assignment with
                            | Some assignment ->
                                ChildBinding.validateChild
                                    (effectiveSessionIn transaction assignment.parent |> Option.get).binding
                                    binding
                            | None -> ()

                            let active =
                                scalar
                                    transaction
                                    "SELECT COUNT(*) FROM calls WHERE session_id = @session AND kind = 'model' AND state = 'running';"
                                    [ "@session", box (SessionId.toText sessionId) ]
                                |> unbox<int64>

                            if active <> 0L then
                                Dispatch.reject "Binding can change only between turns."

                            execute
                                transaction
                                "UPDATE sessions SET payload = @payload WHERE id = @id;"
                                [ "@id", box (SessionId.toText sessionId)
                                  "@payload", Database.blob { session with binding = binding } ]
                            |> ignore

                            controls

                    saveControls transaction sessionId updated

                    if updated.cancelPosition = position then
                        cancelSessionWork transaction contentLimits sessionId now

                    match control with
                    | SessionControl.Rewind _ ->
                        execute
                            transaction
                            "UPDATE entries SET retired = 1, useful = 0 WHERE session_id = @session AND consumed_by IS NULL;"
                            [ "@session", box (SessionId.toText sessionId) ]
                        |> ignore
                    | _ -> ()

                    prefix
                    |> Option.iter (fun count ->
                        ConversationPath.select transaction original sessionId count position
                        ConversationPath.notice transaction contentLimits sessionId position)

                    let record =
                        { id = id
                          session = sessionId
                          position = position
                          source = source
                          operation = control }

                    appendControl transaction record meaning

                    match control with
                    | SessionControl.Cancel
                    | SessionControl.Close ->
                        execute
                            transaction
                            "UPDATE sessions SET active_turn = NULL WHERE id = @session;"
                            [ "@session", box (SessionId.toText sessionId) ]
                        |> ignore
                    | _ -> ()

                    match control with
                    | SessionControl.Goal(_, definition) ->
                        GoalRecords.set transaction contentLimits sessionId id definition
                    | SessionControl.Rewind _
                    | SessionControl.Cancel
                    | SessionControl.Close ->
                        GoalRecords.cancel transaction contentLimits sessionId "Goal was cancelled."
                    | SessionControl.Resume ->
                        GoalRecords.read transaction sessionId
                        |> Option.filter Goal.isOpen
                        |> Option.iter (fun goal ->
                            GoalRecords.save
                                transaction
                                sessionId
                                { Goal.resume goal.reason goal with
                                    continuations = 0 })
                    | _ -> ()

                    ConversationPath.finishIfIdle transaction sessionId

                    { entry = id
                      session = sessionId
                      position = position
                      duplicate = false })


        member this.ApplyControl
            (
                contentLimits,
                sessionId,
                requestId,
                source,
                control,
                now,
                ?validateBinding: SessionBinding -> Result<SessionBinding, string>,
                ?sourceCall: CallId
            ) =
            let commit prepared =
                this.ApplyPreparedControl(
                    contentLimits,
                    sessionId,
                    requestId,
                    source,
                    control,
                    now,
                    prepared,
                    ?sourceCall = sourceCall
                )

            match control with
            | SessionControl.Bind change ->
                this.Transact(fun transaction ->
                    let session, id, meaning =
                        controlRequestIn transaction sessionId requestId source control

                    let receipt =
                        EntryReceipt.duplicateIn
                            transaction
                            id
                            meaning
                            None
                            "Request identity was reused for a different control."

                    session, receipt)
                |> Result.bind (fun (session, receipt) ->
                    match receipt with
                    | Some receipt -> Ok receipt
                    | None ->
                        let binding = BindingChange.apply session.binding change
                        let validate = defaultArg validateBinding Ok

                        validate binding
                        |> Result.bind (fun binding -> commit (Some(session.binding, binding))))
            | _ -> commit None
