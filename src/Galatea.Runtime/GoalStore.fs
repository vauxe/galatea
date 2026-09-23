namespace Galatea.Runtime

open System
open System.Text.Json
open Galatea.Core
open StoreRecords

[<RequireQualifiedAccess>]
type GoalWork =
    | Checks of Call list
    | Assess of TurnRequest

module internal GoalSnapshots =
    let describe body =
        AgentContent.content body
        |> List.map (function
            | ContentPart.Text text -> ExactText.value text
            | ContentPart.Reference reference
            | ContentPart.Media reference -> "Content sha256:" + ContentDigest.toText (ExactContentRef.digest reference))
        |> String.concat "\n"

    let describeOutcome =
        function
        | Some(CallOutcome.Returned(AttemptOutput.Model response)) ->
            response.items
            |> List.choose (function
                | ModelItem.Text body -> Some(describe body)
                | _ -> None)
            |> String.concat "\n"
        | Some(CallOutcome.Returned(AttemptOutput.Content(Some body))) -> describe body
        | _ -> "No returned content."

    let details transaction id =
        let call, _ = callIn transaction id

        match call.target with
        | CallTarget.Tool(tool, _) -> tool.name + " " + ContentPreview.text 512L (ExactText.value tool.arguments)
        | CallTarget.Model -> "model"
        | CallTarget.Reply _ -> "reply"

    let resultContent transaction position =
        query
            transaction
            "SELECT 'attempt', payload FROM attempts WHERE position = @position UNION ALL SELECT 'input', payload FROM inputs WHERE position = @position;"
            [ "@position", box position ]
            (fun reader ->
                if reader.IsDBNull 1 then
                    []
                else
                    let bytes = reader.GetFieldValue<byte[]> 1

                    if reader.GetString 0 = "input" then
                        [ (Serialization.decode<Input> bytes).content ]
                    else
                        match (Serialization.decode<Attempt> bytes).outcome with
                        | Some(CallOutcome.Returned(AttemptOutput.Content(Some body))) -> [ body ]
                        | Some(CallOutcome.Returned(AttemptOutput.Model response)) ->
                            response.items
                            |> List.choose (function
                                | ModelItem.Text body -> Some body
                                | _ -> None)
                        | _ -> [])
        |> List.collect id

    let resultPreview transaction position =
        match resultContent transaction position with
        | [] -> "Details are unavailable after retention."
        | contents -> contents |> List.map describe |> String.concat "\n" |> ContentPreview.text 1024L

    let stop transaction session (goal: Goal) =
        query
            transaction
            "SELECT a.payload FROM attempts a JOIN calls c ON c.id = a.call_id WHERE c.session_id = @session AND c.goal_revision = @revision AND c.cancelled = 0 AND a.purpose = 'respond' AND a.context_committed = 1 ORDER BY a.position DESC LIMIT 1;"
            [ "@session", box (SessionId.toText session); "@revision", box goal.revision ]
            (fun reader -> Serialization.decode<Attempt> (reader.GetFieldValue<byte[]> 0))
        |> List.tryHead
        |> Option.filter (fun attempt ->
            match attempt.outcome with
            | Some(CallOutcome.Returned(AttemptOutput.Model response)) ->
                response.stopReason = StopReason.Natural
                && not (
                    response.items
                    |> List.exists (function
                        | ModelItem.ToolCall _ -> true
                        | _ -> false)
                )
            | _ -> false)
        |> Option.filter (fun stopped ->
            goal.lastAssessment
            |> Option.forall (fun id ->
                let assessed = attemptIn transaction id

                match assessed.request with
                | Some { purpose = ModelPurpose.Assess basis } when basis.stop = stopped.id ->
                    goal.state = GoalState.Waiting
                    && (goal.waitingFor
                        |> List.exists (fun id ->
                            scalar
                                transaction
                                "SELECT (SELECT COUNT(*) FROM calls WHERE id = @id AND state <> 'settled' AND cancelled = 0) + (SELECT COUNT(*) FROM deferred_results WHERE call_id = @id AND state = 'pending');"
                                [ "@id", box (CallId.toText id) ]
                            |> unbox<int64> = 0L))
                | _ -> true))

    let guidance transaction session =
        let owner = sessionIn transaction session |> Option.get

        query
            transaction
            "SELECT payload FROM inputs WHERE session_id = @session AND kind = 'message' AND consumed_by IS NULL AND retired = 0 ORDER BY position;"
            [ "@session", box (SessionId.toText session) ]
            (fun reader -> Serialization.decode<Input> (reader.GetFieldValue<byte[]> 0))
        |> List.choose (fun input ->
            match input.source.origin with
            | InputOrigin.Principal -> Some input.id
            | InputOrigin.Session source when
                owner.assignment |> Option.exists (fun assignment -> assignment.parent = source)
                ->
                Some input.id
            | _ -> None)

    let pending transaction session =
        query
            transaction
            "SELECT id FROM calls WHERE session_id = @session AND kind <> 'reply' AND state <> 'settled' AND cancelled = 0 UNION SELECT call_id FROM deferred_results WHERE session_id = @session AND state = 'pending' ORDER BY 1;"
            [ "@session", box (SessionId.toText session) ]
            (fun reader -> CallId.tryParse (reader.GetString 0) |> Database.require)

    let evidence transaction session bind =
        query transaction """
            WITH latest AS (
                SELECT r.call_id, r.position, r.requirement, r.version, r.verdict, c.payload,
                    row_number() OVER (PARTITION BY r.requirement, r.version, r.adapter ORDER BY r.position DESC) AS recent,
                    row_number() OVER (PARTITION BY r.requirement ORDER BY r.position DESC) AS required_recent,
                    row_number() OVER (ORDER BY r.position DESC) AS global_recent
                FROM check_observations r JOIN calls c ON c.id = r.call_id
                WHERE c.session_id = @session AND c.payload IS NOT NULL
                AND NOT EXISTS (SELECT 1 FROM check_observations newer WHERE newer.call_id = r.call_id AND newer.position > r.position)
            ) SELECT call_id, position, requirement, version, verdict, payload FROM latest WHERE recent = 1 AND (required_recent = 1 OR version IS NULL OR global_recent <= 128) ORDER BY position DESC;
            """ [ "@session", box (SessionId.toText session) ] (fun reader ->
            let call = Serialization.decode<Call> (reader.GetFieldValue<byte[]> 5)

            let evidence: CheckEvidence =
                { call = call.id
                  position = reader.GetInt64 1
                  requirement = reader.GetString 2
                  version =
                    if reader.IsDBNull 3 then
                        None
                    else
                        Some(ContentDigest.tryParse (reader.GetString 3) |> Database.require)
                  verdict = CheckResults.parseVerdict (reader.GetString 4) }

            call, evidence)
        |> List.choose (fun (call, evidence) ->
            match call.target with
            | CallTarget.Tool(tool, _) when
                bind call.id tool = Ok(call.adapterFingerprint, call.replayPolicy, call.exclusionKey)
                ->
                Some evidence
            | _ -> None)

    let resultPositions transaction session =
        query
            transaction
            "WITH results AS (SELECT a.call_id, a.position FROM attempts a WHERE a.completed = 1 AND (a.purpose IS NULL OR a.purpose = 'respond') AND json_extract(a.metadata, '$.outcome') = 'returned' UNION ALL SELECT call_id, position FROM check_observations WHERE input_id IS NOT NULL) SELECT r.call_id, MAX(r.position) FROM results r JOIN calls c ON c.id = r.call_id WHERE c.session_id = @session AND c.payload IS NOT NULL AND c.kind <> 'reply' GROUP BY r.call_id ORDER BY MAX(r.position) DESC LIMIT 32;"
            [ "@session", box (SessionId.toText session) ]
            (fun reader -> CallId.tryParse (reader.GetString 0) |> Database.require, reader.GetInt64 1)

    let current transaction session basis =
        match GoalRecords.read transaction session with
        | Some goal when Goals.isOpen goal && goal.revision = basis.revision ->
            let stop = attemptIn transaction basis.stop
            let call, _ = callIn transaction stop.call

            not (callCancelled transaction call)
            && guidance transaction session = basis.guidance
        | _ -> false

    let obsolete transaction session (attempt: Attempt) =
        match attempt.request with
        | Some { purpose = ModelPurpose.Assess basis } -> not (current transaction session basis)
        | _ -> false

[<AutoOpen>]
module GoalStore =
    type Store with
        member this.GoalDeadline(callId) =
            this.Transact(fun transaction ->
                let call, _ = callIn transaction callId

                let revision =
                    scalar
                        transaction
                        "SELECT goal_revision FROM calls WHERE id = @id;"
                        [ "@id", box (CallId.toText callId) ]

                GoalRecords.read transaction call.session
                |> Option.filter (fun goal -> revision = box goal.revision)
                |> Option.bind (fun goal -> goal.definition.deadline))

        member this.RetireObsoleteAssessments(session) =
            this.Transact(fun transaction ->
                let calls =
                    query
                        transaction
                        "SELECT c.payload, a.payload FROM calls c JOIN attempts a ON a.call_id = c.id WHERE c.session_id = @session AND c.kind = 'model' AND c.state <> 'settled' AND a.number = (SELECT MAX(number) FROM attempts WHERE call_id = c.id);"
                        [ "@session", box (SessionId.toText session) ]
                        (fun reader ->
                            Serialization.decode<Call> (reader.GetFieldValue<byte[]> 0),
                            Serialization.decode<Attempt> (reader.GetFieldValue<byte[]> 1))

                for call, attempt in calls do
                    if GoalSnapshots.obsolete transaction session attempt then
                        execute
                            transaction
                            "UPDATE calls SET cancelled = 1, state = CASE WHEN state = 'running' THEN state ELSE 'settled' END WHERE id = @id;"
                            [ "@id", box (CallId.toText call.id) ]
                        |> ignore)

        member this.ExpireGoal(session, limits, (Instant now as instant)) =
            this.Transact(fun transaction ->
                match GoalRecords.read transaction session with
                | Some goal when
                    Goals.isOpen goal
                    && (goal.definition.deadline |> Option.exists (fun (Instant due) -> now >= due))
                    ->
                    GoalRecords.retireContinuation transaction session
                    cancelCalls transaction limits session instant (Some goal.revision)

                    let ended =
                        { goal with
                            state = GoalState.Failed
                            reason =
                                ExactText.tryCreate limits.maxInlineUtf8Bytes "Goal deadline expired."
                                |> Database.require }

                    GoalRecords.save transaction session ended
                    GoalRecords.notice transaction limits session None ended
                | _ -> None)

        member this.HasGoalWork(session) =
            this.Transact(fun transaction ->
                let blocked =
                    scalar
                        transaction
                        "SELECT COUNT(*) FROM calls WHERE session_id = @session AND kind = 'model' AND state = 'blocked';"
                        [ "@session", box (SessionId.toText session) ]
                    |> unbox<int64>

                blocked = 0L
                && (GoalRecords.read transaction session
                    |> Option.filter Goals.isOpen
                    |> Option.bind (GoalSnapshots.stop transaction session)
                    |> Option.isSome))

        member this.PrepareGoalWork(session, limits, bind) =
            this.Transact(fun transaction ->
                let ready =
                    scalar
                        transaction
                        "SELECT COUNT(*) FROM inputs WHERE session_id = @session AND consumed_by IS NULL AND retired = 0 AND useful = 1;"
                        [ "@session", box (SessionId.toText session) ]
                    |> unbox<int64>

                let goal = GoalRecords.read transaction session |> Option.filter Goals.isOpen

                match goal with
                | None -> None
                | Some _ when ready <> 0L -> None
                | Some goal ->
                    match GoalSnapshots.stop transaction session goal with
                    | None -> None
                    | Some stopped ->
                        let existing =
                            scalar
                                transaction
                                "SELECT COUNT(*) FROM calls WHERE session_id = @session AND ((kind = 'model' AND state <> 'settled') OR (kind = 'reply' AND state IN ('admitted', 'running') AND EXISTS (SELECT 1 FROM sessions WHERE id = @session AND assignment_call IS NOT NULL)));"
                                [ "@session", box (SessionId.toText session) ]
                            |> unbox<int64>

                        if existing <> 0L then
                            None
                        else
                            let checks = GoalChecks.request transaction session stopped.id bind

                            if checks |> List.exists (GoalChecks.pending transaction) then
                                Some(
                                    GoalWork.Checks(
                                        checks |> List.filter (fun (_, state) -> state = "admitted") |> List.map fst
                                    )
                                )
                            else
                                let evidence = GoalSnapshots.evidence transaction session bind
                                let results = GoalSnapshots.resultPositions transaction session
                                let pending = GoalSnapshots.pending transaction session

                                let basis =
                                    { revision = goal.revision
                                      stop = stopped.id
                                      guidance = GoalSnapshots.guidance transaction session
                                      evidence = evidence
                                      results = results
                                      pending = pending }

                                let input value =
                                    TranscriptItem.UserInput(
                                        { principal = "runtime"
                                          channel = "goal"
                                          origin = InputOrigin.Runtime "goal" },
                                        Serialization.encode value |> Utf8.decode |> content limits
                                    )

                                let conversation =
                                    [ input
                                          {| objective = ExactText.value goal.definition.objective
                                             requirements = goal.definition.requirements |> Set.toList |}
                                      input
                                          {| last_response =
                                              GoalSnapshots.describeOutcome stopped.outcome
                                              |> ContentPreview.text 8192L |}
                                      input
                                          {| evidence =
                                              evidence
                                              |> List.map (fun item ->
                                                  {| call = CallId.toText item.call
                                                     position = item.position
                                                     requirement = item.requirement
                                                     version = item.version |> Option.map ContentDigest.toText
                                                     verdict = CheckResults.verdict item.verdict |}) |}
                                      input
                                          {| results =
                                              results
                                              |> List.map (fun (id, position) ->
                                                  {| call = CallId.toText id
                                                     position = position
                                                     target = GoalSnapshots.details transaction id
                                                     result = GoalSnapshots.resultPreview transaction position |}) |}
                                      input
                                          {| pending =
                                              pending
                                              |> List.map (fun id ->
                                                  {| call = CallId.toText id
                                                     target = GoalSnapshots.details transaction id |}) |} ]

                                let prefix = content limits GoalPolicy.instruction
                                let binding = effectiveSessionIn transaction session |> Option.get |> _.binding

                                Some(
                                    GoalWork.Assess
                                        { session = session
                                          purpose = ModelPurpose.Assess basis
                                          binding = binding
                                          prefix = prefix
                                          prefixDigest =
                                            Serialization.encode prefix
                                            |> ContentDigest.compute Int64.MaxValue
                                            |> Database.require
                                            |> ContentDigest.toText
                                          tools = []
                                          envelopes = []
                                          inputs = []
                                          conversation = conversation }
                                ))

        member this.ClaimAssessment(request: TurnRequest, fingerprint, now) =
            this.Transact(fun transaction ->
                validateBinding transaction request.session request.binding

                let basis =
                    match request.purpose with
                    | ModelPurpose.Assess basis -> basis
                    | _ -> invalidOp "Expected an assessment request."

                if not (GoalSnapshots.current transaction request.session basis) then
                    invalidOp "Assessment inputs have changed."

                if not request.inputs.IsEmpty || not request.tools.IsEmpty then
                    invalidOp "An assessment cannot consume ordinary inputs or request tools."

                let active =
                    scalar
                        transaction
                        "SELECT COUNT(*) FROM calls WHERE session_id = @session AND kind = 'model' AND state <> 'settled';"
                        [ "@session", box (SessionId.toText request.session) ]
                    |> unbox<int64>

                if active <> 0L then
                    invalidOp "Session already has model work."

                let identity =
                    Serialization.encode basis
                    |> ContentDigest.compute Int64.MaxValue
                    |> Database.require
                    |> ContentDigest.toText

                let source = attemptIn transaction basis.stop

                let call =
                    { id =
                        CallId.derive [ "assessment"; SessionId.toText request.session; identity ]
                        |> Database.require
                      session = request.session
                      position = nextPosition transaction
                      parent = Some source.call
                      target = CallTarget.Model
                      binding = request.binding
                      adapterFingerprint = fingerprint
                      replayPolicy = ReplayPolicy.Repeatable
                      exclusionKey = Some("model:" + SessionId.toText request.session) }

                appendCall transaction call
                call, claimIn transaction call (Some request) now)

        member this.CompleteAssessment(limits, attemptId, response: TurnResponse, bind, now) =
            this.Transact(fun transaction ->
                let attempt = attemptIn transaction attemptId
                let call, _ = callIn transaction attempt.call

                let basis =
                    match attempt.request with
                    | Some { purpose = ModelPurpose.Assess basis } -> basis
                    | _ -> invalidOp "Expected an assessment Attempt."

                let goal = GoalRecords.read transaction call.session |> Option.get
                let evidence = GoalSnapshots.evidence transaction call.session bind

                let pending =
                    GoalSnapshots.pending transaction call.session
                    |> List.filter ((<>) call.id)
                    |> Set.ofList

                let decoded = GoalPolicy.decode limits response

                let decision =
                    decoded
                    |> Result.bind (fun decision ->
                        Goals.validateDecision
                            goal
                            evidence
                            (basis.results |> List.map fst |> Set.ofList)
                            pending
                            decision
                        |> Result.map (fun () -> decision))

                let current =
                    not (callCancelled transaction call)
                    && GoalSnapshots.current transaction call.session basis
                    && (goal.definition.deadline |> Option.forall (fun deadline -> now < deadline))

                let changed =
                    match decoded with
                    | Error _ -> false
                    | Ok decision ->
                        let selected =
                            match decision.action with
                            | GoalAction.Complete(_, selected) -> selected
                            | _ -> []

                        let used = Set.ofList (selected @ decision.progress)

                        let relevantEvidence (item: CheckEvidence) =
                            Set.contains item.call used
                            || (match decision.action with
                                | GoalAction.Complete(versions, _) ->
                                    Map.tryFind item.requirement versions
                                    |> Option.exists (fun version ->
                                        item.version.IsNone || item.version = Some version)
                                | _ -> false)

                        let oldEvidence = basis.evidence |> List.filter relevantEvidence
                        let currentEvidence = evidence |> List.filter relevantEvidence

                        let changedResult =
                            decision.progress
                            |> List.exists (fun id ->
                                let latest =
                                    scalar
                                        transaction
                                        "SELECT MAX(position) FROM (SELECT position FROM attempts WHERE call_id = @call AND completed = 1 UNION ALL SELECT position FROM check_observations WHERE call_id = @call AND input_id IS NOT NULL);"
                                        [ "@call", box (CallId.toText id) ]

                                match basis.results |> List.tryFind (fun (call, _) -> call = id) with
                                | Some(_, position) ->
                                    isNull latest || latest = box DBNull.Value || unbox<int64> latest <> position
                                | None -> false)

                        oldEvidence <> currentEvidence
                        || changedResult
                        || (decision.relevant |> List.exists (fun id -> not (Set.contains id pending)))

                if not current || changed then
                    let _, completed =
                        completeIn
                            transaction
                            attemptId
                            (CallOutcome.Returned(AttemptOutput.Model response))
                            "settled"
                            now

                    completed, None, []
                else
                    match decision with
                    | Error reason ->
                        let state =
                            if executionCount transaction call.id < transaction.limits.maxAttempts then
                                "admitted"
                            else
                                "blocked"

                        let invalid =
                            { response with
                                items = response.items @ [ ModelItem.Invalid reason ] }

                        let _, completed =
                            completeIn
                                transaction
                                attemptId
                                (CallOutcome.Returned(AttemptOutput.Model invalid))
                                state
                                now

                        completed, None, []
                    | Ok decision ->
                        let _, completed =
                            completeIn
                                transaction
                                attemptId
                                (CallOutcome.Returned(AttemptOutput.Model response))
                                "settled"
                                now

                        GoalRecords.retireContinuation transaction call.session

                        let progress =
                            basis.results
                            |> List.filter (fun (id, position) ->
                                List.contains id decision.progress && position > goal.progressThrough)

                        let through = progress |> List.map snd |> List.fold max goal.progressThrough

                        let goal =
                            { goal with
                                reason = decision.reason
                                lastAssessment = Some completed.id
                                waitingFor = []
                                progressThrough = through }

                        let goal, replies =
                            match decision.action with
                            | GoalAction.Continue next ->
                                let count = if progress.IsEmpty then goal.noProgress + 1 else 0

                                let goal =
                                    { goal with
                                        state = GoalState.Active
                                        noProgress = count }

                                GoalRecords.save transaction call.session goal

                                let input =
                                    derivedInput
                                        transaction
                                        call.session
                                        call.id
                                        "goal-continue"
                                        InputKind.Continuation
                                        (content limits (ExactText.value next))

                                execute
                                    transaction
                                    "UPDATE goals SET continuation_id = @input WHERE session_id = @session;"
                                    [ "@input", box (InputId.toText input.id)
                                      "@session", box (SessionId.toText call.session) ]
                                |> ignore

                                if count >= transaction.limits.maxGoalContinuations then
                                    let controls = controlsIn transaction call.session
                                    saveControls transaction call.session { controls with paused = true }

                                goal, []
                            | GoalAction.Wait needs ->
                                let waiting =
                                    { goal with
                                        state = GoalState.Waiting
                                        waitingFor = decision.relevant
                                        reason = needs }

                                let replies =
                                    if (sessionIn transaction call.session |> Option.bind _.assignment).IsSome then
                                        GoalRecords.notice transaction limits call.session (Some call.id) waiting
                                        |> Option.toList
                                    else
                                        []

                                waiting, replies
                            | GoalAction.Complete(versions, selected) ->
                                let ended =
                                    { goal with
                                        state = GoalState.Completed
                                        versions = versions
                                        evidence = selected }

                                ended,
                                GoalRecords.notice transaction limits call.session (Some call.id) ended
                                |> Option.toList
                            | GoalAction.Fail ->
                                cancelCalls transaction limits call.session now (Some goal.revision)
                                let ended = { goal with state = GoalState.Failed }

                                ended,
                                GoalRecords.notice transaction limits call.session (Some call.id) ended
                                |> Option.toList

                        GoalRecords.save transaction call.session goal
                        completed, Some goal, replies)
