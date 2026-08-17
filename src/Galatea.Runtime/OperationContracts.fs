namespace Galatea.Runtime

open System
open Galatea.Core

[<RequireQualifiedAccess>]
type InvocationOutcome =
    | Returned
    | Refused
    | Uncertain

[<RequireQualifiedAccess>]
type EffectSettlement =
    | ProvenStopped
    | MayStillRun

[<RequireQualifiedAccess>]
type InvocationObservationError =
    | InvalidCombination
    | RunningHandleNotAllowed

type InvocationObservation =
    private
        { outcomeValue: InvocationOutcome
          settlementValue: EffectSettlement
          resultValue: StateContent
          runningHandleValue: StateContent option }

module InvocationObservation =

    let tryCreate outcome settlement result runningHandle =
        let legal =
            match outcome, settlement with
            | InvocationOutcome.Returned, EffectSettlement.ProvenStopped
            | InvocationOutcome.Returned, EffectSettlement.MayStillRun
            | InvocationOutcome.Refused, EffectSettlement.ProvenStopped
            | InvocationOutcome.Uncertain, EffectSettlement.MayStillRun -> true
            | _ -> false

        if not legal then
            Error InvocationObservationError.InvalidCombination
        elif
            Option.isSome runningHandle
            && (outcome <> InvocationOutcome.Returned
                || settlement <> EffectSettlement.MayStillRun)
        then
            Error InvocationObservationError.RunningHandleNotAllowed
        else
            Ok
                { outcomeValue = outcome
                  settlementValue = settlement
                  resultValue = result
                  runningHandleValue = runningHandle }

    let outcome observation = observation.outcomeValue
    let settlement observation = observation.settlementValue
    let result observation = observation.resultValue
    let runningHandle observation = observation.runningHandleValue

[<RequireQualifiedAccess>]
type ActionBindingField =
    | Adapter
    | Authority
    | Credential

[<RequireQualifiedAccess>]
type ActionBindingError =
    | Missing of ActionBindingField
    | InvalidText of ActionBindingField
    | TooLarge of ActionBindingField

type ActionBinding =
    private
        { adapterValue: string
          implementationValue: ContentDigest
          authorityValue: string
          credentialValue: string }

module ActionBinding =

    let private validate field value =
        if String.IsNullOrWhiteSpace value then
            Error(ActionBindingError.Missing field)
        else
            match ExactText.tryCreate 256L value with
            | Ok _ -> Ok value
            | Error ContentError.InvalidText -> Error(ActionBindingError.InvalidText field)
            | Error _ -> Error(ActionBindingError.TooLarge field)

    let tryCreate adapter implementation authority credential =
        match
            validate ActionBindingField.Adapter adapter,
            validate ActionBindingField.Authority authority,
            validate ActionBindingField.Credential credential
        with
        | Ok validAdapter, Ok validAuthority, Ok validCredential ->
            Ok
                { adapterValue = validAdapter
                  implementationValue = implementation
                  authorityValue = validAuthority
                  credentialValue = validCredential }
        | Error failure, _, _
        | _, Error failure, _
        | _, _, Error failure -> Error failure

    let adapter binding = binding.adapterValue
    let implementation binding = binding.implementationValue
    let authority binding = binding.authorityValue
    let credential binding = binding.credentialValue

[<RequireQualifiedAccess>]
type RepeatabilityKind =
    | Unsafe
    | Deduplicated
    | ProvenSafe

[<RequireQualifiedAccess>]
type RepeatabilityError =
    | InvalidEvidence
    | EvidenceTooLarge

type Repeatability =
    private
        { kindValue: RepeatabilityKind
          evidenceValue: ExactText option }

module Repeatability =

    let unsafeToRepeat =
        { kindValue = RepeatabilityKind.Unsafe
          evidenceValue = None }

    let private withEvidence kind value =
        match ExactText.tryCreate 4096L value with
        | Error ContentError.InvalidText -> Error RepeatabilityError.InvalidEvidence
        | Error _ -> Error RepeatabilityError.EvidenceTooLarge
        | Ok evidence when String.IsNullOrWhiteSpace(ExactText.value evidence) ->
            Error RepeatabilityError.InvalidEvidence
        | Ok evidence ->
            Ok
                { kindValue = kind
                  evidenceValue = Some evidence }

    let tryDeduplicated value =
        withEvidence RepeatabilityKind.Deduplicated value

    let tryProvenSafe value =
        withEvidence RepeatabilityKind.ProvenSafe value

    let kind repeatability = repeatability.kindValue
    let evidence repeatability = repeatability.evidenceValue

[<RequireQualifiedAccess>]
type ConflictScopeError =
    | InvalidLimit
    | LimitExceeded
    | InvalidKey
    | KeyTooLarge

type ConflictScope =
    private
    | Broad
    | Known of Set<string>

module ConflictScope =

    let broad = ConflictScope.Broad
    let empty = ConflictScope.Known Set.empty

    let tryKnown maximumScopes values =
        if maximumScopes < 0 then
            Error ConflictScopeError.InvalidLimit
        elif List.length values > maximumScopes then
            Error ConflictScopeError.LimitExceeded
        else
            let rec validate collected =
                function
                | [] -> Ok(ConflictScope.Known collected)
                | value :: _ when String.IsNullOrWhiteSpace value -> Error ConflictScopeError.InvalidKey
                | value :: tail ->
                    match ExactText.tryCreate 512L value with
                    | Error ContentError.InvalidText -> Error ConflictScopeError.InvalidKey
                    | Error _ -> Error ConflictScopeError.KeyTooLarge
                    | Ok _ -> validate (Set.add value collected) tail

            validate Set.empty values

    let isBroad =
        function
        | ConflictScope.Broad -> true
        | ConflictScope.Known _ -> false

    let keys =
        function
        | ConflictScope.Broad -> []
        | ConflictScope.Known values -> Set.toList values

    let overlaps left right =
        match left, right with
        | ConflictScope.Known leftKeys, _ when Set.isEmpty leftKeys -> false
        | _, ConflictScope.Known rightKeys when Set.isEmpty rightKeys -> false
        | ConflictScope.Broad, _
        | _, ConflictScope.Broad -> true
        | ConflictScope.Known leftKeys, ConflictScope.Known rightKeys ->
            not (Set.intersect leftKeys rightKeys |> Set.isEmpty)

[<RequireQualifiedAccess>]
type ActionAttemptLimit =
    | ResultBytes
    | RunningHandleBytes
    | Notifications
    | RecoveryAttempts

[<RequireQualifiedAccess>]
type ActionAttemptLimitsError = Invalid of ActionAttemptLimit

type ActionAttemptLimits =
    private
        { maximumResultBytesValue: int64
          maximumRunningHandleBytesValue: int64
          maximumNotificationsValue: int64
          maximumRecoveryAttemptsValue: int64 }

module ActionAttemptLimits =

    let tryCreate maximumResultBytes maximumRunningHandleBytes maximumNotifications maximumRecoveryAttempts =
        if maximumResultBytes < 0L then
            Error(ActionAttemptLimitsError.Invalid ActionAttemptLimit.ResultBytes)
        elif maximumRunningHandleBytes < 0L then
            Error(ActionAttemptLimitsError.Invalid ActionAttemptLimit.RunningHandleBytes)
        elif maximumNotifications < 0L then
            Error(ActionAttemptLimitsError.Invalid ActionAttemptLimit.Notifications)
        elif maximumRecoveryAttempts < 0L then
            Error(ActionAttemptLimitsError.Invalid ActionAttemptLimit.RecoveryAttempts)
        else
            Ok
                { maximumResultBytesValue = maximumResultBytes
                  maximumRunningHandleBytesValue = maximumRunningHandleBytes
                  maximumNotificationsValue = maximumNotifications
                  maximumRecoveryAttemptsValue = maximumRecoveryAttempts }

    let maximumResultBytes limits = limits.maximumResultBytesValue
    let maximumRunningHandleBytes limits = limits.maximumRunningHandleBytesValue
    let maximumNotifications limits = limits.maximumNotificationsValue
    let maximumRecoveryAttempts limits = limits.maximumRecoveryAttemptsValue

[<RequireQualifiedAccess>]
type ActionReservationError =
    | Negative
    | ExceedsTotal

type ActionReservation =
    private
        { totalValue: int64
          resultValue: int64
          recoveryValue: int64 }

module ActionReservation =

    [<Literal>]
    let internal operationRecordOverheadUnits = 1024L

    let tryCreate total result recovery =
        if total < 0L || result < 0L || recovery < 0L then
            Error ActionReservationError.Negative
        elif result > total || recovery > total - result then
            Error ActionReservationError.ExceedsTotal
        else
            Ok
                { totalValue = total
                  resultValue = result
                  recoveryValue = recovery }

    let total reservation = reservation.totalValue
    let result reservation = reservation.resultValue
    let recovery reservation = reservation.recoveryValue

    let internal supports limits notificationRule reservation =
        let checkedAdd left right =
            if left < 0L || right < 0L || left > Int64.MaxValue - right then
                None
            else
                Some(left + right)

        let checkedMultiply left right =
            if left < 0L || right < 0L || (left <> 0L && right > Int64.MaxValue / left) then
                None
            else
                Some(left * right)

        let observationRequired =
            checkedAdd operationRecordOverheadUnits (ActionAttemptLimits.maximumResultBytes limits)

        let resultRequired =
            observationRequired
            |> Option.bind (fun value -> checkedAdd value (ActionAttemptLimits.maximumRunningHandleBytes limits))

        let recoveryRequired =
            if ActionAttemptLimits.maximumRecoveryAttempts limits = 0L then
                Some 0L
            else
                observationRequired

        let notificationRequired =
            match notificationRule, observationRequired with
            | None, _ -> Some 0L
            | Some _, Some perNotification ->
                checkedMultiply (ActionAttemptLimits.maximumNotifications limits) perNotification
            | Some _, None -> None

        let notificationReserve =
            total reservation - result reservation - recovery reservation

        match resultRequired, recoveryRequired, notificationRequired with
        | Some resultUnits, Some recoveryUnits, Some notificationUnits ->
            result reservation >= resultUnits
            && recovery reservation >= recoveryUnits
            && notificationReserve >= notificationUnits
        | _ -> false

[<RequireQualifiedAccess>]
type ActionEffectKind =
    | ReadOnly
    | Mutating

[<RequireQualifiedAccess>]
type RecoveryRule =
    | ReconcileOnly
    | ReconcileOrRepeat

type ActionAttemptSpec =
    { binding: ActionBinding
      effect: ActionEffectKind
      repeatability: Repeatability
      conflicts: ConflictScope
      recovery: RecoveryRule
      limits: ActionAttemptLimits
      resources: ActionResourceLimits
      reservation: ActionReservation
      notificationRule: StateContent option
      authorizedAt: Instant }

[<RequireQualifiedAccess>]
type ActionAttemptKind =
    | Initial
    | Recovery of targetAttemptNumber: int64

type ActionAttempt =
    private
        { agentValue: Agent
          actionValue: ActionId
          numberValue: int64
          kindValue: ActionAttemptKind
          requestValue: StateContent
          specValue: ActionAttemptSpec
          authorizationValue: DispatchAuthorization }

module ActionAttempt =
    let internal create agent action number kind request spec authorization =
        { agentValue = agent
          actionValue = action
          numberValue = number
          kindValue = kind
          requestValue = request
          specValue = spec
          authorizationValue = authorization }

    let internal agent attempt = attempt.agentValue
    let action attempt = attempt.actionValue
    let number attempt = attempt.numberValue
    let kind attempt = attempt.kindValue
    let request attempt = attempt.requestValue
    let spec attempt = attempt.specValue
    let authorization attempt = attempt.authorizationValue

[<RequireQualifiedAccess>]
type ActionAttemptDisposition =
    | Created
    | Existing

type ActionAttemptRecord = private ActionAttemptRecord of ActionAttempt * ActionAttemptDisposition

module ActionAttemptRecord =
    let internal create attempt disposition =
        ActionAttemptRecord(attempt, disposition)

    let attempt (ActionAttemptRecord(attempt, _)) = attempt
    let disposition (ActionAttemptRecord(_, disposition)) = disposition

[<RequireQualifiedAccess>]
type ActionChangeDisposition =
    | Created
    | Existing

type ActionChangeRecord = private ActionChangeRecord of AgentEvent * ActionChangeDisposition

module ActionChangeRecord =
    let internal create event disposition = ActionChangeRecord(event, disposition)

    let event (ActionChangeRecord(event, _)) = event
    let disposition (ActionChangeRecord(_, disposition)) = disposition

type ActionState =
    private
        { actionValue: ActionId
          invocationValue: InvocationOutcome option
          settlementValue: EffectSettlement option
          runningHandleValue: StateContent option
          notificationCountValue: int64
          recoveryExhaustedValue: bool
          latestAttemptValue: ActionAttempt option }

module ActionState =
    let internal create action invocation settlement runningHandle notificationCount recoveryExhausted latestAttempt =
        { actionValue = action
          invocationValue = invocation
          settlementValue = settlement
          runningHandleValue = runningHandle
          notificationCountValue = notificationCount
          recoveryExhaustedValue = recoveryExhausted
          latestAttemptValue = latestAttempt }

    let action state = state.actionValue
    let invocation state = state.invocationValue
    let settlement state = state.settlementValue
    let runningHandle state = state.runningHandleValue
    let notificationCount state = state.notificationCountValue
    let recoveryExhausted state = state.recoveryExhaustedValue
    let latestAttempt state = state.latestAttemptValue

[<RequireQualifiedAccess>]
type OperationFailure =
    | MissingAction
    | NotToolAction
    | ActionNotDispatchable
    | AttemptExists
    | MissingAttempt
    | AttemptMismatch
    | InvocationAlreadyRecorded
    | InvocationRequired
    | InvalidSettlement
    | NotificationNotConfigured
    | NotificationLimitExhausted
    | RecoveryLimitNotReached
    | RecoveryNotRequired
    | RecoveryLimitReached
    | RecoveryAlreadyExhausted
    | ResultTooLarge
    | RunningHandleTooLarge
    | ConflictingAction of blocker: ActionId
    | CapacityExhausted
    | ResourceExhausted of ResourceKind
    | InvalidContent of ContentValidationError
    | InvalidContentReference of ContentFailure
    | ChangeConflict
    | CorruptStore of message: string
    | StorageFailure of message: string

type OperationError =
    { actionId: ActionId
      reason: OperationFailure }
