namespace Galatea.Runtime

open System
open System.Text.Json
open Galatea.Core
open StoreRecords

module internal GoalSnapshots =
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

    let guidanceAfter transaction session position =
        let owner = sessionIn transaction session |> Option.get

        query
            transaction
            "SELECT payload FROM inputs WHERE session_id = @session AND kind = 'message' AND position > @position AND retired = 0 ORDER BY position;"
            [ "@session", box (SessionId.toText session); "@position", box position ]
            (fun reader -> Serialization.decode<Input> (reader.GetFieldValue<byte[]> 0))
        |> List.exists (fun input ->
            match input.source.origin with
            | InputOrigin.Principal -> true
            | InputOrigin.Session source ->
                owner.assignment |> Option.exists (fun assignment -> assignment.parent = source)
            | _ -> false)

    let pending transaction session =
        query
            transaction
            "SELECT id FROM calls WHERE session_id = @session AND kind <> 'reply' AND state <> 'settled' AND cancelled = 0 UNION SELECT call_id FROM deferred_results WHERE session_id = @session AND state = 'pending' ORDER BY 1;"
            [ "@session", box (SessionId.toText session) ]
            (fun reader -> CallId.tryParse (reader.GetString 0) |> Database.require)

    let evidenceAt transaction session bind before =
        query transaction """
            WITH latest AS (
                SELECT r.call_id, r.position, r.requirement, r.version, r.verdict, c.payload,
                    row_number() OVER (PARTITION BY r.requirement, r.version, r.adapter ORDER BY r.position DESC) AS recent,
                    row_number() OVER (PARTITION BY r.requirement ORDER BY r.position DESC) AS required_recent,
                    row_number() OVER (ORDER BY r.position DESC) AS global_recent
                FROM check_observations r JOIN calls c ON c.id = r.call_id
                WHERE c.session_id = @session AND c.payload IS NOT NULL
                AND r.position <= @before
                AND NOT EXISTS (SELECT 1 FROM check_observations newer WHERE newer.call_id = r.call_id AND newer.position > r.position AND newer.position <= @before)
            ) SELECT call_id, position, requirement, version, verdict, payload FROM latest WHERE recent = 1 AND (required_recent = 1 OR version IS NULL OR global_recent <= 128) ORDER BY position DESC;
            """ [ "@session", box (SessionId.toText session); "@before", box before ] (fun reader ->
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

    let evidence transaction session bind =
        evidenceAt transaction session bind Int64.MaxValue

    let resultPositionsAt transaction session before =
        query
            transaction
            "WITH results AS (SELECT a.call_id, a.position FROM attempts a WHERE a.completed = 1 AND a.position <= @before AND (a.purpose IS NULL OR a.purpose = 'respond') AND json_extract(a.metadata, '$.outcome') = 'returned' UNION ALL SELECT call_id, position FROM check_observations WHERE input_id IS NOT NULL AND position <= @before) SELECT r.call_id, MAX(r.position) FROM results r JOIN calls c ON c.id = r.call_id WHERE c.session_id = @session AND c.payload IS NOT NULL AND c.kind <> 'reply' GROUP BY r.call_id ORDER BY MAX(r.position) DESC LIMIT 32;"
            [ "@session", box (SessionId.toText session); "@before", box before ]
            (fun reader -> CallId.tryParse (reader.GetString 0) |> Database.require, reader.GetInt64 1)

    let resultPosition transaction session call =
        query
            transaction
            "WITH results AS (SELECT call_id, position FROM attempts WHERE call_id = @call AND completed = 1 AND (purpose IS NULL OR purpose = 'respond') AND json_extract(metadata, '$.outcome') = 'returned' UNION ALL SELECT call_id, position FROM check_observations WHERE call_id = @call AND input_id IS NOT NULL) SELECT MAX(r.position) FROM results r JOIN calls c ON c.id = r.call_id WHERE c.session_id = @session AND c.payload IS NOT NULL AND c.kind <> 'reply';"
            [ "@session", box (SessionId.toText session)
              "@call", box (CallId.toText call) ]
            (fun reader -> if reader.IsDBNull 0 then None else Some(reader.GetInt64 0))
        |> List.tryHead
        |> Option.flatten


    let stoppingAttempt transaction session (goal: Goal) =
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

    let reminderId (attempt: Attempt) =
        InputId.derive [ CallId.toText attempt.call; "goal-reminder:" + AttemptId.toText attempt.id ]
        |> Database.require

    let hasReminder transaction attempt =
        scalar
            transaction
            "SELECT COUNT(*) FROM inputs WHERE id = @id;"
            [ "@id", box (InputId.toText (reminderId attempt)) ]
        |> unbox<int64>
        <> 0L

    let waitingReady transaction session (goal: Goal) =
        let pending = pending transaction session |> Set.ofList
        goal.waitingFor |> List.exists (fun id -> not (Set.contains id pending))

module internal GoalTransitions =
    let pauseIfNeeded transaction session (goal: Goal) =
        if goal.noProgress >= transaction.limits.maxGoalContinuations then
            let controls = controlsIn transaction session
            saveControls transaction session { controls with paused = true }

    let source transaction (call: Call) =
        let tool, providerId =
            match call.target with
            | CallTarget.Tool(tool, Some id) when tool.name = GoalPolicy.toolName -> tool, id
            | _ -> invalidOp "A goal decision requires a native tool Call."

        let parentId =
            call.parent
            |> Option.defaultWith (fun () -> invalidOp "A goal decision requires a model parent.")

        let parent, _ = callIn transaction parentId

        let source =
            query
                transaction
                "SELECT payload FROM attempts WHERE call_id = @id AND context_committed = 1 ORDER BY number DESC LIMIT 1;"
                [ "@id", box (CallId.toText parentId) ]
                (fun reader -> Serialization.decode<Attempt> (reader.GetFieldValue<byte[]> 0))
            |> List.tryHead
            |> Option.defaultWith (fun () -> invalidOp "The parent response is not committed.")

        let request =
            source.request
            |> Option.defaultWith (fun () -> invalidOp "The parent request is missing.")

        let requestPosition =
            scalar
                transaction
                "SELECT request_position FROM attempts WHERE id = @id;"
                [ "@id", box (AttemptId.toText source.id) ]
            |> unbox<int64>

        if
            parent.session <> call.session
            || request.session <> call.session
            || request.purpose <> ModelPurpose.Respond
            || not (request.tools |> List.exists (fun tool -> tool.name = GoalPolicy.toolName))
        then
            invalidOp "The parent request did not authorize this goal decision."

        let response =
            match source.outcome with
            | Some(CallOutcome.Returned(AttemptOutput.Model response)) -> response
            | _ -> invalidOp "The parent model did not return a goal decision."

        let identity =
            CallId.derive [ CallId.toText parentId; "tool:" + providerId ]
            |> Database.require

        if
            call.id <> identity
            || not (
                response.items
                |> List.exists (function
                    | ModelItem.ToolCall native ->
                        native.name = tool.name
                        && native.providerCallId = providerId
                        && native.arguments = tool.arguments
                    | _ -> false)
            )
        then
            invalidOp "The parent model did not return this goal decision."

        tool, parent, requestPosition, response

    let currentGoal transaction (call: Call) parent requestPosition now =

        let goal =
            GoalRecords.read transaction call.session
            |> Option.filter Goals.isOpen
            |> Option.defaultWith (fun () -> invalidOp "There is no open goal.")

        let revision =
            scalar transaction "SELECT goal_revision FROM calls WHERE id = @id;" [ "@id", box (CallId.toText call.id) ]

        if
            revision <> box goal.revision
            || callCancelled transaction call
            || callCancelled transaction parent
        then
            invalidOp "The goal decision belongs to an obsolete goal revision."

        if goal.definition.deadline |> Option.exists (fun due -> now >= due) then
            invalidOp "The goal deadline has expired."

        if
            not (GoalSnapshots.guidance transaction call.session).IsEmpty
            || GoalSnapshots.guidanceAfter transaction call.session requestPosition
        then
            invalidOp "New guidance must be read before deciding the goal."

        let newerModel =
            scalar
                transaction
                "SELECT COUNT(*) FROM calls WHERE session_id = @session AND kind = 'model' AND position > @position;"
                [ "@session", box (SessionId.toText call.session)
                  "@position", box requestPosition ]
            |> unbox<int64>

        if newerModel <> 0L then
            invalidOp "A newer model request superseded this goal decision."

        goal

    let prepare transaction limits (call: Call) bind now =
        let tool, parent, requestPosition, response = source transaction call
        let goal = currentGoal transaction call parent requestPosition now

        let calls =
            response.items
            |> List.choose (function
                | ModelItem.ToolCall tool -> Some tool
                | _ -> None)

        if
            calls.Length <> 1
            || (response.stopReason <> StopReason.Natural
                && response.stopReason <> StopReason.ToolUse)
        then
            invalidOp "goal_decide must be the only tool in a complete model response."

        let decision = GoalPolicy.decodeArguments limits tool.arguments |> Database.require
        let seen = GoalSnapshots.evidenceAt transaction call.session bind requestPosition
        let evidence = GoalSnapshots.evidence transaction call.session bind

        let results =
            GoalSnapshots.resultPositionsAt transaction call.session requestPosition

        let pending =
            GoalSnapshots.pending transaction call.session
            |> List.filter ((<>) call.id)
            |> Set.ofList

        let seenPending =
            pending
            |> Set.filter (fun id ->
                let pendingCall, _ = callIn transaction id in pendingCall.position < requestPosition)

        if not (Set.isSubset (Set.ofList decision.relevant) seenPending) then
            invalidOp "Relevant work must have been visible in the parent request."

        Goals.validateDecision goal evidence (results |> List.map fst |> Set.ofList) pending decision
        |> Database.require

        let selected =
            match decision.action with
            | GoalAction.Complete(_, selected) -> selected
            | _ -> []

        if
            selected
            |> List.exists (fun id ->
                let before = seen |> List.tryFind (fun item -> item.call = id)

                before.IsNone
                || before <> (evidence |> List.tryFind (fun item -> item.call = id)))
        then
            invalidOp "Completion evidence changed or was not visible to the model."

        if
            decision.progress
            |> List.exists (fun id ->
                (List.tryFind (fst >> (=) id) results |> Option.map snd)
                <> GoalSnapshots.resultPosition transaction call.session id)
        then
            invalidOp "A cited progress result changed after the parent request."

        match decision.action with
        | GoalAction.Complete _ when
            pending
            |> Set.exists (fun id -> let other, _ = callIn transaction id in other.position > requestPosition)
            ->
            invalidOp "New unfinished work must be inspected before completion."
        | _ -> ()

        goal, decision, results

    let apply transaction limits (call: Call) (completed: Attempt) (goal: Goal, decision: GoalDecision, results) now =
        GoalRecords.retireContinuation transaction call.session

        let progress =
            results
            |> List.filter (fun (id, position) -> List.contains id decision.progress && position > goal.progressThrough)

        let goal =
            { goal with
                reason = decision.reason
                lastDecision = Some completed.id
                waitingFor = []
                progressThrough = progress |> List.map snd |> List.fold max goal.progressThrough }

        let ended =
            match decision.action with
            | GoalAction.Continue next ->
                let active =
                    { goal with
                        state = GoalState.Active
                        noProgress = if progress.IsEmpty then goal.noProgress + 1 else 0 }

                GoalRecords.save transaction call.session active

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

                pauseIfNeeded transaction call.session active
                active
            | GoalAction.Wait needs ->
                { goal with
                    state = GoalState.Waiting
                    waitingFor = decision.relevant
                    reason = needs }
            | GoalAction.Complete(versions, evidence) ->
                { goal with
                    state = GoalState.Completed
                    versions = versions
                    evidence = evidence }
            | GoalAction.Fail ->
                cancelCalls transaction limits call.session now (Some goal.revision)
                { goal with state = GoalState.Failed }

        GoalRecords.save transaction call.session ended

        match ended.state with
        | GoalState.Completed
        | GoalState.Failed ->
            GoalRecords.notice transaction limits call.session (Some call.id) ended
            |> ignore
        | GoalState.Waiting when (sessionIn transaction call.session |> Option.bind _.assignment).IsSome ->
            GoalRecords.notice transaction limits call.session (Some call.id) ended
            |> ignore
        | _ -> ()

        ended

    let rejected transaction (call: Call) now =
        let current =
            try
                let _, parent, requestPosition, _ = source transaction call
                Some(currentGoal transaction call parent requestPosition now)
            with _ ->
                None

        match current with
        | Some goal ->
            let goal =
                { goal with
                    noProgress = goal.noProgress + 1 }

            GoalRecords.save transaction call.session goal
            pauseIfNeeded transaction call.session goal
        | None -> ()

[<AutoOpen>]
module GoalStore =
    type Store with
        member this.GoalDecisionContext(session, bind) =
            this.Transact(fun transaction ->
                GoalSnapshots.evidence transaction session bind,
                GoalSnapshots.resultPositionsAt transaction session Int64.MaxValue)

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

                if blocked <> 0L then
                    false
                else
                    match GoalRecords.read transaction session with
                    | Some goal when goal.state = GoalState.Waiting ->
                        GoalSnapshots.waitingReady transaction session goal
                    | Some goal when goal.state = GoalState.Active ->
                        GoalSnapshots.stoppingAttempt transaction session goal
                        |> Option.exists (fun attempt -> not (GoalSnapshots.hasReminder transaction attempt))
                    | _ -> false)

        member this.PrepareGoalWork(session, limits) =
            this.Transact(fun transaction ->
                let controls = dispatchControlsIn transaction session

                let busy =
                    scalar
                        transaction
                        "SELECT (SELECT COUNT(*) FROM inputs WHERE session_id = @session AND consumed_by IS NULL AND retired = 0 AND useful = 1) + (SELECT COUNT(*) FROM calls WHERE session_id = @session AND kind = 'model' AND state <> 'settled');"
                        [ "@session", box (SessionId.toText session) ]
                    |> unbox<int64>

                if controls.ended || controls.paused || controls.budgetPaused || busy <> 0L then
                    None
                else
                    match GoalRecords.read transaction session with
                    | Some goal when
                        goal.state = GoalState.Waiting
                        && GoalSnapshots.waitingReady transaction session goal
                        ->
                        let decision =
                            goal.lastDecision
                            |> Option.map (attemptIn transaction)
                            |> Option.defaultWith (fun () -> invalidOp "Waiting requires a recorded decision.")

                        GoalRecords.retireContinuation transaction session

                        let input =
                            derivedInput
                                transaction
                                session
                                decision.call
                                "goal-wake"
                                InputKind.Continuation
                                (content
                                    limits
                                    "The work named in your goal wait has produced a result. Inspect it and use goal_decide for the next action.")

                        GoalRecords.save
                            transaction
                            session
                            { goal with
                                state = GoalState.Active
                                waitingFor = [] }

                        execute
                            transaction
                            "UPDATE goals SET continuation_id = @input WHERE session_id = @session;"
                            [ "@input", box (InputId.toText input.id)
                              "@session", box (SessionId.toText session) ]
                        |> ignore

                        Some input
                    | Some goal when goal.state = GoalState.Active ->
                        GoalSnapshots.stoppingAttempt transaction session goal
                        |> Option.bind (fun stop ->
                            if GoalSnapshots.hasReminder transaction stop then
                                None
                            else
                                GoalRecords.retireContinuation transaction session

                                let input =
                                    derivedInput
                                        transaction
                                        session
                                        stop.call
                                        ("goal-reminder:" + AttemptId.toText stop.id)
                                        InputKind.Continuation
                                        (content
                                            limits
                                            "The authorized goal remains active. Continue the next useful action or call goal_decide to wait, complete with valid check evidence, or fail. A final response alone does not complete the goal.")

                                let goal =
                                    { goal with
                                        noProgress = goal.noProgress + 1 }

                                GoalRecords.save transaction session goal

                                execute
                                    transaction
                                    "UPDATE goals SET continuation_id = @input WHERE session_id = @session;"
                                    [ "@input", box (InputId.toText input.id)
                                      "@session", box (SessionId.toText session) ]
                                |> ignore

                                GoalTransitions.pauseIfNeeded transaction session goal
                                Some input)
                    | _ -> None)
