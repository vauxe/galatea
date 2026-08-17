namespace Galatea.Runtime

open System.Threading
open System.Threading.Tasks
open Galatea.Core

type ReplyDelivery =
    private
        { idValue: ActionId
          threadValue: ThreadId
          sequenceValue: HistoryPosition
          destinationValue: EventSource
          contentValue: StateContent }

module ReplyDelivery =

    let internal create id thread sequence destination content =
        { idValue = id
          threadValue = thread
          sequenceValue = sequence
          destinationValue = destination
          contentValue = content }

    let id delivery = delivery.idValue
    let thread delivery = delivery.threadValue
    let sequence delivery = delivery.sequenceValue
    let destination delivery = delivery.destinationValue
    let content delivery = delivery.contentValue

[<RequireQualifiedAccess>]
type OutputPolicyError =
    | ResultCapacityRequired
    | RunningHandleNotAllowed
    | NotificationsNotAllowed
    | RecoveryNotAllowed
    | InsufficientReservation

type OutputPolicy =
    private
        { bindingValue: ActionBinding
          limitsValue: ActionAttemptLimits
          resourcesValue: ActionResourceLimits
          reservationValue: ActionReservation }

module OutputPolicy =

    let tryCreate binding limits resources reservation =
        if ActionAttemptLimits.maximumResultBytes limits <= 0L then
            Error OutputPolicyError.ResultCapacityRequired
        elif ActionAttemptLimits.maximumRunningHandleBytes limits <> 0L then
            Error OutputPolicyError.RunningHandleNotAllowed
        elif ActionAttemptLimits.maximumNotifications limits <> 0L then
            Error OutputPolicyError.NotificationsNotAllowed
        elif ActionAttemptLimits.maximumRecoveryAttempts limits <> 0L then
            Error OutputPolicyError.RecoveryNotAllowed
        elif not (ActionReservation.supports limits None reservation) then
            Error OutputPolicyError.InsufficientReservation
        else
            Ok
                { bindingValue = binding
                  limitsValue = limits
                  resourcesValue = resources
                  reservationValue = reservation }

    let binding policy = policy.bindingValue
    let limits policy = policy.limitsValue
    let resources policy = policy.resourcesValue
    let reservation policy = policy.reservationValue

    let internal attemptSpec authorizedAt policy =
        { binding = policy.bindingValue
          effect = ActionEffectKind.Mutating
          repeatability = Repeatability.unsafeToRepeat
          conflicts = ConflictScope.empty
          recovery = RecoveryRule.ReconcileOnly
          limits = policy.limitsValue
          resources = policy.resourcesValue
          reservation = policy.reservationValue
          notificationRule = None
          authorizedAt = authorizedAt }

type OutputRequest =
    private
        { attemptValue: ActionAttempt
          deliveryValue: ReplyDelivery }

module OutputRequest =

    let internal create attempt delivery =
        { attemptValue = attempt
          deliveryValue = delivery }

    let attempt request = request.attemptValue
    let delivery request = request.deliveryValue

type OutputAdapter =
    private
        { policyValue: OutputPolicy
          deliverValue: OutputRequest -> CancellationToken -> Task }

module OutputAdapter =

    let create policy deliver =
        { policyValue = policy
          deliverValue = deliver }

    let policy adapter = adapter.policyValue

    let internal deliver request cancellation adapter =
        adapter.deliverValue request cancellation

[<RequireQualifiedAccess>]
type ReplyDispatch =
    | NoReply
    | Delivered of ActionId
    | Unsent of ActionId
    | Uncertain of ActionId
