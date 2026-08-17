namespace Galatea.Runtime

open System
open System.Threading
open System.Threading.Tasks
open Galatea.Core

[<RequireQualifiedAccess>]
type LoopFailure =
    | ModelCall of ModelCallError
    | ModelAttempt of ModelAttemptError
    | TransitionCommit of TransitionCommitError
    | Authority of AuthorityError
    | MissingRecoveryReserve
    | InconsistentAttempt

[<RequireQualifiedAccess>]
type LoopResult =
    | Committed of ValidatedTransition * ReplyDispatch
    | ModelFailed
    | ModelLost
    | InvalidProposal
    | TransitionRejected of TransitionCommitError
    | RuntimeFailure of LoopFailure

module Loop =

    type private RecordedModelOutcome =
        | Terminal of LoopResult
        | Returned of ModelAttempt * byte[]

    let private attemptError error =
        LoopResult.RuntimeFailure(LoopFailure.ModelAttempt error)

    let internal classifyTransitionFailure (failure: TransitionCommitError) =
        match failure.reason with
        | TransitionCommitFailure.InvalidTransition _
        | TransitionCommitFailure.Retention _
        | TransitionCommitFailure.InvalidContentReference _
        | TransitionCommitFailure.InvalidEvidenceReference _
        | TransitionCommitFailure.CapacityExhausted
        | TransitionCommitFailure.ThreadPositionExhausted -> LoopResult.TransitionRejected failure
        | TransitionCommitFailure.CallNotRecorded
        | TransitionCommitFailure.PendingState _
        | TransitionCommitFailure.CorruptStore _
        | TransitionCommitFailure.StorageFailure _ -> LoopResult.RuntimeFailure(LoopFailure.TransitionCommit failure)

    let private boundedDiagnostic limits call value =
        let maximum =
            min (LoopLimits.maximumDiagnosticBytes limits) (ModelCall.recoveryReserveUnits call)

        if maximum <= 0L then
            None
        else
            Some(Diagnostics.bound maximum value)

    let private recordFailed limits clock call attempt usage value =
        match boundedDiagnostic limits call value with
        | None -> LoopResult.RuntimeFailure LoopFailure.MissingRecoveryReserve
        | Some diagnostic ->
            match ModelAttempt.recordFailed (clock ()) diagnostic usage attempt with
            | Ok _ -> LoopResult.ModelFailed
            | Error failure -> attemptError failure

    let private recordNotStarted limits clock call attempt value =
        match boundedDiagnostic limits call value with
        | None -> LoopResult.RuntimeFailure LoopFailure.MissingRecoveryReserve
        | Some diagnostic ->
            match ModelAttempt.recordNotStarted (clock ()) diagnostic attempt with
            | Ok _ -> LoopResult.ModelFailed
            | Error failure -> attemptError failure

    let private recordLost limits clock call attempt usage value =
        match boundedDiagnostic limits call value with
        | None -> LoopResult.RuntimeFailure LoopFailure.MissingRecoveryReserve
        | Some diagnostic ->
            match ModelAttempt.recordLost (clock ()) diagnostic usage attempt with
            | Ok _ -> LoopResult.ModelLost
            | Error failure -> attemptError failure

    let private recordOutcome limits clock call attempt =
        function
        | ModelOutcome.Failed(diagnostic, usage) ->
            recordFailed limits clock call attempt usage (ExactText.value diagnostic)
            |> RecordedModelOutcome.Terminal
        | ModelOutcome.Lost(diagnostic, usage) ->
            recordLost limits clock call attempt usage (ExactText.value diagnostic)
            |> RecordedModelOutcome.Terminal
        | ModelOutcome.Returned(response, usage) ->
            match
                ModelAttempt.recordReturned (LoopLimits.maximumResponseBytes limits) (clock ()) response usage attempt
            with
            | Ok returned -> RecordedModelOutcome.Returned(returned, response)
            | Error failure when failure.reason = ModelAttemptFailure.ResponseTooLarge ->
                recordFailed limits clock call attempt usage "model response exceeded its reserved limit"
                |> RecordedModelOutcome.Terminal
            | Error failure -> failure |> attemptError |> RecordedModelOutcome.Terminal

    let private replyIdentity transition =
        transition
        |> ValidatedTransition.actions
        |> List.tryPick (fun action ->
            match ValidatedAction.intent action with
            | ActionIntent.Reply _ -> Some(ValidatedAction.id action)
            | _ -> None)

    let private dispatchReply limits clock dispatcher output cancellation transition =
        task {
            match replyIdentity transition, output with
            | None, _ -> return ReplyDispatch.NoReply
            | Some id, None -> return ReplyDispatch.Unsent id
            | Some id, Some adapter ->
                try
                    return! ReplyDispatcher.deliverAction limits clock dispatcher adapter id cancellation
                with _ ->
                    return ReplyDispatch.Uncertain id
        }

    let private commitProposal limits clock dispatcher output cancellation call proposal =
        task {
            match TransitionCommit.commit (LoopLimits.state limits) (clock ()) call proposal with
            | Error failure -> return classifyTransitionFailure failure
            | Ok transition ->
                let! dispatch = dispatchReply limits clock dispatcher output cancellation transition
                return LoopResult.Committed(transition, dispatch)
        }

    let private decodeAndCommit limits clock decode dispatcher output cancellation call attempt response =
        task {
            let decoded =
                try
                    decode (ModelCall.id call) response
                with failure ->
                    let diagnostic =
                        Diagnostics.fromException (LoopLimits.maximumDiagnosticBytes limits) failure

                    Error diagnostic

            match decoded with
            | Ok proposal -> return! commitProposal limits clock dispatcher output cancellation call proposal
            | Error diagnostic ->
                match boundedDiagnostic limits call (ExactText.value diagnostic) with
                | None -> return LoopResult.RuntimeFailure LoopFailure.MissingRecoveryReserve
                | Some bounded ->
                    match ModelAttempt.rejectReturned (clock ()) bounded attempt with
                    | Ok() -> return LoopResult.InvalidProposal
                    | Error failure -> return attemptError failure
        }

    let private invoke limits clock decode dispatcher model output (cancellation: CancellationToken) call attempt =
        task {
            match Dispatcher.beginSend dispatcher (ModelAttempt.authorization attempt) with
            | Error failure ->
                let diagnostic = sprintf "model send rejected by dispatcher: %A" failure.reason

                return recordNotStarted limits clock call attempt diagnostic
            | Ok sendLease ->
                let! recorded =
                    task {
                        use _sendLease = sendLease

                        use attemptCancellation =
                            CancellationTokenSource.CreateLinkedTokenSource cancellation

                        let timeout =
                            TimeSpan.FromMilliseconds(float (ModelCall.maximumAttemptMilliseconds call))

                        attemptCancellation.CancelAfter timeout

                        let! outcome =
                            task {
                                try
                                    let invocation =
                                        ModelAdapter.invoke
                                            (ModelRequest.create call attempt)
                                            attemptCancellation.Token
                                            model

                                    return! invocation.WaitAsync(attemptCancellation.Token)
                                with failure ->
                                    let diagnostic =
                                        if Diagnostics.isAttemptTimeout cancellation attemptCancellation.Token then
                                            Diagnostics.bound
                                                (LoopLimits.maximumDiagnosticBytes limits)
                                                "model call exceeded its time limit"
                                        else
                                            Diagnostics.fromException (LoopLimits.maximumDiagnosticBytes limits) failure

                                    return ModelOutcome.Lost(diagnostic, None)
                            }

                        return recordOutcome limits clock call attempt outcome
                    }

                match recorded with
                | RecordedModelOutcome.Terminal result -> return result
                | RecordedModelOutcome.Returned(returned, response) ->
                    return! decodeAndCommit limits clock decode dispatcher output cancellation call returned response
        }

    let private recover limits clock decode dispatcher output cancellation call attempt =
        match ModelAttempt.status attempt with
        | ModelAttemptStatus.Authorized ->
            Task.FromResult(
                recordLost limits clock call attempt None "authorized model attempt recovered without a response"
            )
        | ModelAttemptStatus.Returned response ->
            decodeAndCommit limits clock decode dispatcher output cancellation call attempt response
        | ModelAttemptStatus.Failed _
        | ModelAttemptStatus.Lost _ -> Task.FromResult(LoopResult.RuntimeFailure LoopFailure.InconsistentAttempt)

    let abandonRecorded limits clock agent thread reason =
        match ModelCall.tryOpenRecordedForThread agent thread with
        | Error failure -> Error(LoopFailure.ModelCall failure)
        | Ok None -> Ok false
        | Ok(Some call) ->
            match boundedDiagnostic limits call reason with
            | None -> Error LoopFailure.MissingRecoveryReserve
            | Some diagnostic ->
                match ModelAttempt.abandonRecorded (clock ()) diagnostic call with
                | Ok() -> Ok true
                | Error failure -> Error(LoopFailure.ModelAttempt failure)

    let advance limits clock decode dispatcher model output context cancellation : Task<LoopResult> =
        task {
            let agent = Dispatcher.agent dispatcher

            match
                ModelCall.record (LoopLimits.state limits) (LoopLimits.callCapacity limits) agent (clock ()) context
            with
            | Error failure -> return LoopResult.RuntimeFailure(LoopFailure.ModelCall failure)
            | Ok recorded ->
                let call = ModelCallRecord.call recorded

                match ModelAttempt.openExisting call with
                | Error failure -> return attemptError failure
                | Ok(Some attempt) -> return! recover limits clock decode dispatcher output cancellation call attempt
                | Ok None ->
                    if ModelCall.recoveryReserveUnits call <= 0L then
                        return LoopResult.RuntimeFailure LoopFailure.MissingRecoveryReserve
                    else
                        match AuthorityGate.authorizeModel dispatcher call (ModelAdapter.binding model) (clock ()) with
                        | Error failure -> return LoopResult.RuntimeFailure(LoopFailure.Authority failure)
                        | Ok attempt ->
                            return! invoke limits clock decode dispatcher model output cancellation call attempt
        }
