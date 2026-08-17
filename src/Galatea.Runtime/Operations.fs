namespace Galatea.Runtime

module Operations =
    let openToolAction = ActionAttempts.openToolAction
    let openWorkingDirectory = ActionAttempts.openWorkingDirectory

    let internal authorizeInitialInTransaction =
        ActionAttempts.authorizeInitialInTransaction

    let openState = ActionStateStore.openState

    let internal authorizeRecoveryInTransaction =
        ActionStateStore.authorizeRecoveryInTransaction

    let recordInvocation = ActionChanges.recordInvocation
    let internal recordUnsentInvocation = ActionChanges.recordUnsentInvocation
    let internal recordSilentInvocation = ActionChanges.recordSilentInvocation
    let recordNotification = ActionChanges.recordNotification
    let recordRecoveryExhausted = ActionChanges.recordRecoveryExhausted

    let internal recordRecoveryExhaustedWithResources =
        ActionChanges.recordRecoveryExhaustedWithResources

    let recordProvenStopped = ActionChanges.recordProvenStopped

    let internal recordProvenStoppedWithResources =
        ActionChanges.recordProvenStoppedWithResources

    let internal settleRecoveryAttempt = ActionChanges.settleRecoveryAttempt
