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
      state: string
      goal: Goal option
      budgetOwner: SessionId
      budgetLimit: int64 option
      tokensCharged: int64
      blockedCalls: CallId list
      runningCalls: int }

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
        | None, Some assignment -> normalizedPreviewText (ExactText.value assignment.brief.objective)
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

    let private sessionStateIn transaction session =
        let controls = dispatchControlsIn transaction session

        let states =
            query
                transaction
                "SELECT kind, state FROM calls WHERE session_id = @session AND state <> 'settled';"
                [ "@session", box (SessionId.toText session) ]
                (fun reader -> reader.GetString 0, reader.GetString 1)

        if controls.ended then
            "ended"
        elif List.contains ("model", "blocked") states then
            "blocked"
        elif controls.paused || controls.budgetPaused then
            "paused"
        elif List.contains ("model", "running") states then
            "running"
        else
            let pending =
                scalar
                    transaction
                    "SELECT COUNT(*) FROM inputs WHERE session_id = @session AND consumed_by IS NULL AND retired = 0 AND useful = 1;"
                    [ "@session", box (SessionId.toText session) ]
                |> unbox<int64>

            if pending > 0L || controls.compactRequested then
                "runnable"
            else
                "idle"

    let private sessionActivityIn transaction session state =
        let active =
            query
                transaction
                "SELECT payload, state FROM calls WHERE session_id = @session AND state IN ('running', 'blocked') ORDER BY CASE state WHEN 'blocked' THEN 0 ELSE 1 END, position DESC LIMIT 1;"
                [ "@session", box (SessionId.toText session) ]
                (fun reader ->
                    let call = Serialization.decode<Call> (reader.GetFieldValue<byte[]> 0)

                    let target =
                        match call.target with
                        | CallTarget.Model -> "model request"
                        | CallTarget.Tool(tool, _) -> tool.name
                        | CallTarget.Reply _ -> "reply"

                    target, reader.GetString 1)
            |> List.tryHead

        let waiting =
            GoalRecords.read transaction session
            |> Option.filter (fun goal -> goal.state = GoalState.Waiting)

        match active with
        | Some(target, "blocked") -> 0, "Needs resolution: " + target
        | _ when state = "ended" -> 2, "Ended"
        | _ when state = "blocked" || state = "paused" -> 0, (if state = "paused" then "Paused" else "Needs resolution")
        | _ when waiting.IsSome ->
            0,
            "Waiting: "
            + (waiting.Value.reason |> ExactText.value |> ContentPreview.text 512L)
        | Some(target, "running") -> 1, "Running " + target
        | _ when state = "running" -> 1, "Running model request"
        | _ when state = "runnable" -> 1, "Ready to respond"
        | _ -> 2, "Idle"

    let private messageIdentity
        (admission: MessageAdmission)
        attachments
        captures
        (target: SessionId option)
        contextOnly
        requestedModel
        requestedReasoningEffort
        =
        let session =
            target
            |> Option.defaultWith (fun () ->
                SessionId.derive [ admission.source.principal; admission.source.channel; admission.selector ]
                |> Database.require)

        let input =
            InputId.derive [ admission.source.principal; admission.source.channel; admission.requestId ]
            |> Database.require

        let meaning =
            Canonical.encodeFields
                [ Serialization.encode admission.source |> Convert.ToBase64String
                  admission.selector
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

        session, input, meaning

    type Store with
        member private this.AdmitPreparedMessage
            (
                limits,
                admission: MessageAdmission,
                sessionId,
                inputId,
                meaning,
                (target: SessionId option),
                (contextOnly: string option)
            ) =
            this.Transact(fun transaction ->
                if
                    String.IsNullOrWhiteSpace admission.requestId
                    || String.IsNullOrWhiteSpace admission.selector
                then
                    Dispatch.reject "Request identity and Session selector are required."

                Admission.message limits admission.source (AgentContent.parts admission.content)
                |> Dispatch.require
                |> ignore

                match
                    MessageReceipt.duplicateIn
                        transaction
                        inputId
                        meaning
                        (Some sessionId)
                        "Request identity was reused for different content or a different target."
                with
                | Some receipt -> receipt
                | None ->
                    let pending =
                        scalar
                            transaction
                            "SELECT COUNT(*) FROM inputs WHERE session_id = @session AND kind IN ('message', 'context_only') AND consumed_by IS NULL AND retired = 0;"
                            [ "@session", box (SessionId.toText sessionId) ]
                        |> unbox<int64>

                    if pending >= int64 transaction.limits.maxPendingInputs then
                        Dispatch.reject "Pending Input capacity is full."

                    match sessionIn transaction sessionId with
                    | Some session when
                        session.principal <> admission.source.principal
                        || session.channel <> admission.source.channel
                        ->
                        Dispatch.reject "Session is unavailable."
                    | Some _ when (controlsIn transaction sessionId).ended -> Dispatch.reject "Session has ended."
                    | Some _ when admission.requestedWorkdir.IsSome ->
                        Dispatch.reject "workdir is accepted only when creating a Session."
                    | Some session ->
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
                              principal = admission.source.principal
                              channel = admission.source.channel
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
                            "INSERT INTO sessions(id, root_id, principal, channel, selector, controls, payload) VALUES (@id, @id, @principal, @channel, @selector, @controls, @payload);"
                            [ "@id", box (SessionId.toText sessionId)
                              "@principal", box session.principal
                              "@channel", box session.channel
                              "@selector", box session.selector
                              "@controls", Database.blob ControlState.initial
                              "@payload", Database.blob session ]
                        |> ignore

                    let input =
                        { id = inputId
                          session = sessionId
                          position = nextPosition transaction
                          source = admission.source
                          kind =
                            contextOnly
                            |> Option.map InputKind.ContextOnly
                            |> Option.defaultValue InputKind.Message
                          content = admission.content }

                    appendInput transaction input meaning

                    { input = input.id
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
                ?requestedReasoningEffort: string
            ) =
            // Keep the usual content-lock -> database-lock order. Capture can retain
            // bytes through this Store, but runs outside any SQL transaction.
            this.WithContentLock(fun () ->
                this.WithConnection(fun _ ->
                    try
                        let attachments = defaultArg attachments []
                        let captures = defaultArg captures []

                        if (not attachments.IsEmpty || not captures.IsEmpty) && capture.IsNone then
                            Dispatch.reject "Attachments need a content capture."

                        let sessionId, inputId, meaning =
                            messageIdentity
                                admission
                                attachments
                                captures
                                target
                                contextOnly
                                requestedModel
                                requestedReasoningEffort

                        match
                            this.Transact(fun transaction ->
                                MessageReceipt.duplicateIn
                                    transaction
                                    inputId
                                    meaning
                                    (Some sessionId)
                                    "Request identity was reused for different content or a different target.")
                            |> Dispatch.require
                        with
                        | Some receipt -> Ok receipt
                        | None ->
                            let content =
                                capture
                                |> Option.map (fun read -> read () |> Dispatch.require)
                                |> Option.defaultValue admission.content

                            this.AdmitPreparedMessage(
                                limits,
                                { admission with content = content },
                                sessionId,
                                inputId,
                                meaning,
                                target,
                                contextOnly
                            )
                    with :? DispatchException as error ->
                        Error error.Message))

        member this.Session(id) =
            this.Transact(fun transaction -> effectiveSessionIn transaction id)

        member this.SessionStatus(id) =
            this.Transact(fun transaction ->
                effectiveSessionIn transaction id
                |> Option.map (fun session ->
                    let calls =
                        query
                            transaction
                            "SELECT id, state FROM calls WHERE session_id = @session AND state IN ('running', 'blocked');"
                            [ "@session", box (SessionId.toText id) ]
                            (fun reader ->
                                CallId.tryParse (reader.GetString 0) |> Database.require, reader.GetString 1)

                    { session = session
                      preview = sessionPreviewIn session |> Option.defaultValue ""
                      state = sessionStateIn transaction id
                      goal = GoalRecords.read transaction id
                      budgetOwner = rootSessionIn transaction id
                      budgetLimit = (dispatchControlsIn transaction id).budget
                      tokensCharged = budgetUsageIn transaction id
                      blockedCalls =
                        calls
                        |> List.choose (fun (call, state) -> if state = "blocked" then Some call else None)
                      runningCalls = calls |> List.filter (fun (_, state) -> state = "running") |> List.length }))

        member this.SessionPreview(id) =
            this.Transact(fun transaction ->
                sessionIn transaction id
                |> Option.defaultWith (fun () -> Dispatch.reject "Session not found.")
                |> sessionPreviewIn
                |> Option.defaultValue "")

        member this.SetSessionTitle(id, title: string) =
            this.Transact(fun transaction ->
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

        member this.SessionSources() =
            this.Transact(fun transaction ->
                query transaction "SELECT DISTINCT principal, channel FROM sessions;" [] (fun reader ->
                    reader.GetString 0, reader.GetString 1))

        member this.Sessions() =
            this.Transact(fun transaction ->
                query transaction "SELECT id FROM sessions WHERE ended = 0 ORDER BY id;" [] (fun reader ->
                    SessionId.tryParse (reader.GetString 0) |> Database.require)
                |> List.choose (effectiveSessionIn transaction))

        /// Earliest future transition. Committed changes and workers wake the loop separately.
        member internal this.NextWake(Instant now, resultWindow: TimeSpan) =
            this.Transact(fun transaction ->
                let due =
                    query transaction """
                        SELECT due FROM (
                            SELECT eligible_at AS due FROM calls WHERE state = 'admitted'
                            UNION ALL
                            SELECT due_at FROM deferred_results WHERE state = 'pending'
                            UNION ALL
                            SELECT json_extract(a.metadata, '$.completedAt') + @window
                            FROM calls c JOIN attempts a ON a.call_id = c.parent_id
                            WHERE c.kind = 'tool' AND c.initial_result = 0 AND a.context_committed = 1
                        ) WHERE due > @now ORDER BY due LIMIT 1;
                        """ [ "@now", box now; "@window", box (int64 resultWindow.TotalMilliseconds) ] (fun reader ->
                        Instant(reader.GetInt64 0))

                let goals =
                    query
                        transaction
                        "SELECT payload FROM goals WHERE state IN ('active', 'waiting');"
                        []
                        (fun reader -> Serialization.decode<Goal> (reader.GetFieldValue<byte[]> 0))
                    |> List.choose (fun goal -> goal.definition.deadline)
                    |> List.filter (fun (Instant due) -> due > now)

                due @ goals |> List.sort |> List.tryHead)

        member internal this.SchedulingSessions() =
            this.Transact(fun transaction ->
                // Keep this a conservative candidate query. Dispatch owns readiness,
                // authority, retry deadlines, reconciliation, and capacity checks.
                query transaction """
                    SELECT s.id FROM sessions s
                    WHERE EXISTS(SELECT 1 FROM calls c WHERE c.session_id = s.id
                                 AND (c.state IN ('admitted', 'running', 'blocked')
                                      OR (c.kind = 'tool' AND c.initial_result = 0)))
                       OR (s.ended = 0 AND (
                           EXISTS(SELECT 1 FROM inputs i WHERE i.session_id = s.id
                                  AND i.consumed_by IS NULL AND i.retired = 0 AND i.useful = 1)
                           OR json_extract(s.controls, '$.compactRequested') = 1
                           OR EXISTS(SELECT 1 FROM goals g WHERE g.session_id = s.id
                                     AND g.state IN ('active', 'waiting'))
                           OR EXISTS(SELECT 1 FROM deferred_results d WHERE d.session_id = s.id
                                     AND d.state = 'pending')
                       ))
                    ORDER BY s.id;
                    """ [] (fun reader -> SessionId.tryParse (reader.GetString 0) |> Database.require))

        member this.ListSessions
            (
                principal: string,
                channel: string,
                isOperator: bool,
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
                        not (List.contains value [ "ended"; "blocked"; "paused"; "running"; "runnable"; "idle" ]))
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
                    Serialization.encode (
                        principal,
                        channel,
                        isOperator,
                        includeEnded,
                        attentionOnly,
                        search,
                        directoryFilter,
                        stateFilter,
                        sessionId
                    )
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
                            COALESCE((SELECT MAX(position) FROM inputs WHERE session_id = s.id AND position <= @history), 0),
                            COALESCE((SELECT MAX(position) FROM calls WHERE session_id = s.id AND position <= @history), 0),
                            COALESCE((SELECT MAX(a.position) FROM attempts a JOIN calls c ON c.id = a.call_id WHERE c.session_id = s.id AND a.position <= @history), 0)
                          )
                        FROM sessions s WHERE s.rowid <= @sessions
                          AND (@session IS NULL OR s.id = @session)
                          AND (@operator = 1 OR (s.principal = @principal AND s.channel = @channel))
                          AND (@ended = 1 OR s.ended = 0);
                        """
                        [ "@history", box cursor.historySnapshot
                          "@sessions", box cursor.sessionSnapshot
                          "@session",
                          (sessionId
                           |> Option.map (SessionId.toText >> box)
                           |> Option.defaultValue (box DBNull.Value))
                          "@operator", box (if isOperator then 1 else 0)
                          "@principal", box principal
                          "@channel", box channel
                          "@ended", box (if includeEnded then 1 else 0) ]
                        (fun reader ->
                            reader.GetInt64 0,
                            SessionId.tryParse (reader.GetString 1) |> Database.require,
                            reader.GetInt64 2)

                let ordered =
                    rows
                    |> List.choose (fun (row, id, lastActivity) ->
                        effectiveSessionIn transaction id
                        |> Option.bind (fun session ->
                            let state = sessionStateIn transaction id
                            let priority, activity = sessionActivityIn transaction id state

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

        member this.PauseContext(limits, session, detail) =
            this.Transact(fun transaction ->
                let controls = controlsIn transaction session
                saveControls transaction session { controls with paused = true }
                let position = nextPosition transaction
                let body = content limits detail

                let input =
                    { id =
                        InputId.derive [ "context-problem"; SessionId.toText session; string position ]
                        |> Database.require
                      session = session
                      position = position
                      source =
                        { principal = "runtime"
                          channel = "context"
                          origin = InputOrigin.Runtime "context" }
                      kind = InputKind.Control
                      content = body }

                appendInput transaction input "runtime")

        member this.RefuseContextInput(limits, inputId) =
            this.Transact(fun transaction ->
                let input =
                    query
                        transaction
                        "SELECT payload FROM inputs WHERE id = @id AND consumed_by IS NULL AND retired = 0;"
                        [ "@id", box (InputId.toText inputId) ]
                        (fun reader -> Serialization.decode<Input> (reader.GetFieldValue<byte[]> 0))
                    |> List.tryHead

                match input with
                | None -> None
                | Some input ->
                    if input.kind <> InputKind.Message then
                        Dispatch.reject "Only an ordinary message can be refused for context size."

                    let session = sessionIn transaction input.session |> Option.get

                    let detail =
                        "Input "
                        + InputId.toText input.id
                        + " was refused because it cannot fit the context window. Shorten the message, put large text in a file, or increase the configured window."

                    let body = content limits detail

                    execute
                        transaction
                        "UPDATE inputs SET retired = 1 WHERE id = @id;"
                        [ "@id", box (InputId.toText input.id) ]
                    |> ignore

                    let notice =
                        { input with
                            id =
                                InputId.derive [ "context-refusal"; InputId.toText input.id ]
                                |> Database.require
                            position = nextPosition transaction
                            source =
                                { input.source with
                                    origin = InputOrigin.Runtime "context" }
                            kind = InputKind.Control
                            content = body }

                    appendInput transaction notice "context-refusal"
                    // The refusal is delivered to its source and remains recallable.
                    // It does not fill the next model request with administrative text.
                    execute
                        transaction
                        "UPDATE inputs SET retired = 1 WHERE id = @id;"
                        [ "@id", box (InputId.toText notice.id) ]
                    |> ignore

                    let reply =
                        { id = CallId.derive [ "context-refusal"; InputId.toText input.id ] |> Database.require
                          session = input.session
                          position = nextPosition transaction
                          parent = None
                          target = CallTarget.Reply(body, None)
                          binding = session.binding
                          adapterFingerprint = "reply"
                          replayPolicy = ReplayPolicy.AtMostOnce
                          exclusionKey = Some("reply:" + SessionId.toText input.session) }

                    appendCall transaction reply
                    Some detail)

        member this.Controls(session) =
            this.Transact(fun transaction -> dispatchControlsIn transaction session)

        member this.SessionState(session) =
            this.Transact(fun transaction -> sessionStateIn transaction session)

        member this.PendingInputs(session) =
            this.Transact(fun transaction ->
                query
                    transaction
                    "SELECT payload FROM inputs WHERE session_id = @session AND consumed_by IS NULL AND retired = 0 ORDER BY position;"
                    [ "@session", box (SessionId.toText session) ]
                    (fun reader -> Serialization.decode<Input> (reader.GetFieldValue<byte[]> 0)))

        member this.HasUsefulInput(session) =
            this.Transact(fun transaction ->
                scalar
                    transaction
                    "SELECT EXISTS(SELECT 1 FROM inputs WHERE session_id = @session AND consumed_by IS NULL AND retired = 0 AND useful = 1);"
                    [ "@session", box (SessionId.toText session) ]
                |> unbox<int64>
                <> 0L)

        member this.ApplyControl
            (
                contentLimits,
                sessionId,
                requestId,
                source: InputSource,
                control,
                now,
                ?isOperator: bool,
                ?validateBinding: SessionBinding -> Result<SessionBinding, string>
            ) =
            this.Transact(fun transaction ->
                let session =
                    sessionIn transaction sessionId
                    |> Option.defaultWith (fun () -> Dispatch.reject "Session not found.")

                Admission.source source |> Dispatch.require |> ignore

                let parentControl =
                    match session.assignment, source.origin, control with
                    | Some assignment,
                      InputOrigin.Session parent,
                      (SessionControl.Pause | SessionControl.Resume | SessionControl.Cancel | SessionControl.Compact) when
                        assignment.parent = parent
                        && source.principal = SessionId.toText parent
                        && source.channel = session.channel
                        ->
                        true
                    | _ -> false

                if
                    not (defaultArg isOperator false)
                    && not parentControl
                    && (source.channel <> session.channel || source.principal <> session.principal)
                then
                    Dispatch.reject "Control source does not own this Session."

                let id =
                    InputId.derive [ source.principal; source.channel; requestId ]
                    |> Database.require

                let meaning =
                    Serialization.encode (sessionId, source, control)
                    |> ContentDigest.compute
                    |> ContentDigest.toText

                match
                    MessageReceipt.duplicateIn
                        transaction
                        id
                        meaning
                        None
                        "Request identity was reused for a different control."
                with
                | Some receipt -> receipt
                | None ->
                    let controls = controlsIn transaction sessionId

                    if controls.ended then
                        Dispatch.reject "Session has ended."

                    match control with
                    | SessionControl.Goal(expected, _) ->
                        let revision =
                            GoalRecords.read transaction sessionId
                            |> Option.map _.revision
                            |> Option.defaultValue 0L

                        if expected < 0L || expected <> revision then
                            Dispatch.reject "Goal changed. Review its current definition before applying this draft."
                    | _ -> ()

                    let position = nextPosition transaction

                    let updated =
                        match control with
                        | SessionControl.Compact ->
                            { controls with
                                compactRequested = true }
                        | SessionControl.Pause -> { controls with paused = true }
                        | SessionControl.Resume ->
                            { controls with
                                paused = false
                                outputRepairs = 0 }
                        | SessionControl.Cancel ->
                            { controls with
                                cancelPosition = position
                                ended = session.assignment.IsSome
                                compactRequested = false }
                        | SessionControl.Close ->
                            { controls with
                                cancelPosition = position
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
                        | SessionControl.Goal _ -> controls
                        | SessionControl.Bind change ->
                            let binding = BindingChange.apply session.binding change

                            let binding =
                                validateBinding
                                |> Option.map (fun validate -> validate binding |> Dispatch.require)
                                |> Option.defaultValue binding

                            if
                                String.IsNullOrWhiteSpace binding.model
                                || not (IO.Path.IsPathFullyQualified binding.workingDirectory)
                            then
                                Dispatch.reject "A binding requires a model and an absolute working directory."

                            match session.assignment with
                            | Some assignment ->
                                Authority.validateChild assignment.brief.binding binding

                                Authority.validateChild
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

                    let input =
                        { id = id
                          session = sessionId
                          position = position
                          source = source
                          kind = InputKind.Control
                          content = content contentLimits (sprintf "%A" control) }

                    appendInput transaction input meaning

                    match control with
                    | SessionControl.Goal(_, definition) -> GoalRecords.set transaction contentLimits input definition
                    | SessionControl.Cancel
                    | SessionControl.Close ->
                        GoalRecords.cancel transaction contentLimits sessionId "Work was cancelled."
                    | SessionControl.Resume ->
                        GoalRecords.read transaction sessionId
                        |> Option.filter Goals.isOpen
                        |> Option.iter (fun goal ->
                            GoalRecords.save transaction sessionId { goal with continuations = 0 })
                    | _ -> ()

                    { input = id
                      session = sessionId
                      position = position
                      duplicate = false })
