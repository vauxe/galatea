namespace Galatea.Runtime

open System
open System.Globalization
open System.IO
open Galatea.Core
open Microsoft.Data.Sqlite

module internal StateReader =

    type private StoredGoal =
        { id: string
          revision: int64
          contentId: string
          status: string
          reason: string option
          reasonBytes: int64 option }

    type private StoredMemory =
        { id: string
          revision: int64
          contentId: string
          pin: string
          kind: string
          confidence: string option
          uncertainty: string option
          uncertaintyBytes: int64 option
          scope: string option
          scopeBytes: int64 option
          knownOmissions: string option
          knownOmissionsBytes: int64 option }

    let private optionalString (reader: SqliteDataReader) index =
        if reader.IsDBNull index then
            None
        else
            Some(reader.GetString index)

    let private optionalInt64 (reader: SqliteDataReader) index =
        if reader.IsDBNull index then
            None
        else
            Some(reader.GetInt64 index)

    let private exactText byteLength value =
        ExactText.tryCreate byteLength value
        |> Result.defaultWith (fun failure -> invalidOp (sprintf "invalid stored text: %A" failure))

    let private nonBlank byteLength value =
        exactText byteLength value
        |> NonBlankText.tryCreate
        |> Result.defaultWith (fun failure -> invalidOp (sprintf "invalid stored non-blank text: %A" failure))

    let private revision value =
        Revision.tryCreate value
        |> Result.defaultWith (fun failure -> invalidOp (sprintf "invalid stored revision: %A" failure))

    let private eventPosition value =
        EventPosition.tryCreate value
        |> Result.defaultWith (fun failure -> invalidOp (sprintf "invalid stored event position: %A" failure))

    let private historyPosition value =
        HistoryPosition.tryCreate value
        |> Result.defaultWith (fun failure -> invalidOp (sprintf "invalid stored history position: %A" failure))

    let private parseEventKind =
        function
        | "input" -> EventKind.Input
        | "startup" -> EventKind.Startup
        | "reminder" -> EventKind.Reminder
        | "operation_change" -> EventKind.OperationChange
        | "continuation" -> EventKind.Continuation
        | value -> invalidOp (sprintf "invalid stored event kind %s" value)

    let private loadEvidence
        (connection: SqliteConnection)
        (transaction: SqliteTransaction)
        limits
        table
        ownerColumn
        ownerId
        =
        use command = connection.CreateCommand()
        command.Transaction <- transaction

        command.CommandText <-
            sprintf "SELECT kind, reference FROM %s WHERE %s = @owner_id ORDER BY evidence_index;" table ownerColumn

        Rows.parameter command "@owner_id" ownerId
        use reader = command.ExecuteReader()
        let references = ResizeArray<EvidenceRef>()

        while reader.Read() do
            if references.Count = StateLimits.maximumEvidenceReferences limits then
                invalidOp "stored evidence exceeds the configured bound"

            let reference = reader.GetString(1)

            references.Add(
                match reader.GetString(0) with
                | "event" ->
                    EventId.tryParse reference
                    |> Result.defaultWith (fun failure -> invalidOp (sprintf "invalid event evidence: %A" failure))
                    |> EvidenceRef.Event
                | "history" ->
                    HistoryId.tryParse reference
                    |> Result.defaultWith (fun failure -> invalidOp (sprintf "invalid history evidence: %A" failure))
                    |> EvidenceRef.History
                | "content" ->
                    ContentDigest.tryParse reference
                    |> Result.defaultWith (fun failure -> invalidOp (sprintf "invalid content evidence: %A" failure))
                    |> EvidenceRef.Content
                | kind -> invalidOp (sprintf "invalid stored evidence kind %s" kind)
            )

        Evidence.tryCreate (StateLimits.maximumEvidenceReferences limits) (List.ofSeq references)
        |> Result.defaultWith (fun failure -> invalidOp (sprintf "invalid stored evidence: %A" failure))

    let private loadProfile (connection: SqliteConnection) (transaction: SqliteTransaction) limits =
        use command = connection.CreateCommand()
        command.Transaction <- transaction
        command.CommandText <- "SELECT revision, content_id FROM profile WHERE singleton = 1;"
        use reader = command.ExecuteReader()

        if not (reader.Read()) then
            invalidOp "agent store is missing its profile"

        let storedRevision = reader.GetInt64(0)
        let contentId = reader.GetString(1)

        if reader.Read() then
            invalidOp "agent store has duplicate profiles"

        reader.Close()

        let content =
            Rows.loadContent connection transaction (StateLimits.content limits) contentId
            |> StateContent.tryCreate (StateLimits.content limits)
            |> Result.defaultWith (fun failure -> invalidOp (sprintf "invalid stored profile: %A" failure))

        Profile.create (revision storedRevision) content

    let private loadGoals (connection: SqliteConnection) (transaction: SqliteTransaction) limits =
        use command = connection.CreateCommand()
        command.Transaction <- transaction

        command.CommandText <-
            "SELECT goal_id, revision, content_id, status, reason, reason_utf8_bytes FROM goals ORDER BY goal_id;"

        use reader = command.ExecuteReader()
        let rows = ResizeArray<StoredGoal>()

        while reader.Read() do
            if rows.Count = (StateLimits.currentViews limits).maxGoals then
                invalidOp "stored goals exceed the configured bound"

            rows.Add(
                { id = reader.GetString(0)
                  revision = reader.GetInt64(1)
                  contentId = reader.GetString(2)
                  status = reader.GetString(3)
                  reason = optionalString reader 4
                  reasonBytes = optionalInt64 reader 5 }
            )

        reader.Close()

        rows
        |> Seq.map (fun row ->
            let id =
                GoalId.tryParse row.id
                |> Result.defaultWith (fun failure -> invalidOp (sprintf "invalid stored goal identity: %A" failure))

            let content =
                Rows.loadContent connection transaction (StateLimits.content limits) row.contentId
                |> StateContent.tryCreate (StateLimits.content limits)
                |> Result.defaultWith (fun failure -> invalidOp (sprintf "invalid stored goal content: %A" failure))

            let reason () =
                match row.reason, row.reasonBytes with
                | Some value, Some byteLength -> nonBlank byteLength value
                | _ -> invalidOp "stored goal reason is inconsistent"

            let status =
                match row.status with
                | "active" -> GoalStatus.Active
                | "deferred" -> GoalStatus.Deferred(reason ())
                | "retired" -> GoalStatus.Retired(reason ())
                | "completed" ->
                    GoalStatus.Completed(
                        reason (),
                        loadEvidence connection transaction limits "goal_evidence" "goal_id" row.id
                    )
                | value -> invalidOp (sprintf "invalid stored goal status %s" value)

            Goal.create id (revision row.revision) content status)
        |> List.ofSeq

    let private parseConfidence (value: string) =
        match Decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture) with
        | true, parsed ->
            Confidence.tryCreate parsed
            |> Result.defaultWith (fun failure -> invalidOp (sprintf "invalid stored confidence: %A" failure))
        | false, _ -> invalidOp "invalid stored confidence"

    let private loadMemories (connection: SqliteConnection) (transaction: SqliteTransaction) limits =
        use command = connection.CreateCommand()
        command.Transaction <- transaction

        command.CommandText <-
            "SELECT memory_id, revision, content_id, pin, kind, confidence, uncertainty, uncertainty_utf8_bytes, scope, scope_utf8_bytes, known_omissions, known_omissions_utf8_bytes FROM memories ORDER BY memory_id;"

        use reader = command.ExecuteReader()
        let rows = ResizeArray<StoredMemory>()

        while reader.Read() do
            if rows.Count = (StateLimits.currentViews limits).maxMemoryItems then
                invalidOp "stored memories exceed the configured bound"

            rows.Add(
                { id = reader.GetString(0)
                  revision = reader.GetInt64(1)
                  contentId = reader.GetString(2)
                  pin = reader.GetString(3)
                  kind = reader.GetString(4)
                  confidence = optionalString reader 5
                  uncertainty = optionalString reader 6
                  uncertaintyBytes = optionalInt64 reader 7
                  scope = optionalString reader 8
                  scopeBytes = optionalInt64 reader 9
                  knownOmissions = optionalString reader 10
                  knownOmissionsBytes = optionalInt64 reader 11 }
            )

        reader.Close()

        rows
        |> Seq.map (fun row ->
            let id =
                MemoryItemId.tryParse row.id
                |> Result.defaultWith (fun failure -> invalidOp (sprintf "invalid stored memory identity: %A" failure))

            let content =
                Rows.loadContent connection transaction (StateLimits.content limits) row.contentId
                |> StateContent.tryCreate (StateLimits.content limits)
                |> Result.defaultWith (fun failure -> invalidOp (sprintf "invalid stored memory content: %A" failure))

            let required value bytes label =
                match value, bytes with
                | Some text, Some byteLength -> nonBlank byteLength text
                | _ -> invalidOp (sprintf "stored %s is inconsistent" label)

            let kind =
                match row.kind with
                | "note" -> MemoryKind.Note
                | "direct_statement" -> MemoryKind.DirectStatement
                | "observation" -> MemoryKind.Observation
                | "inference" ->
                    match row.confidence with
                    | Some confidence ->
                        MemoryKind.Inference
                            { confidence = parseConfidence confidence
                              uncertainty = required row.uncertainty row.uncertaintyBytes "inference uncertainty" }
                    | None -> invalidOp "stored inference is missing confidence"
                | "summary" ->
                    MemoryKind.Summary
                        { scope = required row.scope row.scopeBytes "summary scope"
                          knownOmissions = required row.knownOmissions row.knownOmissionsBytes "summary omissions" }
                | value -> invalidOp (sprintf "invalid stored memory kind %s" value)

            let pin =
                match row.pin with
                | "unpinned" -> MemoryPin.Unpinned
                | "pinned" -> MemoryPin.Pinned
                | value -> invalidOp (sprintf "invalid stored memory pin %s" value)

            let evidence =
                loadEvidence connection transaction limits "memory_evidence" "memory_id" row.id

            Memory.create id (revision row.revision) (MemoryBody.create content evidence kind) pin)
        |> List.ofSeq

    let private loadThread (connection: SqliteConnection) (transaction: SqliteTransaction) agent threadId =
        use command = connection.CreateCommand()
        command.Transaction <- transaction

        command.CommandText <-
            "SELECT revision, event_position, working_directory, working_directory_utf8_bytes FROM threads WHERE thread_id = @thread_id AND agent_id = @agent_id;"

        Rows.parameter command "@thread_id" (ThreadId.toText threadId)
        Rows.parameter command "@agent_id" (AgentId.toText (Agent.id agent))
        use reader = command.ExecuteReader()

        if not (reader.Read()) then
            invalidOp "event refers to a missing thread"

        let result =
            ThreadContext.create
                threadId
                (revision (reader.GetInt64(0)))
                (eventPosition (reader.GetInt64(1)))
                (nonBlank (reader.GetInt64(3)) (reader.GetString(2)))

        if reader.Read() then
            invalidOp "agent store has duplicate threads"

        result

    let private loadEvent (connection: SqliteConnection) (transaction: SqliteTransaction) limits eventId =
        use command = connection.CreateCommand()
        command.Transaction <- transaction

        command.CommandText <-
            "SELECT thread_id, source_adapter, source_channel, source_principal, source_assurance, reply_adapter, reply_channel, reply_principal, reply_assurance, kind, content_id, status FROM events WHERE event_id = @event_id;"

        Rows.parameter command "@event_id" (EventId.toText eventId)
        use reader = command.ExecuteReader()

        if not (reader.Read()) then
            None
        else
            let threadId =
                ThreadId.tryParse (reader.GetString(0))
                |> Result.defaultWith (fun failure -> invalidOp (sprintf "invalid stored event thread: %A" failure))

            let adapter = reader.GetString(1)
            let channel = reader.GetString(2)

            let principal =
                if reader.IsDBNull(3) then
                    None
                else
                    AuthenticatedPrincipal.tryCreate (reader.GetString(3)) (reader.GetString(4))
                    |> Result.defaultWith (fun failure ->
                        invalidOp (sprintf "invalid stored event principal: %A" failure))
                    |> Some

            let replyPrincipal =
                if reader.IsDBNull(7) then
                    None
                else
                    AuthenticatedPrincipal.tryCreate (reader.GetString(7)) (reader.GetString(8))
                    |> Result.defaultWith (fun failure ->
                        invalidOp (sprintf "invalid stored reply principal: %A" failure))
                    |> Some

            let replyAdapter = reader.GetString(5)
            let replyChannel = reader.GetString(6)
            let kind = parseEventKind (reader.GetString(9))
            let contentId = reader.GetString(10)
            let status = reader.GetString(11)

            if reader.Read() then
                invalidOp "agent store has duplicate events"

            reader.Close()

            let source =
                EventSource.tryCreate adapter channel principal
                |> Result.defaultWith (fun failure -> invalidOp (sprintf "invalid stored event source: %A" failure))

            let replyDestination =
                EventSource.tryCreate replyAdapter replyChannel replyPrincipal
                |> Result.defaultWith (fun failure ->
                    invalidOp (sprintf "invalid stored reply destination: %A" failure))

            let content =
                Rows.loadContent connection transaction (StateLimits.content limits) contentId

            let event =
                AgentEvent.tryAdmit (StateLimits.content limits) eventId threadId source kind content
                |> Result.defaultWith (fun failure -> invalidOp (sprintf "invalid stored event content: %A" failure))

            Some(event, replyDestination, status)

    let internal loadHistoryInTransaction
        limits
        agent
        (connection: SqliteConnection)
        (transaction: SqliteTransaction)
        historyId
        =
        use command = connection.CreateCommand()
        command.Transaction <- transaction

        command.CommandText <-
            "SELECT thread_id, history_position, revision, recorded_at, source_kind, source_identity, source_adapter, source_channel, source_principal, source_assurance, kind, event_kind, detail_kind, content_id, unavailable_reason, unavailable_reason_utf8_bytes FROM history WHERE history_id = @history_id;"

        Rows.parameter command "@history_id" (HistoryId.toText historyId)
        use reader = command.ExecuteReader()

        if not (reader.Read()) then
            None
        else
            let threadId =
                ThreadId.tryParse (reader.GetString(0))
                |> Result.defaultWith (fun failure -> invalidOp (sprintf "invalid stored history thread: %A" failure))

            let position = historyPosition (reader.GetInt64(1))
            let storedRevision = revision (reader.GetInt64(2))
            let recordedAt = Instant(reader.GetInt64(3))

            let source =
                match reader.GetString(4) with
                | "event" ->
                    let principal =
                        if reader.IsDBNull(8) then
                            None
                        else
                            AuthenticatedPrincipal.tryCreate (reader.GetString(8)) (reader.GetString(9))
                            |> Result.defaultWith (fun failure ->
                                invalidOp (sprintf "invalid stored history principal: %A" failure))
                            |> Some

                    EventSource.tryCreate (reader.GetString(6)) (reader.GetString(7)) principal
                    |> Result.defaultWith (fun failure ->
                        invalidOp (sprintf "invalid stored history event source: %A" failure))
                    |> HistorySource.Event
                | "agent" ->
                    AgentId.tryParse (reader.GetString(5))
                    |> Result.defaultWith (fun failure ->
                        invalidOp (sprintf "invalid stored history agent source: %A" failure))
                    |> HistorySource.Agent
                | "action" ->
                    ActionId.tryParse (reader.GetString(5))
                    |> Result.defaultWith (fun failure ->
                        invalidOp (sprintf "invalid stored history action source: %A" failure))
                    |> HistorySource.Action
                | value -> invalidOp (sprintf "invalid stored history source kind %s" value)

            let kind =
                match reader.GetString(10) with
                | "event" when not (reader.IsDBNull(11)) ->
                    HistoryCandidateKind.Event(parseEventKind (reader.GetString(11)))
                | "reply" -> HistoryCandidateKind.Reply
                | "state_change" -> HistoryCandidateKind.StateChange
                | "action_intent" -> HistoryCandidateKind.ActionIntent
                | "action_result" -> HistoryCandidateKind.ActionResult
                | "failure" -> HistoryCandidateKind.Failure
                | value -> invalidOp (sprintf "invalid stored history kind %s" value)

            let detailKind = reader.GetString(12)
            let contentId = optionalString reader 13
            let unavailable = optionalString reader 14
            let unavailableBytes = optionalInt64 reader 15

            if reader.Read() then
                invalidOp "agent store has duplicate history identities"

            reader.Close()

            let detail =
                match detailKind, contentId, unavailable, unavailableBytes with
                | "empty", None, None, None -> HistoryDetail.Empty
                | "available", Some id, None, None ->
                    let content =
                        Rows.loadContent connection transaction (StateLimits.content limits) id
                        |> StateContent.tryCreate (StateLimits.content limits)
                        |> Result.defaultWith (fun failure ->
                            invalidOp (sprintf "invalid stored history content: %A" failure))

                    let rec validateReferences =
                        function
                        | [] -> ()
                        | AgentContent.Text _ :: tail -> validateReferences tail
                        | AgentContent.Media reference :: tail
                        | AgentContent.Reference reference :: tail ->
                            match
                                Content.validateInTransaction
                                    ContentOperation.Validate
                                    (StateLimits.content limits).maxReferencedBytes
                                    (Agent.store agent)
                                    connection
                                    transaction
                                    reference
                            with
                            | Error failure ->
                                invalidOp (sprintf "invalid stored history content reference: %A" failure.reason)
                            | Ok _ -> validateReferences tail

                    validateReferences (StateContent.content content)
                    HistoryDetail.Available content
                | "unavailable", None, Some reason, Some byteLength ->
                    HistoryDetail.Unavailable(nonBlank byteLength reason)
                | _ -> invalidOp "stored history detail is inconsistent"

            Some(HistoryCandidate.create historyId threadId position storedRevision recordedAt source kind detail)

    let private validateReferences
        limits
        agent
        (connection: SqliteConnection)
        (transaction: SqliteTransaction)
        content
        =
        let rec validate =
            function
            | [] -> Ok()
            | AgentContent.Text _ :: tail -> validate tail
            | AgentContent.Media reference :: tail
            | AgentContent.Reference reference :: tail ->
                match
                    Content.validateInTransaction
                        ContentOperation.Validate
                        (StateLimits.content limits).maxReferencedBytes
                        (Agent.store agent)
                        connection
                        transaction
                        reference
                with
                | Error failure -> Error failure.reason
                | Ok _ -> validate tail

        validate content

    let internal validateStateContent
        limits
        agent
        (connection: SqliteConnection)
        (transaction: SqliteTransaction)
        stateContent
        =
        validateReferences limits agent connection transaction (StateContent.content stateContent)

    let internal loadCurrentViewsInTransaction
        limits
        agent
        (connection: SqliteConnection)
        (transaction: SqliteTransaction)
        =
        let profile = loadProfile connection transaction limits
        let goals = loadGoals connection transaction limits
        let memories = loadMemories connection transaction limits

        let views =
            CurrentViews.tryCreate (StateLimits.currentViews limits) profile goals memories
            |> Result.defaultWith (fun failure -> invalidOp (sprintf "invalid stored current views: %A" failure))

        let contents =
            [ yield Profile.content profile
              yield! goals |> List.map Goal.content
              yield! memories |> List.map (Memory.body >> MemoryBody.content) ]

        let rec validateAll =
            function
            | [] -> Ok views
            | head :: tail ->
                match validateStateContent limits agent connection transaction head with
                | Error failure -> Error failure
                | Ok() -> validateAll tail

        validateAll contents

    let internal loadInTransaction
        limits
        agent
        (connection: SqliteConnection)
        (transaction: SqliteTransaction)
        eventId
        =
        match loadEvent connection transaction limits eventId with
        | None -> Error StateFailure.MissingEvent
        | Some(_, _, status) when not (String.Equals(status, "pending", StringComparison.Ordinal)) ->
            Error StateFailure.EventNotPending
        | Some(event, replyDestination, _) ->
            let thread = loadThread connection transaction agent (AgentEvent.thread event)

            match loadCurrentViewsInTransaction limits agent connection transaction with
            | Error failure -> Error(StateFailure.InvalidContentReference failure)
            | Ok views ->
                match validateReferences limits agent connection transaction (AgentEvent.content event) with
                | Error failure -> Error(StateFailure.InvalidContentReference failure)
                | Ok() ->
                    Ok
                        { viewsValue = views
                          threadValue = thread
                          eventValue = event
                          replyDestinationValue = replyDestination }

    let readPending limits agent eventId =
        try
            use connection = Store.openConnection SqliteOpenMode.ReadOnly (Agent.store agent)

            use transaction = connection.BeginTransaction(true)

            match loadInTransaction limits agent connection transaction eventId with
            | Error failure -> Error { eventId = eventId; reason = failure }
            | Ok state ->
                transaction.Commit()
                Ok state
        with
        | :? InvalidOperationException as failure ->
            Error
                { eventId = eventId
                  reason = StateFailure.CorruptStore failure.Message }
        | :? SqliteException as failure ->
            Error
                { eventId = eventId
                  reason = StateFailure.StorageFailure failure.Message }
        | :? IOException as failure ->
            Error
                { eventId = eventId
                  reason = StateFailure.StorageFailure failure.Message }
        | :? UnauthorizedAccessException as failure ->
            Error
                { eventId = eventId
                  reason = StateFailure.StorageFailure failure.Message }
