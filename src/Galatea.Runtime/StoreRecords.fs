namespace Galatea.Runtime

open System
open System.Text.Json
open System.Text.Json.Nodes
open Microsoft.Data.Sqlite
open Galatea.Core

[<RequireQualifiedAccess>]
type internal CallReadiness =
    | Ready
    | Running
    | Scheduled of Instant
    | Blocked of string
    | Settled

module internal Database =
    let command (connection: SqliteConnection) (transaction: SqliteTransaction | null) sql parameters =
        let command = connection.CreateCommand()
        command.Transaction <- transaction
        command.CommandText <- sql

        for name, value in parameters do
            command.Parameters.AddWithValue(name, value) |> ignore

        command

    let execute connection transaction sql parameters =
        use command = command connection transaction sql parameters
        command.ExecuteNonQuery()

    let scalar connection transaction sql parameters =
        use command = command connection transaction sql parameters
        command.ExecuteScalar()

    let query connection transaction sql parameters read =
        use command = command connection transaction sql parameters
        use reader = command.ExecuteReader()

        [ while reader.Read() do
              yield read reader ]

    let require =
        function
        | Ok value -> value
        | Error error -> invalidOp (sprintf "%A" error)

    let requireDispatch =
        function
        | Ok value -> value
        | Error error -> raise (DispatchException error)

    let blob value = Serialization.encode value |> box

    let optionalText value =
        value |> Option.map box |> Option.defaultValue (box DBNull.Value)

type internal StoreTransaction =
    { connection: SqliteConnection
      transaction: SqliteTransaction
      checks: Set<string>
      limits: ExecutionLimits }

module internal StoreRecords =
    let execute (transaction: StoreTransaction) sql parameters =
        Database.execute transaction.connection transaction.transaction sql parameters

    let scalar (transaction: StoreTransaction) sql parameters =
        Database.scalar transaction.connection transaction.transaction sql parameters

    let query (transaction: StoreTransaction) sql parameters read =
        Database.query transaction.connection transaction.transaction sql parameters read

    // A list node shares its immutable prefix with later requests.
    let private saveContext transaction parent (value: JsonNode) =
        let bytes = Utf8.encode (value.ToJsonString())

        let id =
            Serialization.encode (parent, bytes)
            |> ContentDigest.compute
            |> ContentDigest.toText

        execute
            transaction
            "INSERT INTO request_context(id, parent, payload) VALUES (@id, @parent, @payload) ON CONFLICT(id) DO NOTHING;"
            [ "@id", box id
              "@parent", Database.optionalText parent
              "@payload", box bytes ]
        |> ignore

        id

    let private contextFields = [ "prefix"; "tools"; "conversation"; "envelopes" ]

    let private saveRequest transaction (node: JsonObject) =
        for field in [ "prefix"; "tools" ] do
            node[field] <- JsonValue.Create(saveContext transaction None (node[field] |> nonNull))

        for field in [ "conversation"; "envelopes" ] do
            let mutable tail = None

            for item in (node[field] |> nonNull).AsArray() do
                tail <- Some(saveContext transaction tail (item |> nonNull))

            node[field] <- tail |> Option.map JsonValue.Create |> Option.toObj

    let private restoreRequest transaction (node: JsonObject) =
        let roots =
            contextFields
            |> List.choose (fun field ->
                node[field]
                |> Option.ofObj
                |> Option.map (fun value -> value.GetValue<string>()))

        // Fetch the shared ancestry once, rather than issuing a query per item.
        let nodes =
            query
                transaction
                """WITH RECURSIVE needed(id) AS (
                       SELECT value FROM json_each(@roots)
                       UNION
                       SELECT c.parent FROM request_context c JOIN needed n ON c.id = n.id WHERE c.parent IS NOT NULL
                   )
                   SELECT c.id, c.parent, c.payload FROM request_context c JOIN needed n ON c.id = n.id;"""
                [ "@roots", box (Utf8.decode (Serialization.encode roots)) ]
                (fun reader ->
                    let id = reader.GetString 0
                    let parent = if reader.IsDBNull 1 then None else Some(reader.GetString 1)
                    let bytes = reader.GetFieldValue<byte[]> 2

                    let digest =
                        Serialization.encode (parent, bytes)
                        |> ContentDigest.compute
                        |> ContentDigest.toText

                    if digest <> id then
                        raise (JsonException "Stored request context digest does not match.")

                    id, (parent, bytes))
            |> Map.ofList

        let read id =
            match nodes.TryFind id with
            | Some(parent, bytes) -> parent, JsonNode.Parse(Utf8.decode bytes) |> nonNull
            | None -> raise (JsonException "Stored request context is missing.")

        for field in [ "prefix"; "tools" ] do
            node[field] <- read ((node[field] |> nonNull).GetValue<string>()) |> snd

        for field in [ "conversation"; "envelopes" ] do
            let mutable tail =
                node[field]
                |> Option.ofObj
                |> Option.map (fun value -> value.GetValue<string>())

            let mutable items = []

            while tail.IsSome do
                let parent, item = read tail.Value
                items <- item :: items
                tail <- parent

            let array = JsonArray()

            for item in items do
                array.Add item

            node[field] <- array

    let encodeAttempt transaction (attempt: Attempt) =
        let node = JsonNode.Parse(Utf8.decode (Serialization.encode attempt)) |> nonNull

        node["request"]
        |> Option.ofObj
        |> Option.iter (fun request -> saveRequest transaction (request.AsObject()))

        Utf8.encode (node.ToJsonString()) |> box

    let decodeAttempt transaction (bytes: byte[]) =
        try
            let node = JsonNode.Parse(Utf8.decode bytes) |> nonNull

            node["request"]
            |> Option.ofObj
            |> Option.iter (fun request -> restoreRequest transaction (request.AsObject()))

            Serialization.decode<Attempt> (Utf8.encode (node.ToJsonString()))
        with
        | :? InvalidOperationException as failure -> raise (JsonException("Invalid stored Attempt.", failure))
        | :? DispatchException as failure -> raise (JsonException("Invalid stored Attempt.", failure))
        | :? ArgumentException as failure -> raise (JsonException("Invalid stored Attempt.", failure))

    let nextPosition transaction =
        scalar
            transaction
            "UPDATE metadata SET next_position = next_position + 1 WHERE id = 1 RETURNING next_position - 1;"
            []
        |> unbox<int64>

    let sessionIn transaction id =
        query
            transaction
            "SELECT payload FROM sessions WHERE id = @id;"
            [ "@id", box (SessionId.toText id) ]
            (fun reader -> Serialization.decode<Session> (reader.GetFieldValue<byte[]> 0))
        |> List.tryHead

    let controlsIn transaction id =
        query
            transaction
            "SELECT controls FROM sessions WHERE id = @id;"
            [ "@id", box (SessionId.toText id) ]
            (fun reader -> Serialization.decode<ControlState> (reader.GetFieldValue<byte[]> 0))
        |> List.tryHead
        |> Option.defaultWith (fun () -> Dispatch.reject "Session not found.")

    let rec effectiveSessionIn transaction id =
        sessionIn transaction id
        |> Option.map (fun session ->
            match session.assignment with
            | None -> session
            | Some assignment ->
                let parent = effectiveSessionIn transaction assignment.parent |> Option.get

                { session with
                    binding = Authority.inheritScope parent.binding session.binding })

    let saveControls transaction id controls =
        execute
            transaction
            "UPDATE sessions SET controls = @controls, ended = @ended WHERE id = @id;"
            [ "@id", box (SessionId.toText id)
              "@controls", Database.blob controls
              "@ended", box (if controls.ended then 1 else 0) ]
        |> ignore

    let rootSessionIn transaction id =
        scalar transaction "SELECT root_id FROM sessions WHERE id = @id;" [ "@id", box (SessionId.toText id) ]
        |> unbox<string>
        |> SessionId.tryParse
        |> Database.require

    let budgetUsageIn transaction session =
        scalar
            transaction
            "SELECT COALESCE(SUM(a.charge), 0) FROM attempts a JOIN calls c ON c.id = a.call_id JOIN sessions s ON s.id = c.session_id WHERE s.root_id = @session;"
            [ "@session", box (SessionId.toText (rootSessionIn transaction session)) ]
        |> unbox<int64>

    let rec dispatchControlsIn transaction id =
        let own = controlsIn transaction id

        match sessionIn transaction id |> Option.bind _.assignment with
        | None -> own
        | Some assignment ->
            let parent = dispatchControlsIn transaction assignment.parent

            let admitted, cancelled =
                query
                    transaction
                    "SELECT position, cancelled FROM calls WHERE id = @id;"
                    [ "@id", box (CallId.toText assignment.call) ]
                    (fun reader -> reader.GetInt64 0, reader.GetInt64 1 <> 0L)
                |> List.exactlyOne

            { own with
                paused = own.paused || parent.paused
                budgetPaused = own.budgetPaused || parent.budgetPaused
                budget = parent.budget
                ended = own.ended || parent.ended || cancelled || admitted < parent.cancelPosition
                cancelPosition = max own.cancelPosition parent.cancelPosition }

    let callIn transaction id =
        query
            transaction
            "SELECT payload, state FROM calls WHERE id = @id;"
            [ "@id", box (CallId.toText id) ]
            (fun reader ->
                if reader.IsDBNull 0 then
                    Dispatch.reject "Call detail is unavailable after retention."

                Serialization.decode<Call> (reader.GetFieldValue<byte[]> 0), reader.GetString 1)
        |> List.tryHead
        |> Option.defaultWith (fun () -> Dispatch.reject "Call not found.")

    let isGoalNotice (call: Call) =
        match call.target with
        | CallTarget.Reply(_, Some _) -> true
        | _ -> false

    let callCancelled transaction (call: Call) =
        let controls = dispatchControlsIn transaction call.session

        (controls.ended && not (isGoalNotice call))
        || call.position < controls.cancelPosition
        || (scalar transaction "SELECT cancelled FROM calls WHERE id = @id;" [ "@id", box (CallId.toText call.id) ]
            |> unbox<int64>
            <> 0L)

    let attemptIn transaction id =
        query
            transaction
            "SELECT payload FROM attempts WHERE id = @id;"
            [ "@id", box (AttemptId.toText id) ]
            (fun reader ->
                if reader.IsDBNull 0 then
                    Dispatch.reject "Attempt detail is unavailable after retention."

                decodeAttempt transaction (reader.GetFieldValue<byte[]> 0))
        |> List.tryHead
        |> Option.defaultWith (fun () -> Dispatch.reject "Attempt not found.")

    let executionCount transaction id =
        let attempts =
            query
                transaction
                "SELECT payload FROM attempts WHERE call_id = @id ORDER BY number DESC;"
                [ "@id", box (CallId.toText id) ]
                (fun reader -> decodeAttempt transaction (reader.GetFieldValue<byte[]> 0))

        attempts
        |> List.takeWhile (fun attempt -> attempt.kind <> AttemptKind.Reconcile)
        |> List.length

    let outcomeName outcome =
        match outcome with
        | CallOutcome.Returned _ -> "returned"
        | CallOutcome.Refused _ -> "refused"
        | CallOutcome.Failed _ -> "failed"
        | CallOutcome.RetryAt _ -> "retry"
        | CallOutcome.Indeterminate _ -> "indeterminate"

    let recordMetadata transaction session value name source parent outcome usage started completed covered =
        let owner =
            sessionIn transaction session
            |> Option.defaultWith (fun () -> Dispatch.reject "Session not found.")

        let bytes = Serialization.encode value

        Database.blob
            {| digest = ContentDigest.compute bytes |> ContentDigest.toText
               byteLength = bytes.LongLength
               principal =
                source
                |> Option.map (fun (value: InputSource) -> value.principal)
                |> Option.defaultValue owner.principal
               channel = source |> Option.map _.channel |> Option.defaultValue owner.channel
               source = source
               parent = parent |> Option.map CallId.toText
               name = name
               outcome = outcome
               usage = usage
               startedAt = started
               completedAt = completed
               coveredThrough = covered |}

    let inputMetadata transaction (input: Input) =
        let parent =
            match input.source.origin with
            | InputOrigin.Call id -> Some id
            | _ -> None

        let covered =
            match input.kind with
            | InputKind.Summary position -> Some position
            | _ -> None

        recordMetadata
            transaction
            input.session
            input
            (sprintf "%A" input.kind)
            (Some input.source)
            parent
            None
            None
            None
            None
            covered

    let callMetadata transaction (call: Call) =
        let name =
            match call.target with
            | CallTarget.Model -> "model"
            | CallTarget.Reply _ -> "reply"
            | CallTarget.Tool(tool, _) -> tool.name

        recordMetadata transaction call.session call name None call.parent None None None None None

    let attemptMetadata transaction (attempt: Attempt) =
        let call, _ = callIn transaction attempt.call

        recordMetadata
            transaction
            call.session
            attempt
            (sprintf "%A" attempt.kind)
            None
            (Some call.id)
            (attempt.outcome |> Option.map outcomeName)
            (Some attempt.usage)
            (Some attempt.startedAt)
            attempt.completedAt
            None

    let rememberContent transaction kind identity contents =
        execute
            transaction
            "DELETE FROM record_content WHERE record_kind = @kind AND record_id = @id;"
            [ "@kind", box kind; "@id", box identity ]
        |> ignore

        for reference in contents |> List.collect AgentContent.references |> List.distinct do
            execute
                transaction
                "INSERT OR IGNORE INTO record_content(record_kind, record_id, digest) VALUES (@kind, @id, @digest);"
                [ "@kind", box kind
                  "@id", box identity
                  "@digest", box (ExactContentRef.digest reference |> ContentDigest.toText) ]
            |> ignore

    let grantContent transaction session position content =
        for reference in AgentContent.references content do
            execute
                transaction
                "INSERT OR IGNORE INTO content_access(session_id, digest, position) VALUES (@session, @digest, @position);"
                [ "@session", box (SessionId.toText session)
                  "@position", box position
                  "@digest", box (ContentDigest.toText (ExactContentRef.digest reference)) ]
            |> ignore

    let recordAttemptEvidence transaction (attempt: Attempt) =
        let transcript =
            List.choose (function
                | TranscriptItem.Input(_, body)
                | TranscriptItem.AssistantText body
                | TranscriptItem.ToolResult(_, body) -> Some body
                | _ -> None)

        let request =
            attempt.request
            |> Option.toList
            |> List.collect (fun request ->
                let retained =
                    match request.purpose with
                    | ModelPurpose.Compact cut -> transcript cut.retained
                    | _ -> []

                request.prefix :: (transcript request.conversation @ retained))

        let outcome =
            match attempt.outcome with
            | Some(CallOutcome.Returned(AttemptOutput.Model response)) ->
                response.items
                |> List.choose (function
                    | ModelItem.Text body -> Some body
                    | _ -> None)
            | Some(CallOutcome.Returned(AttemptOutput.Content body)) -> Option.toList body
            | Some(CallOutcome.Returned(AttemptOutput.Check report)) -> [ report.details ]
            | Some(CallOutcome.Refused problem)
            | Some(CallOutcome.Failed problem)
            | Some(CallOutcome.RetryAt(_, problem))
            | Some(CallOutcome.Indeterminate problem) -> [ problem.detail ]
            | None -> []

        rememberContent transaction "attempt" (AttemptId.toText attempt.id) (request @ outcome)

        if attempt.outcome.IsSome then
            let call, _ = callIn transaction attempt.call

            match call.target with
            | CallTarget.Tool(_, None) ->
                for body in outcome do
                    grantContent transaction call.session attempt.position body
            | _ -> ()

            match call.target with
            | CallTarget.Tool(tool, _) when tool.name = "check" ->
                let name =
                    try
                        use arguments = System.Text.Json.JsonDocument.Parse(ExactText.value tool.arguments)

                        match arguments.RootElement.TryGetProperty "name" with
                        | true, value -> value.GetString() |> Option.ofObj
                        | _ -> None
                    with _ ->
                        None

                let result =
                    match attempt.outcome with
                    | Some(CallOutcome.Returned(AttemptOutput.Check report)) ->
                        let requirement, version, verdict =
                            report.requirement, report.version, report.verdict

                        if verdict = CheckVerdict.Pass && version.IsNone then
                            Dispatch.reject "A passing check must identify its input version."

                        if name <> Some requirement || not (Set.contains requirement transaction.checks) then
                            Dispatch.reject "The result does not match a configured check requested by this Call."

                        Some(requirement, version, verdict)
                    | Some(CallOutcome.Returned _) ->
                        Dispatch.reject "A check must return its observed verdict and input version."
                    | Some(CallOutcome.Refused _ | CallOutcome.Failed _ | CallOutcome.Indeterminate _) ->
                        name |> Option.map (fun name -> name, None, CheckVerdict.Unknown)
                    | _ -> None

                for requirement, version, verdict in Option.toList result do
                    execute
                        transaction
                        "INSERT INTO check_results(attempt_id, requirement, version, verdict, adapter) VALUES (@attempt, @requirement, @version, @verdict, @adapter);"
                        [ "@attempt", box (AttemptId.toText attempt.id)
                          "@requirement", box requirement
                          "@version", version |> Option.map ContentDigest.toText |> Database.optionalText
                          "@verdict", box (CheckResults.verdict verdict)
                          "@adapter", box call.adapterFingerprint ]
                    |> ignore
            | _ when
                (match attempt.outcome with
                 | Some(CallOutcome.Returned(AttemptOutput.Check _)) -> true
                 | _ -> false)
                ->
                Dispatch.reject "Only a named check can return check evidence."
            | _ -> ()

    let appendInput transaction (input: Input) meaning =
        grantContent transaction input.session input.position input.content
        rememberContent transaction "input" (InputId.toText input.id) [ input.content ]

        execute
            transaction
            "INSERT INTO inputs(id, session_id, position, kind, meaning_digest, metadata, payload, useful) VALUES (@id, @session, @position, @kind, @meaning, @metadata, @payload, @useful);"
            [ "@id", box (InputId.toText input.id)
              "@session", box (SessionId.toText input.session)
              "@position", box input.position
              "@kind",
              box (
                  match input.kind with
                  | InputKind.Summary _ -> "summary"
                  | InputKind.Presentation -> "presentation"
                  | InputKind.Control -> "control"
                  | InputKind.Message -> "message"
                  | InputKind.ContextOnly _ -> "context_only"
                  | InputKind.ToolResult _ -> "result"
                  | InputKind.PendingResult _ -> "pending"
                  | InputKind.Completion -> "completion"
                  | InputKind.Continuation -> "continuation"
              )
              "@meaning", box meaning
              "@useful",
              box (
                  match input.kind with
                  | InputKind.PendingResult _
                  | InputKind.Presentation
                  | InputKind.ContextOnly _
                  | InputKind.Control -> 0
                  | _ -> 1
              )
              "@metadata", inputMetadata transaction input
              "@payload", Database.blob input ]
        |> ignore

    let appendCall transaction (call: Call) =
        match call.target with
        | CallTarget.Reply(content, _) ->
            grantContent transaction call.session call.position content
            rememberContent transaction "call" (CallId.toText call.id) [ content ]
        | _ -> ()

        let kind =
            match call.target with
            | CallTarget.Model -> "model"
            | CallTarget.Tool _ -> "tool"
            | CallTarget.Reply _ -> "reply"

        let revision =
            match call.parent with
            | Some parent ->
                scalar
                    transaction
                    "SELECT goal_revision FROM calls WHERE id = @id;"
                    [ "@id", box (CallId.toText parent) ]
            | None ->
                scalar
                    transaction
                    "SELECT revision FROM goals WHERE session_id = @session AND state IN ('active', 'waiting');"
                    [ "@session", box (SessionId.toText call.session) ]

        execute
            transaction
            "INSERT INTO calls(id, session_id, position, parent_id, goal_revision, exclusion_key, kind, state, initial_result, metadata, payload) VALUES (@id, @session, @position, @parent, @revision, @key, @kind, 'admitted', @initial, @metadata, @payload);"
            [ "@id", box (CallId.toText call.id)
              "@session", box (SessionId.toText call.session)
              "@position", box call.position
              "@parent", call.parent |> Option.map CallId.toText |> Database.optionalText
              "@revision", if isNull revision then box DBNull.Value else revision
              "@key", Database.optionalText call.exclusionKey
              "@kind", box kind
              "@initial",
              box (
                  match call.target with
                  | CallTarget.Tool(_, None) -> 1
                  | _ -> 0
              )
              "@metadata", callMetadata transaction call
              "@payload", Database.blob call ]
        |> ignore

    let presentationEpochIn transaction session =
        let binding = (effectiveSessionIn transaction session |> Option.get).binding

        let bindingDigest =
            Serialization.encode binding |> ContentDigest.compute |> ContentDigest.toText

        let summary =
            query
                transaction
                "SELECT id FROM inputs WHERE session_id = @session AND kind = 'summary' AND retired = 0 ORDER BY position DESC LIMIT 1;"
                [ "@session", box (SessionId.toText session) ]
                (fun reader -> reader.GetString 0)
            |> List.tryHead
            |> Option.defaultValue "initial"

        let restored =
            query
                transaction
                "SELECT id FROM inputs WHERE session_id = @session AND kind = 'control' AND meaning_digest = 'restore' ORDER BY position DESC LIMIT 1;"
                [ "@session", box (SessionId.toText session) ]
                (fun reader -> reader.GetString 0)
            |> List.tryHead

        let epoch =
            restored
            |> Option.map (fun id -> summary + ":restore:" + id)
            |> Option.defaultValue summary
            |> fun epoch -> epoch + ":binding:" + bindingDigest

        let epoch =
            match sessionIn transaction session |> Option.bind _.assignment with
            | None -> epoch
            | Some assignment -> epoch + ":brief:" + string assignment.revision

        match
            query
                transaction
                "SELECT payload FROM goals WHERE session_id = @session;"
                [ "@session", box (SessionId.toText session) ]
                (fun reader -> Serialization.decode<Goal> (reader.GetFieldValue<byte[]> 0))
            |> List.tryHead
        with
        | None -> epoch
        | Some goal -> epoch + ":goal:" + string goal.revision + ":" + string (Goals.isOpen goal)

    let validateBinding transaction session binding =
        if (effectiveSessionIn transaction session |> Option.get).binding <> binding then
            raise (DispatchException DispatchError.StaleRequest)

    let validateCancellation transaction session expected =
        expected
        |> Option.iter (fun position ->
            if (dispatchControlsIn transaction session).cancelPosition <> position then
                raise (DispatchException DispatchError.StaleRequest))

    let validatePresentation transaction session =
        let presented =
            scalar
                transaction
                "SELECT presentation_epoch FROM sessions WHERE id = @session;"
                [ "@session", box (SessionId.toText session) ]

        if
            not (isNull presented || presented = box DBNull.Value)
            && presented <> box (presentationEpochIn transaction session)
        then
            raise (DispatchException DispatchError.StaleRequest)

    let validateTurnInputs transaction (request: TurnRequest) =
        validatePresentation transaction request.session

        if
            request.inputs.IsEmpty
            || (request.inputs |> List.distinct).Length <> request.inputs.Length
        then
            Dispatch.reject "A turn requires distinct ready Inputs."

        let inputs =
            request.inputs
            |> List.map (fun id ->
                query
                    transaction
                    "SELECT payload FROM inputs WHERE id = @id AND session_id = @session AND consumed_by IS NULL AND retired = 0;"
                    [ "@id", box (InputId.toText id)
                      "@session", box (SessionId.toText request.session) ]
                    (fun reader -> Serialization.decode<Input> (reader.GetFieldValue<byte[]> 0))
                |> List.tryHead
                |> Option.defaultWith (fun () -> Dispatch.reject "Turn input is no longer ready."))

        let expected = Transcript.appendInputs [] inputs

        if
            request.conversation.Length < expected.Length
            || List.skip (request.conversation.Length - expected.Length) request.conversation
               <> expected
        then
            Dispatch.reject "Request must end with its exact ready Inputs, with native results first."

    let rec callDeadlineIn transaction (call: Call) =
        if isGoalNotice call then
            None
        else
            let assignment = sessionIn transaction call.session |> Option.bind _.assignment

            let goal =
                query
                    transaction
                    "SELECT payload FROM goals WHERE session_id = @session AND state IN ('active', 'waiting');"
                    [ "@session", box (SessionId.toText call.session) ]
                    (fun reader -> Serialization.decode<Goal> (reader.GetFieldValue<byte[]> 0))
                |> List.tryHead
                |> Option.bind (fun goal -> goal.definition.deadline)

            [ goal
              assignment |> Option.bind (fun value -> value.brief.deadline)
              assignment
              |> Option.bind (fun value -> callIn transaction value.call |> fst |> callDeadlineIn transaction) ]
            |> List.choose id
            |> List.sort
            |> List.tryHead

    let canDeliverReplyIn transaction sessionId =
        match sessionIn transaction sessionId |> Option.bind _.assignment with
        | None -> true
        | Some assignment when assignment.review.IsSome -> true
        | Some assignment ->
            scalar
                transaction
                "SELECT COUNT(*) FROM inputs WHERE session_id = @parent AND kind = 'message' AND consumed_by IS NULL AND retired = 0;"
                [ "@parent", box (SessionId.toText assignment.parent) ]
            |> unbox<int64>
            |> fun pending -> pending < int64 transaction.limits.maxPendingInputs

    let callReadinessIn transaction (call: Call) (Instant now) =
        let state, contextWait, due =
            query
                transaction
                "SELECT state, context_wait, eligible_at FROM calls WHERE id = @id;"
                [ "@id", box (CallId.toText call.id) ]
                (fun reader -> reader.GetString 0, reader.GetInt64 1 <> 0L, reader.GetInt64 2)
            |> List.exactlyOne

        if state = "running" then
            CallReadiness.Running
        elif state = "settled" then
            CallReadiness.Settled
        elif state <> "admitted" then
            CallReadiness.Blocked "Call is not eligible to start."
        else
            let controls = dispatchControlsIn transaction call.session

            if
                callDeadlineIn transaction call
                |> Option.exists (fun (Instant deadline) -> now >= deadline)
            then
                CallReadiness.Blocked "The task deadline has expired."
            elif
                callCancelled transaction call
                || ((controls.paused || controls.budgetPaused) && not (isGoalNotice call))
            then
                CallReadiness.Blocked "Session does not permit dispatch."
            elif contextWait then
                CallReadiness.Blocked "Call is waiting for a smaller context."
            elif due > now then
                CallReadiness.Scheduled(Instant due)
            elif
                (match call.target with
                 | CallTarget.Reply _ -> not (canDeliverReplyIn transaction call.session)
                 | _ -> false)
            then
                CallReadiness.Blocked "Reply destination has no capacity."
            else
                CallReadiness.Ready

    let claimIn transaction (call: Call) request now =
        let controls = dispatchControlsIn transaction call.session

        match callReadinessIn transaction call now with
        | CallReadiness.Ready -> ()
        | CallReadiness.Scheduled _ -> Dispatch.reject "Call retry is not due."
        | CallReadiness.Blocked reason -> Dispatch.reject reason
        | _ -> Dispatch.reject "Call is not eligible to start."

        let count =
            scalar transaction "SELECT COUNT(*) FROM calls WHERE state = 'running';" []
            |> unbox<int64>

        if count >= int64 transaction.limits.maxRunningCalls then
            Dispatch.reject "Running Call capacity is full."

        match call.exclusionKey with
        | Some key ->
            let preceding =
                scalar
                    transaction
                    "SELECT COUNT(*) FROM calls WHERE exclusion_key = @key AND id <> @id AND (state = 'running' OR (state IN ('admitted', 'blocked') AND context_wait = 0 AND position < @position));"
                    [ "@key", box key
                      "@id", box (CallId.toText call.id)
                      "@position", box call.position ]
                |> unbox<int64>

            if preceding > 0L then
                Dispatch.reject "Exclusion key is occupied."
        | None -> ()

        let reservation =
            match request with
            | None -> 0L
            | Some(request: TurnRequest) ->
                let providerRunning =
                    scalar transaction "SELECT COUNT(*) FROM calls WHERE kind = 'model' AND state = 'running';" []
                    |> unbox<int64>

                if providerRunning >= int64 transaction.limits.maxProviderTurns then
                    Dispatch.reject "Provider capacity is full."
                // Conservative UTF-8 estimate, including declarations and the actual conversation.
                let estimate = Context.estimate request + transaction.limits.maxOutputTokens

                let charged =
                    scalar
                        transaction
                        "SELECT COALESCE(SUM(a.charge), 0) FROM attempts a JOIN calls c ON c.id = a.call_id JOIN sessions s ON s.id = c.session_id WHERE s.root_id = @session;"
                        [ "@session", box (SessionId.toText (rootSessionIn transaction call.session)) ]
                    |> unbox<int64>

                if
                    controls.budget
                    |> Option.exists (fun budget -> estimate > budget - min budget charged)
                then
                    raise (DispatchException DispatchError.BudgetInsufficient)

                estimate

        let changed =
            execute
                transaction
                "UPDATE calls SET state = 'running' WHERE id = @id AND state = 'admitted';"
                [ "@id", box (CallId.toText call.id) ]

        if changed <> 1 then
            Dispatch.reject "Call is not eligible to start."

        let number =
            scalar
                transaction
                "SELECT COALESCE(MAX(number), 0) + 1 FROM attempts WHERE call_id = @id;"
                [ "@id", box (CallId.toText call.id) ]
            |> unbox<int64>

        let attempt =
            { id =
                AttemptId.derive [ CallId.toText call.id; string (number: int64) ]
                |> Database.require
              call = call.id
              number = number
              position = nextPosition transaction
              kind = AttemptKind.Execute
              startedAt = now
              completedAt = None
              request = request
              outcome = None
              usage = ModelUsage.unknown }

        execute
            transaction
            "INSERT INTO attempts(id, call_id, number, position, request_position, completed, charge, purpose, metadata, payload) VALUES (@id, @call, @number, @position, @request_position, 0, @charge, @purpose, @metadata, @payload);"
            [ "@id", box (AttemptId.toText attempt.id)
              "@call", box (CallId.toText call.id)
              "@number", box number
              "@position", box attempt.position
              "@request_position",
              (if request.IsSome then
                   box attempt.position
               else
                   box DBNull.Value)
              "@charge", box reservation
              "@purpose",
              request
              |> Option.map (fun value ->
                  match value.purpose with
                  | ModelPurpose.Respond -> "respond"
                  | ModelPurpose.Compact _ -> "compact")
              |> Database.optionalText
              "@metadata", attemptMetadata transaction attempt
              "@payload", encodeAttempt transaction attempt ]
        |> ignore

        recordAttemptEvidence transaction attempt
        attempt

    let completeIn transaction attemptId outcome state now =
        let attempt = attemptIn transaction attemptId

        if attempt.completedAt.IsSome then
            Dispatch.reject "Attempt already completed."

        let call, current = callIn transaction attempt.call

        if current <> "running" then
            Dispatch.reject "Call is no longer running."

        let completed =
            { attempt with
                position = nextPosition transaction
                completedAt = Some now
                outcome = Some outcome
                usage =
                    (match outcome with
                     | CallOutcome.Returned(AttemptOutput.Model response) ->
                         ModelUsage.merge attempt.usage response.usage
                     | _ -> attempt.usage) }

        let changed =
            execute
                transaction
                "UPDATE attempts SET position = @position, completed = 1, recorded_at = CAST(unixepoch('subsec') * 1000 AS INTEGER), metadata = @metadata, payload = @payload WHERE id = @id AND completed = 0;"
                [ "@position", box completed.position
                  "@metadata", attemptMetadata transaction completed
                  "@payload", encodeAttempt transaction completed
                  "@id", box (AttemptId.toText completed.id) ]

        if changed <> 1 then
            invalidOp "Attempt changed during completion."

        match outcome with
        | CallOutcome.Returned(AttemptOutput.Model _) ->
            match completed.usage.inputTokens, completed.usage.outputTokens with
            | Some input, Some output when input >= 0L && output >= 0L && input <= System.Int64.MaxValue - output ->
                execute
                    transaction
                    "UPDATE attempts SET charge = @charge WHERE id = @id;"
                    [ "@id", box (AttemptId.toText completed.id); "@charge", box (input + output) ]
                |> ignore
            | _ -> ()
        | CallOutcome.Refused _ ->
            execute
                transaction
                "UPDATE attempts SET charge = 0 WHERE id = @id;"
                [ "@id", box (AttemptId.toText completed.id) ]
            |> ignore
        | _ -> ()

        execute
            transaction
            "UPDATE calls SET state = @state WHERE id = @id;"
            [ "@state", box state; "@id", box (CallId.toText call.id) ]
        |> ignore

        recordAttemptEvidence transaction completed
        call, completed

    let content limits text =
        ExactText.tryCreate limits.maxInlineUtf8Bytes text
        |> Database.require
        |> ContentPart.Text
        |> List.singleton
        |> AgentContent.tryCreate limits
        |> Database.require

    let derivedInput transaction session sourceCall suffix kind body =
        let owner =
            sessionIn transaction session
            |> Option.defaultWith (fun () -> Dispatch.reject "Session not found.")

        let input =
            { id = InputId.derive [ CallId.toText sourceCall; suffix ] |> Database.require
              session = session
              position = nextPosition transaction
              source =
                { principal = owner.principal
                  channel = owner.channel
                  origin = InputOrigin.Call sourceCall }
              kind = kind
              content = body }

        appendInput transaction input (ContentDigest.compute (Serialization.encode input) |> ContentDigest.toText)

        let controls = dispatchControlsIn transaction session
        let call, _ = callIn transaction sourceCall

        if callCancelled transaction call then
            let sql =
                match kind with
                | InputKind.ToolResult _
                | InputKind.PendingResult _ when not controls.ended -> "UPDATE inputs SET useful = 0 WHERE id = @id;"
                | _ -> "UPDATE inputs SET retired = 1 WHERE id = @id;"

            execute transaction sql [ "@id", box (InputId.toText input.id) ] |> ignore

        input

    let deliverToolResult transaction (call: Call) (outcome: CallOutcome<AttemptOutput>) completionSuffix body =
        match call.target with
        | CallTarget.Tool(_, Some providerCallId) ->
            let initial =
                scalar
                    transaction
                    "SELECT initial_result FROM calls WHERE id = @id;"
                    [ "@id", box (CallId.toText call.id) ]
                |> unbox<int64>

            let deferred =
                match outcome with
                | CallOutcome.Returned _ ->
                    scalar
                        transaction
                        "SELECT COUNT(*) FROM deferred_results WHERE call_id = @call;"
                        [ "@call", box (CallId.toText call.id) ]
                    |> unbox<int64> > 0L
                | _ -> false

            let input =
                if deferred && initial <> 0L then
                    None
                else
                    let kind, suffix =
                        if deferred then
                            InputKind.PendingResult providerCallId, "initial"
                        elif initial = 0L then
                            InputKind.ToolResult providerCallId, "initial"
                        else
                            InputKind.Completion, completionSuffix

                    Some(derivedInput transaction call.session call.id suffix kind body)

            execute
                transaction
                "UPDATE calls SET initial_result = 1 WHERE id = @id;"
                [ "@id", box (CallId.toText call.id) ]
            |> ignore

            input
        | _ -> None

    let cancelCalls transaction contentLimits sessionId now (revision: int64 option) =
        execute
            transaction
            "UPDATE calls SET cancelled = 1 WHERE session_id = @session AND (@revision IS NULL OR goal_revision = @revision);"
            [ "@session", box (SessionId.toText sessionId)
              "@revision", revision |> Option.map box |> Option.defaultValue (box DBNull.Value) ]
        |> ignore

        execute
            transaction
            "UPDATE deferred_results SET state = 'cancelled', payload = NULL WHERE call_id IN (SELECT id FROM calls WHERE session_id = @session AND cancelled = 1) AND state = 'pending';"
            [ "@session", box (SessionId.toText sessionId) ]
        |> ignore

        execute
            transaction
            "DELETE FROM record_content WHERE record_kind = 'deferred' AND record_id IN (SELECT call_id FROM deferred_results WHERE session_id = @session AND state = 'cancelled');"
            [ "@session", box (SessionId.toText sessionId) ]
        |> ignore

        execute
            transaction
            "UPDATE inputs SET useful = 0, retired = CASE WHEN kind IN ('result', 'pending', 'presentation') THEN retired ELSE 1 END WHERE session_id = @session AND consumed_by IS NULL AND json_extract(metadata, '$.parent') IN (SELECT id FROM calls WHERE cancelled = 1);"
            [ "@session", box (SessionId.toText sessionId) ]
        |> ignore

        let requests =
            query
                transaction
                "SELECT a.payload FROM attempts a JOIN calls c ON c.id = a.call_id WHERE c.session_id = @session AND c.cancelled = 1 AND c.kind = 'model' AND c.state <> 'settled' AND a.purpose IS NOT NULL;"
                [ "@session", box (SessionId.toText sessionId) ]
                (fun reader -> decodeAttempt transaction (reader.GetFieldValue<byte[]> 0))
            |> List.choose _.request

        for request in requests do
            for input in request.inputs do
                execute
                    transaction
                    "UPDATE inputs SET useful = 0 WHERE id = @id AND consumed_by IS NULL;"
                    [ "@id", box (InputId.toText input) ]
                |> ignore

        let unstarted =
            query
                transaction
                "SELECT payload, state FROM calls WHERE session_id = @session AND cancelled = 1 AND state IN ('admitted', 'blocked');"
                [ "@session", box (SessionId.toText sessionId) ]
                (fun reader -> Serialization.decode<Call> (reader.GetFieldValue<byte[]> 0), reader.GetString 1)

        for call, state in unstarted do
            if state = "admitted" then
                let number =
                    scalar
                        transaction
                        "SELECT COALESCE(MAX(number), 0) + 1 FROM attempts WHERE call_id = @id;"
                        [ "@id", box (CallId.toText call.id) ]
                    |> unbox<int64>

                let attempt =
                    { id =
                        AttemptId.derive [ CallId.toText call.id; string (number: int64) ]
                        |> Database.require
                      call = call.id
                      number = number
                      position = nextPosition transaction
                      kind = AttemptKind.Execute
                      startedAt = now
                      completedAt = Some now
                      request = None
                      usage = ModelUsage.unknown
                      outcome =
                        Some(CallOutcome.Refused(Problem.create (content contentLimits "Cancelled before dispatch."))) }

                execute
                    transaction
                    "INSERT INTO attempts(id, call_id, number, position, completed, metadata, payload) VALUES (@id, @call, @number, @position, 1, @metadata, @payload);"
                    [ "@id", box (AttemptId.toText attempt.id)
                      "@call", box (CallId.toText call.id)
                      "@number", box number
                      "@position", box attempt.position
                      "@metadata", attemptMetadata transaction attempt
                      "@payload", encodeAttempt transaction attempt ]
                |> ignore

                recordAttemptEvidence transaction attempt

            if state <> "blocked" || call.target = CallTarget.Model then
                execute
                    transaction
                    "UPDATE calls SET state = 'settled' WHERE id = @id;"
                    [ "@id", box (CallId.toText call.id) ]
                |> ignore

        let unpaired =
            query
                transaction
                "SELECT payload, state FROM calls WHERE session_id = @session AND cancelled = 1 AND kind = 'tool' AND initial_result = 0;"
                [ "@session", box (SessionId.toText sessionId) ]
                (fun reader -> Serialization.decode<Call> (reader.GetFieldValue<byte[]> 0), reader.GetString 1)

        for call, state in unpaired do
            match call.target with
            | CallTarget.Tool(_, Some providerCallId) ->
                let kind, detail =
                    if state = "settled" then
                        InputKind.ToolResult providerCallId, "Cancelled before dispatch."
                    else
                        InputKind.PendingResult providerCallId,
                        "Task cancelled. Existing effects remain subject to observation or reconciliation."

                derivedInput
                    transaction
                    sessionId
                    call.id
                    "initial"
                    kind
                    (content contentLimits ("Call " + CallId.toText call.id + ": " + detail))
                |> ignore

                execute
                    transaction
                    "UPDATE calls SET initial_result = 1 WHERE id = @id;"
                    [ "@id", box (CallId.toText call.id) ]
                |> ignore
            | _ -> ()

    let cancelSessionWork transaction contentLimits sessionId now =
        execute
            transaction
            "UPDATE inputs SET retired = CASE WHEN @ended = 0 AND kind IN ('result', 'pending', 'presentation') THEN retired ELSE 1 END, useful = 0 WHERE session_id = @session AND consumed_by IS NULL;"
            [ "@session", box (SessionId.toText sessionId)
              "@ended",
              box (
                  if (dispatchControlsIn transaction sessionId).ended then
                      1
                  else
                      0
              ) ]
        |> ignore

        cancelCalls transaction contentLimits sessionId now None
