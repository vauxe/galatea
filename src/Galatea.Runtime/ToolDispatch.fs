namespace Galatea.Runtime

open System
open System.Threading
open System.Threading.Tasks
open Galatea.Core

[<RequireQualifiedAccess>]
type ToolDispatchFailure =
    | ContractMismatch
    | DiagnosticCapacityRequired
    | MissingAttempt
    | BindingChanged
    | Operation of OperationError
    | Authority of AuthorityError
    | Dispatcher of DispatcherError

type ToolDispatchError =
    { actionId: ActionId
      reason: ToolDispatchFailure }

[<RequireQualifiedAccess>]
type ToolDispatchResult =
    | Dispatched of ActionState
    | RecoveryRequired of ActionState
    | Reconciled of ActionState
    | RecoveryPending of ActionState
    | RecoveryExhausted of ActionState

module ToolDispatchResult =

    let state =
        function
        | ToolDispatchResult.Dispatched state
        | ToolDispatchResult.RecoveryRequired state
        | ToolDispatchResult.Reconciled state
        | ToolDispatchResult.RecoveryPending state
        | ToolDispatchResult.RecoveryExhausted state -> state

module ToolDispatch =

    let private error actionId reason =
        Error { actionId = actionId; reason = reason }

    let private operationError (failure: OperationError) =
        error failure.actionId (ToolDispatchFailure.Operation failure)

    let private diagnosticCapacity limits policy =
        let maximum =
            min limits.maxInlineUtf8Bytes (policy |> ToolPolicy.limits |> ActionAttemptLimits.maximumResultBytes)

        if limits.maxParts <= 0 || maximum <= 0L then
            None
        else
            Some maximum

    let private diagnosticContent limits policy value =
        diagnosticCapacity limits policy
        |> Option.map (fun maximum ->
            [ AgentContent.Text(Diagnostics.bound maximum value) ]
            |> StateContent.tryCreate limits
            |> Result.defaultWith (fun failure ->
                invalidOp (sprintf "could not construct a bounded tool diagnostic: %A" failure)))

    let private sameContract action binding =
        CommittedToolAction.contract action = (binding |> ToolBinding.contract |> ToolContract.key)

    let private samePolicy attempt policy conflicts =
        let spec = ActionAttempt.spec attempt

        spec.binding = ToolPolicy.binding policy
        && spec.effect = ToolPolicy.effect policy
        && spec.repeatability = ToolPolicy.repeatability policy
        && spec.conflicts = conflicts
        && spec.recovery = ToolPolicy.recovery policy
        && spec.limits = ToolPolicy.limits policy
        && spec.resources = ToolPolicy.resources policy
        && spec.reservation = ToolPolicy.reservation policy
        && spec.notificationRule = ToolPolicy.notificationRule policy

    let private effectiveConflicts policy adapter input =
        ToolAdapter.requestConflicts input adapter
        |> Option.defaultValue (ToolPolicy.conflicts policy)

    let private attemptSpec authorizedAt policy conflicts =
        { ToolPolicy.attemptSpec authorizedAt policy with
            conflicts = conflicts }

    let private openAction limits dispatcher binding actionId =
        let agent = Dispatcher.agent dispatcher

        match Operations.openToolAction limits agent actionId with
        | Error failure -> operationError failure
        | Ok action when sameContract action binding -> Ok action
        | Ok _ -> error actionId ToolDispatchFailure.ContractMismatch

    let private openState limits dispatcher actionId =
        match Operations.openState limits (Dispatcher.agent dispatcher) actionId with
        | Ok state -> Ok state
        | Error failure -> operationError failure

    let private observation invocation =
        let result, usage =
            match invocation with
            | ToolInvocation.Completed(result, usage) ->
                InvocationObservation.tryCreate InvocationOutcome.Returned EffectSettlement.ProvenStopped result None,
                usage
            | ToolInvocation.ReturnedOpen(result, handle, usage) ->
                InvocationObservation.tryCreate InvocationOutcome.Returned EffectSettlement.MayStillRun result handle,
                usage
            | ToolInvocation.Refused(result, usage) ->
                InvocationObservation.tryCreate InvocationOutcome.Refused EffectSettlement.ProvenStopped result None,
                usage
            | ToolInvocation.Uncertain(result, usage) ->
                InvocationObservation.tryCreate InvocationOutcome.Uncertain EffectSettlement.MayStillRun result None,
                usage

        result
        |> Result.defaultWith (fun failure ->
            invalidOp (sprintf "tool invocation produced an invalid observation: %A" failure)),
        usage

    let private recoverySettlement uncertain usage =
        match uncertain, usage with
        | true, None -> ResourceSettlement.WorstCase
        | _, value -> value |> Option.map ResourceUsage.spendUnits |> ResourceSettlement.Observed

    let private exhaust limits clock dispatcher attempt evidence resourceSettlement =
        let recorded =
            match ActionAttempt.kind attempt with
            | ActionAttemptKind.Initial ->
                Operations.recordRecoveryExhausted limits (Dispatcher.agent dispatcher) attempt evidence (clock ())
            | ActionAttemptKind.Recovery _ ->
                Operations.recordRecoveryExhaustedWithResources
                    limits
                    (Dispatcher.agent dispatcher)
                    attempt
                    evidence
                    (resourceSettlement |> Option.defaultValue ResourceSettlement.WorstCase)
                    (clock ())

        match recorded with
        | Error failure -> operationError failure
        | Ok _ ->
            openState limits dispatcher (ActionAttempt.action attempt)
            |> Result.map ToolDispatchResult.RecoveryExhausted

    let private finishInitial limits clock dispatcher policy attempt started invocation =
        let agent = Dispatcher.agent dispatcher
        let observed, usage = observation invocation

        let recorded =
            if started then
                Operations.recordInvocation limits agent attempt observed usage (clock ())
            else
                Operations.recordUnsentInvocation limits agent attempt observed (clock ())

        match recorded with
        | Error failure -> operationError failure
        | Ok _ ->
            match openState limits dispatcher (ActionAttempt.action attempt) with
            | Error failure -> Error failure
            | Ok state when
                ActionState.settlement state = Some EffectSettlement.MayStillRun
                && ActionAttemptLimits.maximumRecoveryAttempts (ToolPolicy.limits policy) = 0L
                ->
                match diagnosticContent limits policy "automatic recovery is not configured" with
                | None -> error (ActionAttempt.action attempt) ToolDispatchFailure.DiagnosticCapacityRequired
                | Some evidence -> exhaust limits clock dispatcher attempt evidence None
            | Ok state -> Ok(ToolDispatchResult.Dispatched state)

    let execute
        limits
        clock
        dispatcher
        binding
        actionId
        (cancellation: CancellationToken)
        : Task<Result<_, ToolDispatchError>> =
        task {
            let policy = binding |> ToolBinding.contract |> ToolContract.policy

            match diagnosticCapacity limits policy with
            | None -> return error actionId ToolDispatchFailure.DiagnosticCapacityRequired
            | Some _ ->
                match openAction limits dispatcher binding actionId with
                | Error failure -> return Error failure
                | Ok action ->
                    let adapter = ToolBinding.adapter binding
                    let input = CommittedToolAction.input action

                    let conflicts, preparation =
                        try
                            effectiveConflicts policy adapter input, ToolAdapter.prepare input adapter
                        with failure ->
                            ToolPolicy.conflicts policy,
                            Error(
                                diagnosticContent limits policy failure.Message
                                |> Option.defaultWith (fun () -> invalidOp "tool diagnostic capacity disappeared")
                            )

                    let authorizedAt = clock ()
                    let spec = attemptSpec authorizedAt policy conflicts

                    match AuthorityGate.authorizeAction limits dispatcher actionId spec with
                    | Error failure -> return error actionId (ToolDispatchFailure.Authority failure)
                    | Ok record when ActionAttemptRecord.disposition record = ActionAttemptDisposition.Existing ->
                        match openState limits dispatcher actionId with
                        | Error failure -> return Error failure
                        | Ok state -> return Ok(ToolDispatchResult.RecoveryRequired state)
                    | Ok record ->
                        let attempt = ActionAttemptRecord.attempt record

                        match preparation with
                        | Error refusal ->
                            return
                                finishInitial
                                    limits
                                    clock
                                    dispatcher
                                    policy
                                    attempt
                                    false
                                    (ToolInvocation.Refused(refusal, Some ResourceUsage.zero))
                        | Ok prepared ->
                            match Dispatcher.beginSend dispatcher (ActionAttempt.authorization attempt) with
                            | Error failure -> return error actionId (ToolDispatchFailure.Dispatcher failure)
                            | Ok sendLease ->
                                let! invocation =
                                    task {
                                        use _sendLease = sendLease

                                        use attemptCancellation =
                                            CancellationTokenSource.CreateLinkedTokenSource cancellation

                                        let timeout =
                                            policy
                                            |> ToolPolicy.resources
                                            |> ActionResourceLimits.maximumAttemptMilliseconds
                                            |> float
                                            |> TimeSpan.FromMilliseconds

                                        attemptCancellation.CancelAfter timeout

                                        try
                                            let pending =
                                                prepared
                                                    (ToolInvocationRequest.create attempt)
                                                    attemptCancellation.Token

                                            return! pending.WaitAsync(attemptCancellation.Token)
                                        with failure ->
                                            let message =
                                                if
                                                    Diagnostics.isAttemptTimeout cancellation attemptCancellation.Token
                                                then
                                                    "tool invocation exceeded its time limit"
                                                else
                                                    failure.Message

                                            return
                                                ToolInvocation.Uncertain(
                                                    diagnosticContent limits policy message
                                                    |> Option.defaultWith (fun () ->
                                                        invalidOp "tool diagnostic capacity disappeared"),
                                                    None
                                                )
                                    }

                                return finishInitial limits clock dispatcher policy attempt true invocation
        }

    let private recoveryEvidence limits policy fallback =
        function
        | Some evidence -> Some evidence
        | None -> diagnosticContent limits policy fallback

    let private ensureInvocationObservation limits clock dispatcher policy conflicts state =
        match ActionState.latestAttempt state with
        | None -> error (ActionState.action state) ToolDispatchFailure.MissingAttempt
        | Some attempt when not (samePolicy attempt policy conflicts) ->
            error (ActionState.action state) ToolDispatchFailure.BindingChanged
        | Some _ when Option.isSome (ActionState.invocation state) -> Ok state
        | Some attempt ->
            let evidence =
                diagnosticContent limits policy "authorized tool attempt recovered without an observation"
                |> Option.defaultWith (fun () -> invalidOp "tool diagnostic capacity disappeared")

            let uncertain, usage = ToolInvocation.Uncertain(evidence, None) |> observation

            match
                Operations.recordInvocation limits (Dispatcher.agent dispatcher) attempt uncertain usage (clock ())
            with
            | Error failure -> operationError failure
            | Ok _ -> openState limits dispatcher (ActionState.action state)

    let recover
        limits
        clock
        dispatcher
        binding
        actionId
        (cancellation: CancellationToken)
        : Task<Result<_, ToolDispatchError>> =
        task {
            let policy = binding |> ToolBinding.contract |> ToolContract.policy

            match diagnosticCapacity limits policy with
            | None -> return error actionId ToolDispatchFailure.DiagnosticCapacityRequired
            | Some _ ->
                match openAction limits dispatcher binding actionId with
                | Error failure -> return Error failure
                | Ok action ->
                    let adapter = ToolBinding.adapter binding

                    let conflicts =
                        try
                            Ok(effectiveConflicts policy adapter (CommittedToolAction.input action))
                        with _ ->
                            Error()

                    match conflicts with
                    | Error() -> return error actionId ToolDispatchFailure.BindingChanged
                    | Ok conflicts ->
                        match
                            openState limits dispatcher actionId
                            |> Result.bind (ensureInvocationObservation limits clock dispatcher policy conflicts)
                        with
                        | Error failure -> return Error failure
                        | Ok current when ActionState.recoveryExhausted current ->
                            return Ok(ToolDispatchResult.RecoveryExhausted current)
                        | Ok current when ActionState.settlement current <> Some EffectSettlement.MayStillRun ->
                            return Ok(ToolDispatchResult.Reconciled current)
                        | Ok current ->
                            match ActionState.latestAttempt current with
                            | None -> return error actionId ToolDispatchFailure.MissingAttempt
                            | Some latest when not (samePolicy latest policy conflicts) ->
                                return error actionId ToolDispatchFailure.BindingChanged
                            | Some latest ->
                                let maximum =
                                    policy |> ToolPolicy.limits |> ActionAttemptLimits.maximumRecoveryAttempts

                                let completedRecoveries = ActionAttempt.number latest - 1L

                                if completedRecoveries >= maximum then
                                    let evidence =
                                        diagnosticContent limits policy "automatic recovery limit reached"
                                        |> Option.defaultWith (fun () ->
                                            invalidOp "tool diagnostic capacity disappeared")

                                    return exhaust limits clock dispatcher latest evidence None
                                else
                                    let authorizedAt = clock ()
                                    let spec = attemptSpec authorizedAt policy conflicts

                                    match AuthorityGate.authorizeRecovery limits dispatcher actionId spec with
                                    | Error failure -> return error actionId (ToolDispatchFailure.Authority failure)
                                    | Ok record ->
                                        let attempt = ActionAttemptRecord.attempt record

                                        match Dispatcher.beginSend dispatcher (ActionAttempt.authorization attempt) with
                                        | Error failure ->
                                            return error actionId (ToolDispatchFailure.Dispatcher failure)
                                        | Ok sendLease ->
                                            let! reconciliation =
                                                task {
                                                    use _sendLease = sendLease

                                                    use attemptCancellation =
                                                        CancellationTokenSource.CreateLinkedTokenSource cancellation

                                                    let timeout =
                                                        attempt
                                                        |> ActionAttempt.spec
                                                        |> _.resources
                                                        |> ActionResourceLimits.maximumAttemptMilliseconds
                                                        |> float
                                                        |> TimeSpan.FromMilliseconds

                                                    attemptCancellation.CancelAfter timeout

                                                    try
                                                        let pending =
                                                            ToolAdapter.reconcile
                                                                (ToolRecoveryRequest.create
                                                                    attempt
                                                                    (ActionState.runningHandle current))
                                                                attemptCancellation.Token
                                                                adapter

                                                        return! pending.WaitAsync(attemptCancellation.Token)
                                                    with failure ->
                                                        let message =
                                                            if
                                                                Diagnostics.isAttemptTimeout
                                                                    cancellation
                                                                    attemptCancellation.Token
                                                            then
                                                                "tool reconciliation exceeded its time limit"
                                                            else
                                                                failure.Message

                                                        return
                                                            ToolReconciliation.StillUnknown(
                                                                diagnosticContent limits policy message,
                                                                None
                                                            )
                                                }

                                            match reconciliation with
                                            | ToolReconciliation.ProvenStopped(evidence, usage) ->
                                                match
                                                    Operations.recordProvenStoppedWithResources
                                                        limits
                                                        (Dispatcher.agent dispatcher)
                                                        attempt
                                                        evidence
                                                        usage
                                                        (clock ())
                                                with
                                                | Error failure -> return operationError failure
                                                | Ok _ ->
                                                    return
                                                        openState limits dispatcher actionId
                                                        |> Result.map ToolDispatchResult.Reconciled
                                            | ToolReconciliation.StillRunning(evidence, usage)
                                            | ToolReconciliation.StillUnknown(evidence, usage) ->
                                                let recoveryNumber = ActionAttempt.number attempt - 1L

                                                let settlement =
                                                    recoverySettlement
                                                        (match reconciliation with
                                                         | ToolReconciliation.StillUnknown _ -> true
                                                         | _ -> false)
                                                        usage

                                                if recoveryNumber >= maximum then
                                                    let fallback =
                                                        match reconciliation with
                                                        | ToolReconciliation.StillRunning _ ->
                                                            "recovery observed work still running"
                                                        | _ -> "automatic recovery limit reached without settlement"

                                                    match recoveryEvidence limits policy fallback evidence with
                                                    | None ->
                                                        return
                                                            error
                                                                actionId
                                                                ToolDispatchFailure.DiagnosticCapacityRequired
                                                    | Some retained ->
                                                        return
                                                            exhaust
                                                                limits
                                                                clock
                                                                dispatcher
                                                                attempt
                                                                retained
                                                                (Some settlement)
                                                else
                                                    match
                                                        Operations.settleRecoveryAttempt
                                                            limits
                                                            (Dispatcher.agent dispatcher)
                                                            attempt
                                                            settlement
                                                            (clock ())
                                                    with
                                                    | Error failure -> return operationError failure
                                                    | Ok() ->
                                                        return
                                                            openState limits dispatcher actionId
                                                            |> Result.map ToolDispatchResult.RecoveryPending
        }
