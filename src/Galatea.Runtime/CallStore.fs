namespace Galatea.Runtime

open System
open Galatea.Core
open StoreRecords

[<AutoOpen>]
module CallStore =
    type Store with
        member internal this.BeginModelStepForDispatch(request: TurnRequest, now, ?expectedCancelPosition: int64) =
            this.TransactDispatch(fun transaction ->
                validateCancellation transaction request.session expectedCancelPosition

                if request.purpose <> ModelPurpose.Respond then
                    Dispatch.reject "A normal turn requires a response request."

                if request.inputs.IsEmpty then
                    Dispatch.reject "A turn requires useful input."

                validateTurnInputs transaction request
                SessionContext.validateRequest transaction request

                validateBinding transaction request.session request.binding

                let useful =
                    request.inputs
                    |> List.exists (fun id ->
                        scalar
                            transaction
                            "SELECT useful FROM entries WHERE id = @id;"
                            [ "@id", box (EntryId.toText id) ]
                        |> unbox<int64> = 1L)

                if not useful then
                    Dispatch.reject "A turn requires useful input."

                let position = nextPosition transaction

                let call =
                    { id =
                        CallId.derive [ "model"; SessionId.toText request.session; string (position: int64) ]
                        |> Result.mapError _.Message
                        |> Database.require
                      session = request.session
                      position = position
                      parent = None
                      target = CallTarget.Model
                      binding = request.binding
                      resources = CallResources.execution None }

                let observation = beginModelIn transaction call request now

                ConversationPath.beginRequest transaction request
                GoalRecords.resume transaction call.session

                call, observation)

        member this.BeginModelStep(request: TurnRequest, now) =
            this.BeginModelStepForDispatch(request, now)
            |> Result.mapError DispatchError.message

        member this.CommitTurn(limits, observationId, response: TurnResponse, toolResources, now) =
            this.Transact(fun transaction ->
                let observation = observationIn transaction observationId

                let record =
                    observation.request
                    |> Option.defaultWith (fun () -> Dispatch.reject "CallObservation has no model request.")

                let source, _ = callIn transaction observation.id

                if source.target <> CallTarget.Model || record.purpose <> ModelPurpose.Respond then
                    Dispatch.reject "A normal response requires a responding model invocation."

                let cancelled = callCancelled transaction source

                let request =
                    if cancelled then
                        ModelRequestRecord.compose record [] []
                    else
                        SessionContext.compose transaction record

                match boundedModelOutcomeIn transaction limits observationId (CallOutcome.Returned response) with
                | CallOutcome.Failed problem ->
                    let call, completed =
                        completeIn transaction observationId (CallOutcome.Failed problem) CallState.Settled now

                    if not cancelled then
                        saveControls
                            transaction
                            call.session
                            { controlsIn transaction call.session with
                                paused = true }

                    completed, [], []
                | _ ->
                    let call, completed =
                        completeIn
                            transaction
                            observationId
                            (CallOutcome.Returned(InvocationOutput.Model response))
                            CallState.Settled
                            now

                    let controls = dispatchControlsIn transaction call.session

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
                                    "UPDATE entries SET consumed_by = @call WHERE id = @id AND consumed_by IS NULL;"
                                    [ "@call", box (CallId.toText call.id); "@id", box (EntryId.toText input) ]

                            if changed <> 1 then
                                invalidOp "Input was already consumed."

                    if not cancelled then
                        execute
                            transaction
                            "UPDATE observations SET context_committed = 1 WHERE id = @id;"
                            [ "@id", box (CallId.toText observationId) ]
                        |> ignore

                        let resultInputs =
                            SessionContext.readInputs transaction call.session request.inputs
                            |> List.filter (fun input ->
                                match input.kind with
                                | InputKind.ToolResult _ -> true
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

                        let indices = Transcript.responseIndices response actions
                        SessionContext.append transaction call.session completed request.inputs response indices
                        ConversationPath.appendResponse transaction call.session completed indices
                        let history = request.conversation @ Transcript.response actions

                        if Context.closed history then
                            addCut history.Length completed.position

                    let replies =
                        actions
                        |> List.choose (function
                            | ItemAdmission.Reply(_, body) -> Some body
                            | _ -> None)

                    let admitted =
                        actions
                        |> List.mapi (fun ordinal action ->
                            let create identity target resources =
                                let child =
                                    { id =
                                        CallId.derive [ CallId.toText call.id; identity ]
                                        |> Result.mapError _.Message
                                        |> Database.require
                                      session = call.session
                                      position = nextPosition transaction
                                      parent = Some call.id
                                      target = target
                                      binding = request.binding
                                      resources = resources }

                                enqueueTool transaction child
                                Some child

                            match action with
                            | ItemAdmission.Reply _ -> None
                            | ItemAdmission.Tool(_, tool) ->
                                let toolId =
                                    CallId.derive [ CallId.toText call.id; "tool:" + tool.providerCallId ]
                                    |> Result.mapError _.Message
                                    |> Database.require

                                match toolResources toolId (ToolRequest.ofNative tool) with
                                | Ok resources ->
                                    create ("tool:" + tool.providerCallId) (CallTarget.nativeTool tool) resources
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
                                compactRequested =
                                    own.compactRequested || response.stopReason = StopReason.ContextLimit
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

                    if not cancelled then
                        ConversationPath.finishIfIdle transaction call.session

                    completed, admitted, replies)

        member internal this.ModelInFlight(session) =
            this.Transact(fun transaction -> modelInFlightIn transaction session)

        member internal this.ToolReadiness(call) =
            this.Transact(fun transaction -> toolReadinessIn transaction call)

        member this.ReadyTools(session) =
            this.Transact(fun transaction -> readyToolsIn transaction session (dispatchControlsIn transaction session))

        member internal this.StartToolForDispatch(id, now) =
            this.TransactDispatch(fun transaction ->
                let call, _ = callIn transaction id

                if call.target = CallTarget.Model then
                    Dispatch.reject "A model operation cannot be replayed. Compose a fresh request."

                call, startToolIn transaction call now)

        member this.StartTool(id, now) =
            this.StartToolForDispatch(id, now) |> Result.mapError DispatchError.message

        member internal this.HasUnobservedToolResults(session) =
            this.Transact(fun transaction -> hasUnobservedToolResults transaction session)

        member internal this.CompleteTool
            (contentLimits, observationId, outcome: CallOutcome<AgentContent option>, now)
            =
            this.Transact(fun transaction ->
                let observation = observationIn transaction observationId
                let call, _ = callIn transaction observation.id

                let isDecision =
                    match call.target with
                    | CallTarget.Tool(tool, _) -> tool.name = GoalTool.toolName
                    | CallTarget.Model -> Dispatch.reject "A tool result requires a tool invocation."

                let prepared =
                    match isDecision, outcome with
                    | true, CallOutcome.Returned _ ->
                        Some(
                            try
                                Ok(GoalTransitions.prepare transaction contentLimits call)
                            with :? DispatchException as failure ->
                                Error failure.Message
                        )
                    | _ -> None

                let outcome =
                    match prepared with
                    | Some(Error reason) -> CallOutcome.Refused(Problem.create (content contentLimits reason))
                    | Some(Ok(goal, decision)) ->
                        let action =
                            match decision.action with
                            | GoalAction.Wait -> "wait"
                            | GoalAction.Complete -> "complete"
                            | GoalAction.Fail -> "fail"

                        let receipt =
                            System.Text.Json.JsonSerializer.Serialize
                                {| revision = goal.revision
                                   action = action
                                   reason = ExactText.value decision.reason |}

                        CallOutcome.Returned(Some(content contentLimits receipt))
                    | None -> outcome

                let recorded, body, state =
                    match outcome with
                    | CallOutcome.Returned value ->
                        CallOutcome.Returned(InvocationOutput.Tool value),
                        value |> Option.defaultWith (fun () -> content contentLimits "Completed."),
                        CallState.Settled
                    | CallOutcome.Refused problem -> CallOutcome.Refused problem, problem.detail, CallState.Settled
                    | CallOutcome.Failed problem -> CallOutcome.Failed problem, problem.detail, CallState.Settled
                    | CallOutcome.Indeterminate problem ->
                        CallOutcome.Indeterminate problem, problem.detail, CallState.Blocked

                let call, completed = completeIn transaction observationId recorded state now

                match prepared with
                | Some(Ok decision) ->
                    GoalTransitions.apply transaction contentLimits call completed decision now
                    |> ignore
                | Some(Error _) -> GoalTransitions.rejected transaction call
                | None -> ()


                let result = deliverToolResult transaction call "completion" body

                match prepared, result with
                | Some(Ok _), Some receipt ->
                    // Successful goal decisions preserve native pairing without
                    // independently waking the model.
                    execute
                        transaction
                        "UPDATE entries SET useful = 0 WHERE id = @id;"
                        [ "@id", box (EntryId.toText receipt.id) ]
                    |> ignore
                | _ -> ()

                ConversationPath.finishIfIdle transaction call.session
                completed, result)

        member internal this.FailTurn(observationId, outcome: CallOutcome<TurnResponse>, now) =
            this.Transact(fun transaction ->
                let observation = observationIn transaction observationId
                let call, _ = callIn transaction observation.id

                if
                    call.target <> CallTarget.Model
                    || observation.request
                       |> Option.forall (fun request -> request.purpose <> ModelPurpose.Respond)
                then
                    Dispatch.reject "A turn failure requires a responding model invocation."

                match outcome with
                | CallOutcome.Returned _ -> Dispatch.reject "A successful response must be committed as a turn."
                | _ -> ()

                let cancelled = callCancelled transaction call

                let _, completed =
                    completeIn
                        transaction
                        observationId
                        (CallOutcome.map InvocationOutput.Model outcome)
                        CallState.Settled
                        now

                if not cancelled then
                    match outcome with
                    | CallOutcome.Refused { kind = ProblemKind.Provider error
                                            execution = ExecutionEvidence.NotStarted } when
                        error.kind = ProviderErrorKind.ContextLimit
                        ->
                        execute
                            transaction
                            "UPDATE calls SET context_wait = 1 WHERE id = @id;"
                            [ "@id", box (CallId.toText call.id) ]
                        |> ignore

                        saveControls
                            transaction
                            call.session
                            { controlsIn transaction call.session with
                                compactRequested = true }
                    | _ ->
                        saveControls
                            transaction
                            call.session
                            { controlsIn transaction call.session with
                                paused = true }

                completed)

        member this.ObserveUsage(observationId, reported: ModelUsage) =
            this.Transact(fun transaction -> observeUsageIn transaction observationId reported)
