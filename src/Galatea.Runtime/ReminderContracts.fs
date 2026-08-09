namespace Galatea.Runtime

open Galatea.Core

[<RequireQualifiedAccess>]
type ReminderLimit =
    | ActiveReminders
    | DeliveryMetadataBytes
    | DeliveryContent

[<RequireQualifiedAccess>]
type ReminderLimitsError = Invalid of ReminderLimit

type ReminderLimits =
    private
        { admissionValue: AdmissionLimits
          payloadContentValue: ContentLimits
          maximumActiveValue: int
          metadataBytesValue: int64 }

module ReminderLimits =

    let tryCreate admission maximumActive metadataBytes =
        let content = AdmissionLimits.content admission

        if maximumActive < 0 || maximumActive >= System.Int32.MaxValue then
            Error(ReminderLimitsError.Invalid ReminderLimit.ActiveReminders)
        elif metadataBytes <= 0L then
            Error(ReminderLimitsError.Invalid ReminderLimit.DeliveryMetadataBytes)
        elif content.maxParts < 2 || content.maxInlineUtf8Bytes <= metadataBytes then
            Error(ReminderLimitsError.Invalid ReminderLimit.DeliveryContent)
        else
            Ok
                { admissionValue = admission
                  payloadContentValue =
                    { content with
                        maxParts = content.maxParts - 1
                        maxInlineUtf8Bytes = content.maxInlineUtf8Bytes - metadataBytes }
                  maximumActiveValue = maximumActive
                  metadataBytesValue = metadataBytes }

    let internal admission limits = limits.admissionValue

    let content limits =
        AdmissionLimits.content limits.admissionValue

    let payloadContent limits = limits.payloadContentValue
    let internal maximumActive limits = limits.maximumActiveValue
    let internal metadataBytes limits = limits.metadataBytesValue

[<RequireQualifiedAccess>]
type ReminderStatus =
    | Active
    | Completed
    | Cancelled

type Reminder =
    private
        { idValue: ReminderId
          positionValue: int64
          threadValue: ThreadId
          creatingActionValue: ActionId
          revisionValue: int64
          contentValue: StateContent
          scheduleValue: ReminderSchedule
          statusValue: ReminderStatus
          nextSequenceValue: int64 option
          nextScheduledAtValue: Instant option
          missedRangeValue: ReminderDueRange option
          pendingInputValue: bool
          createdAtValue: Instant
          cancelledAtValue: Instant option }

module Reminder =

    let internal create
        id
        position
        thread
        creatingAction
        revision
        content
        schedule
        status
        nextSequence
        nextScheduledAt
        missedRange
        pendingInput
        createdAt
        cancelledAt
        =
        { idValue = id
          positionValue = position
          threadValue = thread
          creatingActionValue = creatingAction
          revisionValue = revision
          contentValue = content
          scheduleValue = schedule
          statusValue = status
          nextSequenceValue = nextSequence
          nextScheduledAtValue = nextScheduledAt
          missedRangeValue = missedRange
          pendingInputValue = pendingInput
          createdAtValue = createdAt
          cancelledAtValue = cancelledAt }

    let id reminder = reminder.idValue
    let position reminder = reminder.positionValue
    let thread reminder = reminder.threadValue
    let creatingAction reminder = reminder.creatingActionValue
    let revision reminder = reminder.revisionValue
    let content reminder = reminder.contentValue
    let schedule reminder = reminder.scheduleValue
    let status reminder = reminder.statusValue
    let nextSequence reminder = reminder.nextSequenceValue
    let nextScheduledAt reminder = reminder.nextScheduledAtValue
    let missedRange reminder = reminder.missedRangeValue
    let hasPendingInput reminder = reminder.pendingInputValue
    let createdAt reminder = reminder.createdAtValue
    let cancelledAt reminder = reminder.cancelledAtValue

type ReminderCreation =
    { schedule: ReminderSchedule
      content: StateContent
      createdAt: Instant }

[<RequireQualifiedAccess>]
type ReminderWriteDisposition =
    | Created
    | Existing

type ReminderCreateResult =
    private
        { reminderValue: Reminder
          dispositionValue: ReminderWriteDisposition }

module ReminderCreateResult =
    let internal create reminder disposition =
        { reminderValue = reminder
          dispositionValue = disposition }

    let reminder result = result.reminderValue
    let disposition result = result.dispositionValue

[<RequireQualifiedAccess>]
type ReminderCancellationOutcome =
    | Cancelled
    | AlreadyInactive

type ReminderCancellationResult =
    private
        { reminderValue: Reminder
          outcomeValue: ReminderCancellationOutcome
          dispositionValue: ReminderWriteDisposition }

module ReminderCancellationResult =
    let internal create reminder outcome disposition =
        { reminderValue = reminder
          outcomeValue = outcome
          dispositionValue = disposition }

    let reminder result = result.reminderValue
    let outcome result = result.outcomeValue
    let disposition result = result.dispositionValue

[<RequireQualifiedAccess>]
type ReminderCommandKind =
    | Create
    | Cancel

[<RequireQualifiedAccess>]
type ReminderCommandOutcome =
    | Created
    | Cancelled
    | AlreadyInactive

type ReminderCommandResult =
    private
        { actionValue: ActionId
          reminderValue: ReminderId
          kindValue: ReminderCommandKind
          outcomeValue: ReminderCommandOutcome
          recordedAtValue: Instant }

module ReminderCommandResult =
    let internal create action reminder kind outcome recordedAt =
        { actionValue = action
          reminderValue = reminder
          kindValue = kind
          outcomeValue = outcome
          recordedAtValue = recordedAt }

    let action result = result.actionValue
    let reminder result = result.reminderValue
    let kind result = result.kindValue
    let outcome result = result.outcomeValue
    let recordedAt result = result.recordedAtValue

[<RequireQualifiedAccess>]
type ReminderDeliveryDisposition =
    | Created
    | Existing
    | Inactive

type ReminderDeliveryResult =
    private
        { reminderValue: ReminderId
          rangeValue: ReminderDueRange option
          eventValue: AgentEvent option
          dispositionValue: ReminderDeliveryDisposition }

module ReminderDeliveryResult =
    let internal create reminder range event disposition =
        { reminderValue = reminder
          rangeValue = range
          eventValue = event
          dispositionValue = disposition }

    let reminder result = result.reminderValue
    let range result = result.rangeValue
    let event result = result.eventValue
    let disposition result = result.dispositionValue

[<RequireQualifiedAccess>]
type ReminderFailure =
    | MissingContent
    | InvalidContent of ContentValidationError
    | InvalidContentReference of ContentFailure
    | AttemptMismatch
    | ActionNotAuthorized
    | CommandConflict
    | MissingReminder
    | ActiveLimitExhausted
    | StorageCapacityExhausted
    | PositionExhausted
    | RevisionExhausted
    | PendingOccurrence
    | SchedulerTurnMismatch
    | StaleSchedulerTurn
    | MetadataCapacityExceeded
    | ScheduleResolution of ReminderOccurrenceResolutionError
    | Admission of AdmissionFailure
    | Dispatcher of DispatcherFailure
    | CorruptStore of message: string
    | StorageFailure of message: string

type ReminderError =
    { actionId: ActionId option
      reminderId: ReminderId option
      schedulerTurn: int64 option
      reason: ReminderFailure }
