namespace Galatea.Runtime

open System
open Galatea.Core
open StoreRecords

[<AutoOpen>]
module CallStore =
    type Store with
        member this.ClaimTurn(request: TurnRequest, fingerprint, now) =
            this.Transact(fun transaction ->
                if request.purpose <> ModelPurpose.Respond then
                    invalidOp "A normal turn requires a response request."

                if request.inputs.IsEmpty then
                    invalidOp "A turn requires useful input."

                let running =
                    scalar
                        transaction
                        "SELECT COUNT(*) FROM calls WHERE session_id = @session AND kind = 'model' AND state IN ('admitted', 'running', 'blocked');"
                        [ "@session", box (SessionId.toText request.session) ]
                    |> unbox<int64>

                if running <> 0L then
                    invalidOp "Session already has active or blocked model work."

                validateTurnInputs transaction request

                validateBinding transaction request.session request.binding

                let cause =
                    request.inputs
                    |> List.tryFind (fun id ->
                        scalar
                            transaction
                            "SELECT useful FROM inputs WHERE id = @id;"
                            [ "@id", box (InputId.toText id) ]
                        |> unbox<int64> = 1L)
                    |> Option.defaultWith (fun () -> invalidOp "A turn requires useful input.")

                let call =
                    { id =
                        CallId.derive [ "model"; SessionId.toText request.session; InputId.toText cause ]
                        |> Database.require
                      session = request.session
                      position = nextPosition transaction
                      parent = None
                      target = CallTarget.Model
                      binding = request.binding
                      adapterFingerprint = fingerprint
                      replayPolicy = ReplayPolicy.Repeatable
                      exclusionKey = Some("model:" + SessionId.toText request.session) }

                appendCall transaction call
                let attempt = claimIn transaction call (Some request) now

                match GoalRecords.read transaction call.session with
                | Some goal when goal.state = GoalState.Waiting ->
                    GoalRecords.save
                        transaction
                        call.session
                        { goal with
                            state = GoalState.Active
                            waitingFor = [] }
                | _ -> ()

                call, attempt)

        member this.CommitTurn(limits, attemptId, response: TurnResponse, toolBinding, now) =
            this.Transact(fun transaction ->
                let attempt = attemptIn transaction attemptId

                let request =
                    attempt.request
                    |> Option.defaultWith (fun () -> invalidOp "Attempt has no model request.")

                let call, completed =
                    completeIn transaction attemptId (CallOutcome.Returned(AttemptOutput.Model response)) "settled" now

                let controls = dispatchControlsIn transaction call.session
                let cancelled = callCancelled transaction call

                let actions =
                    if cancelled then
                        []
                    else
                        Admission.items limits request.tools response

                if not cancelled then
                    for input in request.inputs do
                        let changed =
                            execute
                                transaction
                                "UPDATE inputs SET consumed_by = @call WHERE id = @id AND consumed_by IS NULL;"
                                [ "@call", box (CallId.toText call.id); "@id", box (InputId.toText input) ]

                        if changed <> 1 then
                            invalidOp "Input was already consumed."

                if not cancelled then
                    execute
                        transaction
                        "UPDATE attempts SET context_committed = 1 WHERE id = @id;"
                        [ "@id", box (AttemptId.toText attemptId) ]
                    |> ignore

                    let resultInputs =
                        request.inputs
                        |> List.choose (fun id ->
                            query
                                transaction
                                "SELECT payload FROM inputs WHERE id = @id;"
                                [ "@id", box (InputId.toText id) ]
                                (fun reader -> Serialization.decode<Input> (reader.GetFieldValue<byte[]> 0))
                            |> List.tryHead)
                        |> List.filter (fun input ->
                            match input.kind with
                            | InputKind.ToolResult _
                            | InputKind.PendingResult _ -> true
                            | _ -> false)

                    let boundary =
                        request.conversation.Length - request.inputs.Length + resultInputs.Length

                    let before = request.conversation |> List.take boundary

                    let addCut count position =
                        if count > 0 then
                            execute
                                transaction
                                "INSERT OR IGNORE INTO context_cuts(session_id, position, item_count) VALUES (@session, @position, @count);"
                                [ "@session", box (SessionId.toText call.session)
                                  "@position", box position
                                  "@count", box count ]
                            |> ignore

                    if not resultInputs.IsEmpty && Context.closed before then
                        addCut boundary (resultInputs |> List.maxBy _.position).position

                    let history = request.conversation @ Transcript.response actions

                    if Context.closed history then
                        addCut history.Length completed.position

                let admitted =
                    actions
                    |> List.mapi (fun ordinal action ->
                        let create identity target fingerprint policy key =
                            let child =
                                { id = CallId.derive [ CallId.toText call.id; identity ] |> Database.require
                                  session = call.session
                                  position = nextPosition transaction
                                  parent = Some call.id
                                  target = target
                                  binding = request.binding
                                  adapterFingerprint = fingerprint
                                  replayPolicy = policy
                                  exclusionKey = key }

                            appendCall transaction child
                            Some child

                        match action with
                        | ItemAdmission.Reply(index, body) ->
                            let child = (sessionIn transaction call.session |> Option.get).assignment.IsSome

                            create
                                ("reply:" + string (index: int))
                                (CallTarget.Reply(body, None))
                                "reply:v1"
                                (if child then
                                     ReplayPolicy.Repeatable
                                 else
                                     ReplayPolicy.AtMostOnce)
                                (Some("reply:" + SessionId.toText call.session))
                        | ItemAdmission.Tool(_, tool) ->
                            let toolId =
                                CallId.derive [ CallId.toText call.id; "tool:" + tool.providerCallId ]
                                |> Database.require

                            match toolBinding toolId (ToolRequest.ofNative tool) with
                            | Ok(fingerprint, policy, key) ->
                                create
                                    ("tool:" + tool.providerCallId)
                                    (CallTarget.nativeTool tool)
                                    fingerprint
                                    policy
                                    key
                            | Error reason ->
                                derivedInput
                                    transaction
                                    call.session
                                    call.id
                                    ("refusal:" + tool.providerCallId)
                                    (InputKind.ToolResult tool.providerCallId)
                                    (content limits reason)
                                |> ignore

                                None
                        | ItemAdmission.RejectedTool(tool, reason) ->
                            derivedInput
                                transaction
                                call.session
                                call.id
                                ("refusal:" + tool.providerCallId)
                                (InputKind.ToolResult tool.providerCallId)
                                (content limits reason)
                            |> ignore

                            None
                        | ItemAdmission.Diagnostic reason ->
                            derivedInput
                                transaction
                                call.session
                                call.id
                                ("diagnostic:" + string (ordinal: int))
                                InputKind.Continuation
                                (content limits reason)
                            |> ignore

                            None)
                    |> List.choose id

                let limited =
                    response.stopReason = StopReason.OutputLimit
                    || response.stopReason = StopReason.ContextLimit

                let repairs = if limited then controls.outputRepairs + 1 else 0

                if not cancelled then
                    let own = controlsIn transaction call.session

                    saveControls
                        transaction
                        call.session
                        { own with
                            outputRepairs = repairs
                            compactRequested = own.compactRequested || response.stopReason = StopReason.ContextLimit
                            paused = own.paused || repairs >= transaction.limits.maxOutputRepairs }

                if not cancelled && limited && repairs < transaction.limits.maxOutputRepairs then
                    derivedInput
                        transaction
                        call.session
                        call.id
                        "output-limit"
                        InputKind.Continuation
                        (content limits "Continue the interrupted response.")
                    |> ignore

                completed, admitted)

        member this.EligibleCalls(session, Instant now) =
            this.Transact(fun transaction ->
                query
                    transaction
                    "SELECT payload FROM calls WHERE session_id = @session AND cancelled = 0 AND state = 'admitted' AND context_wait = 0 AND eligible_at <= @now ORDER BY position;"
                    [ "@session", box (SessionId.toText session); "@now", box now ]
                    (fun reader -> Serialization.decode<Call> (reader.GetFieldValue<byte[]> 0)))

        member this.ClaimCall(_contentLimits, id, now, ?retryRequest: TurnRequest, ?expectedBinding: SessionBinding) =
            this.Transact(fun transaction ->
                let call, _ = callIn transaction id

                let request =
                    match call.target with
                    | CallTarget.Model ->
                        query
                            transaction
                            "SELECT payload FROM attempts WHERE call_id = @id ORDER BY number DESC;"
                            [ "@id", box (CallId.toText id) ]
                            (fun reader -> Serialization.decode<Attempt> (reader.GetFieldValue<byte[]> 0))
                        |> List.tryPick _.request
                        |> Option.map (fun original ->
                            let selected = defaultArg retryRequest original
                            validateBinding transaction call.session (defaultArg expectedBinding selected.binding)

                            if
                                original.purpose <> ModelPurpose.Respond
                                && ({ selected with
                                        binding = original.binding }
                                    <> original)
                            then
                                invalidOp "Retry must retain its compaction cut."

                            match original.purpose, retryRequest with
                            | ModelPurpose.Respond, Some fresh ->
                                if fresh.session <> call.session || fresh.purpose <> ModelPurpose.Respond then
                                    invalidOp "Retry request does not match this Call."

                                validateTurnInputs transaction fresh
                                validateBinding transaction fresh.session fresh.binding
                                fresh
                            | _ -> selected)
                    | _ -> None

                call, claimIn transaction call request now)

        member this.PendingResults(contentLimits, session) =
            this.Transact(fun transaction ->
                let calls =
                    query
                        transaction
                        "SELECT payload FROM calls WHERE session_id = @session AND kind = 'tool' AND initial_result = 0;"
                        [ "@session", box (SessionId.toText session) ]
                        (fun reader -> Serialization.decode<Call> (reader.GetFieldValue<byte[]> 0))

                for call in calls do
                    match call.target with
                    | CallTarget.Tool(_, Some providerCallId) ->
                        derivedInput
                            transaction
                            session
                            call.id
                            "initial"
                            (InputKind.PendingResult providerCallId)
                            (content
                                contentLimits
                                ("Pending Call " + CallId.toText call.id + ". Its completion will arrive later."))
                        |> ignore

                        execute
                            transaction
                            "UPDATE calls SET initial_result = 1 WHERE id = @id;"
                            [ "@id", box (CallId.toText call.id) ]
                        |> ignore
                    | _ -> ())

        member this.CompleteCall
            (contentLimits, attemptId, outcome: CallOutcome<AgentContent option>, now, ?goalBinding)
            =
            this.Transact(fun transaction ->
                let attempt = attemptIn transaction attemptId
                let call, _ = callIn transaction attempt.call
                let cancelled = callCancelled transaction call

                let isDecision =
                    match call.target with
                    | CallTarget.Tool(tool, _) -> tool.name = GoalPolicy.toolName
                    | _ -> false

                let prepared =
                    match isDecision, outcome with
                    | true, CallOutcome.Returned _ ->
                        Some(
                            try
                                let bind =
                                    goalBinding
                                    |> Option.defaultWith (fun () ->
                                        invalidOp "Goal decisions require current tool bindings.")

                                Ok(GoalTransitions.prepare transaction contentLimits call bind now)
                            with failure ->
                                Error failure.Message
                        )
                    | _ -> None

                let outcome =
                    match prepared with
                    | Some(Error reason) -> CallOutcome.Refused(Problem.create (content contentLimits reason))
                    | Some(Ok(goal, decision, _)) ->
                        let action =
                            match decision.action with
                            | GoalAction.Continue _ -> "continue"
                            | GoalAction.Wait _ -> "wait"
                            | GoalAction.Complete _ -> "complete"
                            | GoalAction.Fail -> "fail"

                        let receipt =
                            System.Text.Json.JsonSerializer.Serialize
                                {| revision = goal.revision
                                   action = action
                                   reason = ExactText.value decision.reason |}

                        CallOutcome.Returned(Some(content contentLimits receipt))
                    | None -> outcome

                let retry =
                    not cancelled
                    && executionCount transaction call.id < transaction.limits.maxAttempts

                let recorded, body, state, due =
                    match outcome with
                    | CallOutcome.Returned value ->
                        CallOutcome.Returned(AttemptOutput.Content value),
                        value |> Option.defaultWith (fun () -> content contentLimits "Completed."),
                        "settled",
                        0L
                    | CallOutcome.Refused problem -> CallOutcome.Refused problem, problem.detail, "settled", 0L
                    | CallOutcome.Failed problem -> CallOutcome.Failed problem, problem.detail, "settled", 0L
                    | CallOutcome.RetryAt(Instant instant, problem) ->
                        CallOutcome.RetryAt(Instant instant, problem),
                        problem.detail,
                        (if cancelled then "settled"
                         elif retry then "admitted"
                         else "blocked"),
                        instant
                    | CallOutcome.Indeterminate problem ->
                        let repeatable = call.replayPolicy = ReplayPolicy.Repeatable && retry

                        CallOutcome.Indeterminate problem,
                        problem.detail,
                        (if repeatable then "admitted" else "blocked"),
                        0L

                match call.target, outcome with
                | CallTarget.Tool(tool, _), CallOutcome.Returned(Some content) when tool.name = "check" ->
                    CheckResults.decode contentLimits content |> ignore
                | _ -> ()

                let call, completed = completeIn transaction attemptId recorded state now

                match prepared with
                | Some(Ok decision) ->
                    GoalTransitions.apply transaction contentLimits call completed decision now
                    |> ignore
                | Some(Error _) -> GoalTransitions.rejected transaction call now
                | None -> ()


                execute
                    transaction
                    "UPDATE calls SET eligible_at = @due WHERE id = @id;"
                    [ "@due", box due; "@id", box (CallId.toText call.id) ]
                |> ignore

                let result =
                    match call.target with
                    | CallTarget.Tool(_, Some providerCallId) when state <> "admitted" ->
                        let initial =
                            scalar
                                transaction
                                "SELECT initial_result FROM calls WHERE id = @id;"
                                [ "@id", box (CallId.toText call.id) ]
                            |> unbox<int64>

                        let kind, suffix =
                            if initial = 0L then
                                InputKind.ToolResult providerCallId, "initial"
                            else
                                InputKind.Completion, "completion:" + string (attempt.number: int64)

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
                                let kind =
                                    if deferred then
                                        InputKind.PendingResult providerCallId
                                    else
                                        kind

                                let body =
                                    match call.target, outcome with
                                    | CallTarget.Tool(tool, _), CallOutcome.Returned(Some _) when tool.name = "check" ->
                                        CheckResults.identifyCall contentLimits call.id body
                                    | _ -> body

                                Some(derivedInput transaction call.session call.id suffix kind body)

                        execute
                            transaction
                            "UPDATE calls SET initial_result = 1 WHERE id = @id;"
                            [ "@id", box (CallId.toText call.id) ]
                        |> ignore

                        match prepared, input with
                        | Some(Ok(_, decision, _)), Some receipt when
                            (match decision.action with
                             | GoalAction.Continue _ -> false
                             | _ -> true)
                            ->
                            execute
                                transaction
                                "UPDATE inputs SET useful = 0 WHERE id = @id;"
                                [ "@id", box (InputId.toText receipt.id) ]
                            |> ignore
                        | _ -> ()

                        input
                    | _ -> None

                completed, result)

        member this.FailTurn(attemptId, outcome: CallOutcome<AttemptOutput>, now) =
            this.Transact(fun transaction ->
                let attempt = attemptIn transaction attemptId
                let call, _ = callIn transaction attempt.call

                let state, due =
                    if callCancelled transaction call then
                        "settled", 0L
                    else
                        match outcome with
                        | _ when executionCount transaction call.id >= transaction.limits.maxAttempts -> "blocked", 0L
                        | CallOutcome.Refused problem when
                            problem.kind = ProblemKind.TooLarge
                            && (attempt.request
                                |> Option.exists (fun request -> request.purpose = ModelPurpose.Respond))
                            ->
                            execute
                                transaction
                                "UPDATE calls SET context_wait = 1 WHERE id = @id;"
                                [ "@id", box (CallId.toText call.id) ]
                            |> ignore

                            "admitted", 0L
                        | CallOutcome.RetryAt(Instant instant, _) -> "admitted", instant
                        | CallOutcome.Indeterminate _ -> "admitted", 0L
                        | _ -> "blocked", 0L

                let _, completed = completeIn transaction attemptId outcome state now

                execute
                    transaction
                    "UPDATE calls SET eligible_at = @due WHERE id = @id;"
                    [ "@due", box due; "@id", box (CallId.toText call.id) ]
                |> ignore

                completed)

        member this.BlockBinding(id) =
            this.Transact(fun transaction ->
                execute
                    transaction
                    "UPDATE calls SET state = 'blocked' WHERE id = @id AND state = 'admitted';"
                    [ "@id", box (CallId.toText id) ]
                |> ignore)

        member this.ObserveUsage(attemptId, reported: ModelUsage) =
            this.Transact(fun transaction ->
                let attempt = attemptIn transaction attemptId

                if attempt.completedAt.IsNone && attempt.request.IsSome then
                    let usage = ModelUsage.merge attempt.usage reported

                    let lowerBound =
                        match usage.inputTokens, usage.outputTokens with
                        | Some input, Some output when input <= Int64.MaxValue - output -> input + output
                        | _ -> 0L

                    execute
                        transaction
                        "UPDATE attempts SET metadata = @metadata, payload = @payload, charge = MAX(charge, @observed) WHERE id = @id AND completed = 0;"
                        [ "@id", box (AttemptId.toText attemptId)
                          "@metadata", attemptMetadata transaction { attempt with usage = usage }
                          "@payload", Database.blob { attempt with usage = usage }
                          "@observed", box lowerBound ]
                    |> ignore)
