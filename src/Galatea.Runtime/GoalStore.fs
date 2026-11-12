namespace Galatea.Runtime

open System
open System.Text.Json
open Galatea.Core
open StoreRecords

module internal GoalQueries =
    let hasUnseenGuidance transaction session position =
        let owner = sessionIn transaction session |> Option.get

        query
            transaction
            "SELECT payload FROM entries WHERE session_id = @session AND kind = 'message' AND retired = 0 AND (consumed_by IS NULL OR position > @position);"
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
            "SELECT id FROM calls WHERE session_id = @session AND state <> 'settled' AND cancelled = @active UNION SELECT s.execution_call FROM sessions s JOIN calls c ON c.id = s.execution_call WHERE c.session_id = @session AND c.cancelled <> @revoked AND s.report_input IS NULL ORDER BY 1;"
            [ "@session", box (SessionId.toText session)
              "@active", box (CallCancellation.code CallCancellation.Active)
              "@revoked", box (CallCancellation.code CallCancellation.AuthorityRevoked) ]
            (fun reader ->
                CallId.tryParse (reader.GetString 0)
                |> Result.mapError _.Message
                |> Stored.corruptOnError)

    let stoppingObservation transaction session (goal: Goal) =
        query
            transaction
            "SELECT a.payload FROM observations a JOIN calls c ON c.id = a.id WHERE c.session_id = @session AND c.goal_revision = @revision AND c.cancelled = @active AND a.purpose = 'respond' AND a.context_committed = 1 ORDER BY a.position DESC LIMIT 1;"
            [ "@session", box (SessionId.toText session)
              "@revision", box goal.revision
              "@active", box (CallCancellation.code CallCancellation.Active) ]
            (fun reader -> Serialization.decode<CallObservation> (reader.GetFieldValue<byte[]> 0))
        |> List.tryHead
        |> Option.filter (fun observation ->
            match observation.outcome with
            | Some(CallOutcome.Returned(InvocationOutput.Model response)) ->
                response.stopReason = StopReason.Natural
                && not (
                    response.items
                    |> List.exists (function
                        | ModelItem.ToolCall _ -> true
                        | _ -> false)
                )
            | _ -> false)

    let continuationKey (observation: CallObservation) =
        "goal-continue:" + CallId.toText observation.id

    let hasContinuation transaction (observation: CallObservation) =
        let id =
            EntryId.derive [ CallId.toText observation.id; continuationKey observation ]
            |> Result.mapError _.Message
            |> Stored.corruptOnError

        scalar transaction "SELECT COUNT(*) FROM entries WHERE id = @id;" [ "@id", box (EntryId.toText id) ]
        |> unbox<int64>
        <> 0L

    let hasPendingContinuation transaction session =
        match GoalRecords.read transaction session with
        | Some goal when goal.state = GoalState.Active ->
            stoppingObservation transaction session goal
            |> Option.exists (fun observation -> not (hasContinuation transaction observation))
        | _ -> false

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
                "SELECT payload FROM observations WHERE id = @id AND context_committed = 1 LIMIT 1;"
                [ "@id", box (CallId.toText parentId) ]
                (fun reader -> Serialization.decode<CallObservation> (reader.GetFieldValue<byte[]> 0))
            |> List.tryHead
            |> Option.defaultWith (fun () -> Dispatch.reject "The parent response is not committed.")

        let request =
            source.request
            |> Option.defaultWith (fun () -> Dispatch.reject "The parent request is missing.")

        let requestPosition =
            scalar
                transaction
                "SELECT request_position FROM observations WHERE id = @id;"
                [ "@id", box (CallId.toText source.id) ]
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
            | Some(CallOutcome.Returned(InvocationOutput.Model response)) -> response
            | _ -> Dispatch.reject "The parent model did not return a goal decision."

        let identity =
            CallId.derive [ CallId.toText parentId; "tool:" + providerId ]
            |> Result.mapError _.Message
            |> Stored.corruptOnError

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

    let currentGoal transaction (call: Call) parent requestPosition =

        let goal =
            GoalRecords.read transaction call.session
            |> Option.filter Goal.isOpen
            |> Option.defaultWith (fun () -> Dispatch.reject "There is no open goal.")

        let revision =
            scalar transaction "SELECT goal_revision FROM calls WHERE id = @id;" [ "@id", box (CallId.toText call.id) ]

        let newerModel =
            scalar
                transaction
                "SELECT COUNT(*) FROM calls WHERE session_id = @session AND kind = 'model' AND position > @position;"
                [ "@session", box (SessionId.toText call.session)
                  "@position", box requestPosition ]
            |> unbox<int64>

        Goal.validateContext
            goal
            { revision =
                if revision = box DBNull.Value then
                    None
                else
                    Some(unbox<int64> revision)
              cancelled = callCancelled transaction call || callCancelled transaction parent
              unseenGuidance = GoalQueries.hasUnseenGuidance transaction call.session requestPosition
              newerRequest = newerModel <> 0L }
        |> Dispatch.rejectOnError

        goal

    let prepare transaction limits (call: Call) =
        let tool, parent, requestPosition, response = source transaction call
        let goal = currentGoal transaction call parent requestPosition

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

        let decision =
            GoalTool.decodeArguments limits tool.arguments |> Dispatch.rejectOnError

        if decision.action = GoalAction.Wait then
            let unread =
                scalar
                    transaction
                    """
                    SELECT EXISTS(SELECT 1 FROM entries WHERE session_id = @session
                        AND kind IN ('message', 'observation') AND retired = 0 AND consumed_by IS NULL);
                    """
                    [ "@session", box (SessionId.toText call.session) ]
                |> unbox<int64>
                <> 0L

            if unread then
                Dispatch.reject "Read pending messages before waiting."

            let session = sessionIn transaction call.session |> Option.get

            match session.assignment with
            | Some assignment when not (ChildMessages.capacity transaction assignment.parent) ->
                Dispatch.reject "Parent inbox cannot accept a waiting notice."
            | _ -> ()

        let pending =
            GoalQueries.pending transaction call.session
            |> List.filter ((<>) call.id)
            |> Set.ofList

        if
            decision.action = GoalAction.Complete
            && (pending
                |> Set.exists (fun id -> let other, _ = callIn transaction id in other.position > requestPosition))
        then
            Dispatch.reject "New unfinished work must be inspected before completion."

        Goal.validateDecision goal decision |> Dispatch.rejectOnError

        for id in decision.observations do
            let observed, _ = callIn transaction id

            if observed.position >= requestPosition then
                Dispatch.reject "Goal observations must name retained invocations preceding the parent request."

        goal, decision

    let apply transaction limits (call: Call) (completed: CallObservation) (goal: Goal, decision: GoalDecision) now =
        GoalRecords.retireContinuation transaction call.session

        let goal =
            { goal with
                reason = decision.reason
                lastDecision = Some completed.id
                observations = decision.observations }

        let ended =
            match decision.action with
            | GoalAction.Wait -> { goal with state = GoalState.Waiting }
            | GoalAction.Complete -> Goal.finish GoalState.Completed goal.reason goal
            | GoalAction.Fail ->
                cancelCalls transaction limits call.session now (Some goal.revision)
                Goal.finish GoalState.Failed goal.reason goal

        GoalRecords.save transaction call.session ended

        if ended.state = GoalState.Waiting then
            GoalRecords.notice transaction limits call.session call.id ended |> ignore

        ended

    let retireEnded transaction limits session now =
        match GoalRecords.read transaction session with
        | Some work when Goal.isOpen work ->
            let outcome =
                if (dispatchControlsIn transaction session).ended then
                    Some(GoalState.Cancelled, "Goal authority ended.")
                else
                    None

            match outcome with
            | Some(outcome, reason) ->
                GoalRecords.retireContinuation transaction session
                cancelSessionWork transaction limits session now

                let reason =
                    ExactText.tryCreate limits.maxInlineUtf8Bytes reason
                    |> Result.mapError _.Message
                    |> Stored.corruptOnError

                Goal.finish outcome reason work |> GoalRecords.save transaction session
                true
            | None -> false
        | _ -> false

    let rejected transaction (call: Call) =
        let current =
            try
                let _, parent, requestPosition, _ = source transaction call
                Some(currentGoal transaction call parent requestPosition)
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
        member this.RetireEndedGoal(session, limits, now) =
            this.Transact(fun transaction -> GoalTransitions.retireEnded transaction limits session now)

        member this.HasContinuation(session) =
            this.Transact(fun transaction -> GoalQueries.hasPendingContinuation transaction session)

        member this.PrepareContinuation(session, limits) =
            this.Transact(fun transaction ->
                requireAdmission transaction

                let controls = dispatchControlsIn transaction session

                let busy =
                    scalar
                        transaction
                        "SELECT (SELECT COUNT(*) FROM entries WHERE session_id = @session AND consumed_by IS NULL AND retired = 0 AND useful = 1) + (SELECT COUNT(*) FROM calls WHERE session_id = @session AND kind = 'model' AND state = 'running');"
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
                        [ "@input", box (EntryId.toText input.id)
                          "@session", box (SessionId.toText session) ]
                    |> ignore

                    Some input

                if
                    controls.ended
                    || controls.paused
                    || controls.stopped
                    || controls.budgetPaused
                    || busy <> 0L
                then
                    None
                else
                    match GoalRecords.read transaction session with
                    | Some goal when goal.state = GoalState.Active ->
                        GoalQueries.stoppingObservation transaction session goal
                        |> Option.bind (fun stop ->
                            if GoalQueries.hasContinuation transaction stop then
                                None
                            else
                                let goal =
                                    { goal with
                                        continuations = goal.continuations + 1 }

                                let input = continueGoal goal stop.id (GoalQueries.continuationKey stop)
                                GoalTransitions.pauseIfNeeded transaction session goal
                                input)
                    | _ -> None)
