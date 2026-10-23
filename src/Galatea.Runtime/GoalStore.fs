namespace Galatea.Runtime

open System
open System.Text.Json
open Galatea.Core
open StoreRecords

type CheckObservation =
    { call: CallId
      requirement: string
      verdict: CheckVerdict
      position: int64 }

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
                        match (decodeAttempt transaction bytes).outcome with
                        | Some(CallOutcome.Returned(AttemptOutput.Tool(ToolOutput.Content(Some body)))) -> [ body ]
                        | Some(CallOutcome.Returned(AttemptOutput.Tool(ToolOutput.Check report))) -> [ report.details ]
                        | Some(CallOutcome.Returned(AttemptOutput.Model response)) ->
                            response.items
                            |> List.choose (function
                                | ModelItem.Text body -> Some body
                                | _ -> None)
                        | _ -> [])
        |> List.collect id

    let hasUnseenGuidance transaction session position =
        let owner = sessionIn transaction session |> Option.get

        query
            transaction
            "SELECT payload FROM inputs WHERE session_id = @session AND kind = 'message' AND retired = 0 AND (consumed_by IS NULL OR position > @position);"
            [ "@session", box (SessionId.toText session); "@position", box position ]
            (fun reader -> Serialization.decode<Input> (reader.GetFieldValue<byte[]> 0))
        |> List.exists (fun input ->
            match input.source with
            | InputSource.User -> true
            | InputSource.Session source ->
                owner.assignment |> Option.exists (fun assignment -> assignment.parent = source)
            | _ -> false)

    let pending transaction session =
        query
            transaction
            "SELECT id FROM calls WHERE session_id = @session AND kind <> 'reply' AND state <> 'settled' AND cancelled = 0 UNION SELECT call_id FROM deferred_results WHERE session_id = @session AND state = 'pending' ORDER BY 1;"
            [ "@session", box (SessionId.toText session) ]
            (fun reader -> CallId.tryParse (reader.GetString 0) |> Database.require)

    /// The Call that verifies one required check for a completion decision.
    let verificationCall (decision: AttemptId) name =
        CallId.derive [ "goal-complete"; AttemptId.toText decision; name ]
        |> Database.require

    /// The latest verdict for a check Call, including a review's deferred result.
    let verdict transaction (call: CallId) =
        query
            transaction
            "SELECT verdict FROM check_observations WHERE call_id = @call ORDER BY position DESC LIMIT 1;"
            [ "@call", box (CallId.toText call) ]
            (fun reader -> CheckResults.parseVerdict (reader.GetString 0))
        |> List.tryHead

    let verificationSettled transaction (goal: Goal) =
        goal.evidence
        |> List.forall (fun id ->
            scalar
                transaction
                "SELECT (SELECT COUNT(*) FROM calls WHERE id = @call AND state IN ('admitted', 'running')) + (SELECT COUNT(*) FROM deferred_results WHERE call_id = @call AND state = 'pending');"
                [ "@call", box (CallId.toText id) ]
            |> unbox<int64> = 0L)

    /// The latest observation for each requirement in a Session.
    let latestChecks transaction session =
        query transaction """
            SELECT r.call_id, r.requirement, r.verdict, r.position FROM check_observations r JOIN calls c ON c.id = r.call_id
            WHERE c.session_id = @session AND r.position = (
                SELECT MAX(o.position) FROM check_observations o JOIN calls oc ON oc.id = o.call_id
                WHERE oc.session_id = @session AND o.requirement = r.requirement)
            ORDER BY r.requirement;
            """ [ "@session", box (SessionId.toText session) ] (fun reader ->
            { call = CallId.tryParse (reader.GetString 0) |> Database.require
              requirement = reader.GetString 1
              verdict = CheckResults.parseVerdict (reader.GetString 2)
              position = reader.GetInt64 3 })

    let stoppingAttempt transaction session (goal: Goal) =
        query
            transaction
            "SELECT a.payload FROM attempts a JOIN calls c ON c.id = a.call_id WHERE c.session_id = @session AND c.goal_revision = @revision AND c.cancelled = 0 AND a.purpose = 'respond' AND a.context_committed = 1 ORDER BY a.position DESC LIMIT 1;"
            [ "@session", box (SessionId.toText session); "@revision", box goal.revision ]
            (fun reader -> decodeAttempt transaction (reader.GetFieldValue<byte[]> 0))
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

    let continuationKey (attempt: Attempt) =
        "goal-continue:" + AttemptId.toText attempt.id

    let hasContinuation transaction (attempt: Attempt) =
        let id =
            InputId.derive [ CallId.toText attempt.call; continuationKey attempt ]
            |> Database.require

        scalar transaction "SELECT COUNT(*) FROM inputs WHERE id = @id;" [ "@id", box (InputId.toText id) ]
        |> unbox<int64>
        <> 0L

    let waitingReady transaction session (goal: Goal) =
        let pending = pending transaction session |> Set.ofList
        goal.waitingFor |> List.exists (fun id -> not (Set.contains id pending))

module internal GoalTransitions =
    let pauseIfNeeded transaction session (goal: Goal) =
        if goal.continuations >= transaction.limits.maxGoalContinuations then
            let controls = controlsIn transaction session
            saveControls transaction session { controls with paused = true }

    let source transaction (call: Call) =
        let tool, providerId =
            match call.target with
            | CallTarget.Tool(tool, Some id) when tool.name = GoalTool.toolName -> tool, id
            | _ -> Dispatch.reject "A goal decision requires a native tool Call."

        let parentId =
            call.parent
            |> Option.defaultWith (fun () -> Dispatch.reject "A goal decision requires a model parent.")

        let parent, _ = callIn transaction parentId

        let source =
            query
                transaction
                "SELECT payload FROM attempts WHERE call_id = @id AND context_committed = 1 ORDER BY number DESC LIMIT 1;"
                [ "@id", box (CallId.toText parentId) ]
                (fun reader -> decodeAttempt transaction (reader.GetFieldValue<byte[]> 0))
            |> List.tryHead
            |> Option.defaultWith (fun () -> Dispatch.reject "The parent response is not committed.")

        let request =
            source.request
            |> Option.defaultWith (fun () -> Dispatch.reject "The parent request is missing.")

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
            || not (request.tools |> List.exists (fun tool -> tool.name = GoalTool.toolName))
        then
            Dispatch.reject "The parent request did not authorize this goal decision."

        let response =
            match source.outcome with
            | Some(CallOutcome.Returned(AttemptOutput.Model response)) -> response
            | _ -> Dispatch.reject "The parent model did not return a goal decision."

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
            Dispatch.reject "The parent model did not return this goal decision."

        tool, parent, requestPosition, response

    let currentGoal transaction (call: Call) parent requestPosition now =

        let goal =
            GoalRecords.read transaction call.session
            |> Option.filter Goals.isOpen
            |> Option.defaultWith (fun () -> Dispatch.reject "There is no open goal.")

        let revision =
            scalar transaction "SELECT goal_revision FROM calls WHERE id = @id;" [ "@id", box (CallId.toText call.id) ]

        if
            revision <> box goal.revision
            || callCancelled transaction call
            || callCancelled transaction parent
        then
            Dispatch.reject "The goal decision belongs to an obsolete goal revision."

        if goal.definition.deadline |> Option.exists (fun due -> now >= due) then
            Dispatch.reject "The goal deadline has expired."

        if GoalSnapshots.hasUnseenGuidance transaction call.session requestPosition then
            Dispatch.reject "New guidance must be read before deciding the goal."

        let newerModel =
            scalar
                transaction
                "SELECT COUNT(*) FROM calls WHERE session_id = @session AND kind = 'model' AND position > @position;"
                [ "@session", box (SessionId.toText call.session)
                  "@position", box requestPosition ]
            |> unbox<int64>

        if newerModel <> 0L then
            Dispatch.reject "A newer model request superseded this goal decision."

        goal

    let prepare transaction limits (call: Call) (attempt: Attempt) bind now =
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
            Dispatch.reject "goal_decide must be the only tool in a complete model response."

        let decision = GoalTool.decodeArguments limits tool.arguments |> Dispatch.require

        let pending =
            GoalSnapshots.pending transaction call.session
            |> List.filter ((<>) call.id)
            |> Set.ofList

        match decision.action with
        | GoalAction.Wait calls ->
            let seenPending =
                pending
                |> Set.filter (fun id ->
                    let pendingCall, _ = callIn transaction id in pendingCall.position < requestPosition)

            if not (Set.isSubset (Set.ofList calls) seenPending) then
                Dispatch.reject "Waiting Calls must have been visible in the parent request."
        | GoalAction.Complete ->
            if
                pending
                |> Set.exists (fun id -> let other, _ = callIn transaction id in other.position > requestPosition)
            then
                Dispatch.reject "New unfinished work must be inspected before completion."

            let binding = (effectiveSessionIn transaction call.session |> Option.get).binding

            if
                not goal.definition.requiredChecks.IsEmpty
                && not (Set.contains "check" binding.tools)
            then
                Dispatch.reject "Required checks need the check tool, which this Session does not grant."
        | GoalAction.Fail -> ()

        Goals.validateDecision goal pending decision |> Dispatch.require

        let checks =
            match decision.action with
            | GoalAction.Complete ->
                goal.definition.requiredChecks
                |> Set.toList
                |> List.map (fun name -> CheckWork.bind (GoalSnapshots.verificationCall attempt.id name) name bind)
            | _ -> []

        goal, decision, checks

    let apply transaction limits (call: Call) (completed: Attempt) (goal: Goal, decision: GoalDecision, checks) now =
        GoalRecords.retireContinuation transaction call.session

        let goal =
            { goal with
                reason = decision.reason
                lastDecision = Some completed.id
                waitingFor = [] }

        let ended =
            match decision.action with
            | GoalAction.Wait calls ->
                { goal with
                    state = GoalState.Waiting
                    waitingFor = calls }
            | GoalAction.Complete when goal.definition.requiredChecks.IsEmpty ->
                { goal with
                    state = GoalState.Completed
                    evidence = [] }
            | GoalAction.Complete ->
                // Runtime runs every required check on the current state; the model cites nothing.
                let checks = checks |> List.map (CheckWork.admitBound transaction call.session call)

                { goal with
                    state = GoalState.Verifying
                    evidence = checks |> List.map (fst >> _.id) }
            | GoalAction.Fail ->
                cancelCalls transaction limits call.session now (Some goal.revision)
                { goal with state = GoalState.Failed }

        GoalRecords.save transaction call.session ended

        if ended.state = GoalState.Waiting then
            GoalRecords.notice transaction limits call.session (Some call.id) ended
            |> ignore

        ended

    let settleVerification transaction limits session (goal: Goal) =
        let decision =
            goal.lastDecision
            |> Option.defaultWith (fun () -> invalidOp "Verification requires a recorded decision.")

        let verdicts =
            goal.definition.requiredChecks
            |> Set.toList
            |> List.map (fun name ->
                let call = GoalSnapshots.verificationCall decision name

                name,
                call,
                GoalSnapshots.verdict transaction call
                |> Option.defaultValue CheckVerdict.Unknown)

        if
            Goals.verified
                goal.definition.requiredChecks
                (verdicts |> List.map (fun (name, _, verdict) -> name, verdict) |> Map.ofList)
        then
            GoalRecords.save
                transaction
                session
                { goal with
                    state = GoalState.Completed }
        else
            let summary =
                verdicts
                |> List.map (fun (name, call, verdict) ->
                    $"%s{name}: %s{CheckResults.verdict verdict} (%s{CallId.toText call})")
                |> String.concat "; "

            let goal =
                { goal with
                    state = GoalState.Active
                    reason =
                        ExactText.tryCreate limits.maxInlineUtf8Bytes ("Completion was not verified: " + summary)
                        |> Database.require
                    continuations = goal.continuations + 1 }

            GoalRecords.retireContinuation transaction session

            let input =
                derivedInput
                    transaction
                    session
                    (attemptIn transaction decision).call
                    "goal-verify"
                    InputKind.Continuation
                    (content
                        limits
                        ("Completion was not verified. Required checks: "
                         + summary
                         + ". Inspect them with status or recall, then continue the goal."))

            GoalRecords.save transaction session goal

            execute
                transaction
                "UPDATE goals SET continuation_id = @input WHERE session_id = @session;"
                [ "@input", box (InputId.toText input.id)
                  "@session", box (SessionId.toText session) ]
            |> ignore

            pauseIfNeeded transaction session goal

    let rejected transaction (call: Call) now =
        let current =
            try
                let _, parent, requestPosition, _ = source transaction call
                Some(currentGoal transaction call parent requestPosition now)
            with :? DispatchException ->
                None

        match current with
        | Some goal ->
            let goal =
                { goal with
                    continuations = goal.continuations + 1 }

            GoalRecords.save transaction call.session goal
            pauseIfNeeded transaction call.session goal
        | None -> ()

[<AutoOpen>]
module GoalStore =
    type Store with
        member this.LatestChecks(session) =
            this.Transact(fun transaction -> GoalSnapshots.latestChecks transaction session)

        /// Completes or reopens every goal whose verification checks have all settled.
        member this.SettleGoalVerifications(limits) =
            this.Transact(fun transaction ->
                query transaction "SELECT session_id, payload FROM goals WHERE state = 'verifying';" [] (fun reader ->
                    SessionId.tryParse (reader.GetString 0) |> Database.require,
                    Serialization.decode<Goal> (reader.GetFieldValue<byte[]> 1))
                |> List.filter (fun (_, goal) -> GoalSnapshots.verificationSettled transaction goal)
                |> List.map (fun (session, goal) ->
                    GoalTransitions.settleVerification transaction limits session goal
                    session))

        member this.ExpireGoal(session, limits, (Instant now as instant)) =
            this.Transact(fun transaction ->
                match GoalRecords.read transaction session with
                | Some goal when
                    Goals.isOpen goal
                    && (goal.definition.deadline |> Option.exists (fun (Instant due) -> now >= due))
                    ->
                    GoalRecords.retireContinuation transaction session
                    cancelSessionWork transaction limits session instant

                    let ended =
                        { goal with
                            state = GoalState.Failed
                            reason =
                                ExactText.tryCreate limits.maxInlineUtf8Bytes "Goal deadline expired."
                                |> Database.require }

                    GoalRecords.save transaction session ended
                    true
                | _ -> false)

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
                        |> Option.exists (fun attempt -> not (GoalSnapshots.hasContinuation transaction attempt))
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

                let continueGoal goal source key =
                    GoalRecords.retireContinuation transaction session

                    let input =
                        derivedInput
                            transaction
                            session
                            source
                            key
                            InputKind.Continuation
                            (content limits GoalRecords.continuation)

                    GoalRecords.save transaction session goal

                    execute
                        transaction
                        "UPDATE goals SET continuation_id = @input WHERE session_id = @session;"
                        [ "@input", box (InputId.toText input.id)
                          "@session", box (SessionId.toText session) ]
                    |> ignore

                    Some input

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

                        continueGoal
                            { goal with
                                state = GoalState.Active
                                waitingFor = [] }
                            decision.call
                            "goal-wake"
                    | Some goal when goal.state = GoalState.Active ->
                        GoalSnapshots.stoppingAttempt transaction session goal
                        |> Option.bind (fun stop ->
                            if GoalSnapshots.hasContinuation transaction stop then
                                None
                            else
                                let goal =
                                    { goal with
                                        continuations = goal.continuations + 1 }

                                let input = continueGoal goal stop.call (GoalSnapshots.continuationKey stop)
                                GoalTransitions.pauseIfNeeded transaction session goal
                                input)
                    | _ -> None)
