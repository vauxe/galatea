module Galatea.Runtime.ReminderTests

open System
open System.Text.Json
open System.Threading
open Expecto
open Galatea.Core
open Galatea.Runtime
open Galatea.Runtime.OperationTests

let private requireOk label =
    function
    | Ok value -> value
    | Error error -> failtestf "%s failed: %A" label error

let private admissionLimits =
    AdmissionLimits.tryCreate contentLimits 16 16 10_000_000L 100_000L
    |> requireOk "admission limits"

let private reminderLimits =
    ReminderLimits.tryCreate admissionLimits 8 1024L |> requireOk "reminder limits"

let private schedulerLimits =
    SchedulerLimits.tryCreate 16 1024L |> requireOk "scheduler limits"

let private workLimits = WorkLimits.tryCreate 16 |> requireOk "work limits"

let private stateLimits =
    StateLimits.tryCreate contentLimits { maxGoals = 8; maxMemoryItems = 8 } 8
    |> requireOk "state limits"

let private statusLimits =
    StatusLimits.tryCreate 8 admissionLimits actionResourceLimits
    |> requireOk "status limits"

let private acquire agent label =
    let owner = DispatcherOwner.tryCreate label |> requireOk "dispatcher owner"

    Dispatcher.acquire agent owner CancellationToken.None
    |> fun work -> work.GetAwaiter().GetResult()
    |> requireOk "dispatcher acquisition"

let private fence dispatcher =
    Dispatcher.fence dispatcher
    |> fun work -> work.GetAwaiter().GetResult()
    |> requireOk "dispatcher fence"

let private authorize dispatcher action at =
    let spec =
        { attemptSpec ConflictScope.broad None with
            authorizedAt = at }

    AuthorityGate.authorizeAction contentLimits dispatcher action spec
    |> requireOk "action authorization"
    |> ActionAttemptRecord.attempt

let private settleWithEvent agent attempt at =
    let observation =
        InvocationObservation.tryCreate
            InvocationOutcome.Returned
            EffectSettlement.ProvenStopped
            (content "reminder command completed")
            None
        |> requireOk "reminder command observation"

    Operations.recordInvocation contentLimits agent attempt observation (Some ResourceUsage.zero) at
    |> requireOk "reminder command settlement"
    |> ActionChangeRecord.event

let private settle agent attempt at =
    settleWithEvent agent attempt at |> ignore

let private claim dispatcher now candidates =
    Scheduler.claim schedulerLimits dispatcher now candidates
    |> requireOk "scheduler claim"
    |> Option.defaultWith (fun () -> failtest "expected reminder scheduler work")

let private firstText event =
    match AgentEvent.content event with
    | AgentContent.Text text :: _ -> ExactText.value text
    | _ -> failtest "reminder event has no metadata text"

let ``reminders coalesce one pending input and survive delivery and cancellation races`` () =
    let agent, actions =
        createToolActionsFor
            [ "create-recurring"
              "cancel-recurring"
              "cancel-again"
              "create-once"
              "cancel-once" ]

    AuthorityGate.setRestriction agent "test-authority" RestrictionDecision.Allowed (digest "c") (Instant 19L)
    |> requireOk "authority restriction"
    |> ignore

    let mutable dispatcher = acquire agent "reminder-1"

    try
        let createAttempt = authorize dispatcher actions[0] (Instant 100L)

        let recurring =
            ReminderSchedule.resolve (Instant 100L) (ReminderScheduleRequest.Elapsed 10L)
            |> requireOk "recurring schedule"

        let creation: ReminderCreation =
            { schedule = recurring
              content = content "stand up"
              createdAt = Instant 100L }

        let created =
            Reminders.create reminderLimits dispatcher createAttempt creation
            |> requireOk "create recurring reminder"

        let reminder = ReminderCreateResult.reminder created

        Expect.equal
            (ReminderCreateResult.disposition created)
            ReminderWriteDisposition.Created
            "the first command creates one reminder"

        let repeatedCreate =
            Reminders.create reminderLimits dispatcher createAttempt creation
            |> requireOk "repeat recurring creation"

        Expect.equal
            (ReminderCreateResult.disposition repeatedCreate)
            ReminderWriteDisposition.Existing
            "the creating action is the idempotency key"

        settle agent createAttempt (Instant 101L)

        let candidates =
            Reminders.refresh reminderLimits dispatcher (Instant 145L)
            |> requireOk "refresh recurring reminder"

        let turn = claim dispatcher (Instant 145L) candidates

        let delivered =
            Reminders.deliver reminderLimits dispatcher turn (Instant 145L)
            |> requireOk "deliver recurring reminder"

        let event =
            ReminderDeliveryResult.event delivered
            |> Option.defaultWith (fun () -> failtest "a due active reminder did not create an event")

        use metadata = JsonDocument.Parse(firstText event)
        let root = metadata.RootElement
        Expect.equal (root.GetProperty("first_sequence").GetInt64()) 1L "the first due sequence is retained"
        Expect.equal (root.GetProperty("last_sequence").GetInt64()) 4L "missed elapsed times coalesce"
        Expect.equal (root.GetProperty("count").GetInt64()) 4L "the coalesced count is exact"
        Expect.equal (AgentEvent.kind event) EventKind.Reminder "delivery becomes an ordinary reminder event"

        fence dispatcher

        let reopened =
            Agent.openExisting (Agent.store agent |> Store.directoryPath)
            |> requireOk "agent reopen"

        dispatcher <- acquire reopened "reminder-2"

        let recoveredTurn = claim dispatcher (Instant 146L) []

        Expect.equal
            (SchedulerClaim.turnNumber recoveredTurn)
            (SchedulerClaim.turnNumber turn)
            "restart recovers the exact delivery turn before rebuilding candidates"

        let repeatedDelivery =
            Reminders.deliver reminderLimits dispatcher recoveredTurn (Instant 146L)
            |> requireOk "recover reminder delivery"

        Expect.equal
            (ReminderDeliveryResult.disposition repeatedDelivery)
            ReminderDeliveryDisposition.Existing
            "delivery retry reopens the same occurrence and event"

        Expect.equal
            (ReminderDeliveryResult.event repeatedDelivery |> Option.map AgentEvent.id)
            (Some(AgentEvent.id event))
            "delivery retry cannot duplicate the input"

        Scheduler.complete dispatcher recoveredTurn (Instant 147L)
        |> requireOk "complete recovered reminder turn"

        Expect.isEmpty
            (Reminders.refresh reminderLimits dispatcher (Instant 200L)
             |> requireOk "refresh behind pending input")
            "one pending reminder input prevents another"

        Expect.isNone
            (Work.nextWakeAt workLimits reopened
             |> requireOk "wake behind pending reminder input")
            "a pending reminder input suppresses its stale due time"

        let waiting =
            Reminders.openReminder reminderLimits reopened (Reminder.id reminder)
            |> requireOk "open recurring reminder"

        Expect.equal (Reminder.nextScheduledAt waiting) (Some(Instant 150L)) "the next resolved occurrence is durable"

        let missed =
            Reminder.missedRange waiting
            |> Option.defaultWith (fun () -> failtest "later due occurrences were not retained")

        Expect.equal (ReminderDueRange.firstSequence missed) 5L "the next undelivered sequence remains visible"
        Expect.equal (ReminderDueRange.lastSequence missed) 10L "the full missed range remains visible"

        let cancellationAttempt = authorize dispatcher actions[1] (Instant 201L)

        let cancelled =
            Reminders.cancel reminderLimits dispatcher cancellationAttempt (Reminder.id reminder) (Instant 201L)
            |> requireOk "cancel recurring reminder"

        Expect.equal
            (ReminderCancellationResult.outcome cancelled)
            ReminderCancellationOutcome.Cancelled
            "cancellation disables undelivered future occurrences"

        let repeatedCancellation =
            Reminders.cancel reminderLimits dispatcher cancellationAttempt (Reminder.id reminder) (Instant 202L)
            |> requireOk "repeat recurring cancellation"

        Expect.equal
            (ReminderCancellationResult.disposition repeatedCancellation)
            ReminderWriteDisposition.Existing
            "a repeated cancellation action reopens its durable result"

        settle reopened cancellationAttempt (Instant 202L)

        let inactiveAttempt = authorize dispatcher actions[2] (Instant 203L)

        let inactive =
            Reminders.cancel reminderLimits dispatcher inactiveAttempt (Reminder.id reminder) (Instant 203L)
            |> requireOk "cancel inactive reminder"

        Expect.equal
            (ReminderCancellationResult.outcome inactive)
            ReminderCancellationOutcome.AlreadyInactive
            "a known inactive reminder is a durable no-op"

        settle reopened inactiveAttempt (Instant 203L)

        let onceAttempt = authorize dispatcher actions[3] (Instant 204L)

        let onceSchedule =
            ReminderSchedule.resolve (Instant 204L) (ReminderScheduleRequest.Absolute(Instant 300L))
            |> requireOk "one-time schedule"

        let once =
            Reminders.create
                reminderLimits
                dispatcher
                onceAttempt
                { schedule = onceSchedule
                  content = content "one time"
                  createdAt = Instant 204L }
            |> requireOk "create one-time reminder"
            |> ReminderCreateResult.reminder

        settle reopened onceAttempt (Instant 204L)

        let onceCandidates =
            Reminders.refresh reminderLimits dispatcher (Instant 300L)
            |> requireOk "refresh one-time reminder"

        let onceTurn = claim dispatcher (Instant 300L) onceCandidates
        let cancelOnceAttempt = authorize dispatcher actions[4] (Instant 301L)

        Reminders.cancel reminderLimits dispatcher cancelOnceAttempt (Reminder.id once) (Instant 301L)
        |> requireOk "cancel selected one-time reminder"
        |> ignore

        settle reopened cancelOnceAttempt (Instant 301L)

        let inactiveDelivery =
            Reminders.deliver reminderLimits dispatcher onceTurn (Instant 302L)
            |> requireOk "settle cancelled selected reminder"

        Expect.equal
            (ReminderDeliveryResult.disposition inactiveDelivery)
            ReminderDeliveryDisposition.Inactive
            "a selected turn cannot resurrect cancellation"

        Expect.isNone
            (ReminderDeliveryResult.event inactiveDelivery)
            "cancellation before admission creates no reminder input"

        Scheduler.complete dispatcher onceTurn (Instant 303L)
        |> requireOk "complete inactive reminder turn"
    finally
        if Dispatcher.status dispatcher <> DispatcherLeaseStatus.Fenced then
            fence dispatcher

let ``a future reminder activates its thread only when due`` () =
    let agent, actions = createToolActionsFor [ "create-future" ]

    AuthorityGate.setRestriction agent "test-authority" RestrictionDecision.Allowed (digest "f") (Instant 99L)
    |> requireOk "authority restriction"
    |> ignore

    let dispatcher = acquire agent "reminder-status"

    try
        let attempt = authorize dispatcher actions[0] (Instant 100L)

        let schedule =
            ReminderSchedule.resolve (Instant 100L) (ReminderScheduleRequest.Absolute(Instant 110L))
            |> requireOk "future schedule"

        Reminders.create
            reminderLimits
            dispatcher
            attempt
            { schedule = schedule
              content = content "much later"
              createdAt = Instant 100L }
        |> requireOk "future reminder"
        |> ignore

        let settlementEvent = settleWithEvent agent attempt (Instant 101L)
        acceptWithoutActions dispatcher settlementEvent (Instant 102L)

        Expect.equal
            (Work.nextWakeAt workLimits agent |> requireOk "future reminder wake")
            (Some(Instant 110L))
            "an active future reminder remains a real wake source"

        let beforeDue =
            Status.read statusLimits stateLimits (Instant 105L) agent
            |> requireOk "status before reminder due"
            |> StatusSnapshot.activeThreads

        let whenDue =
            Status.read statusLimits stateLimits (Instant 110L) agent
            |> requireOk "status when reminder is due"
            |> StatusSnapshot.activeThreads

        Expect.equal (StatusPage.total beforeDue) 0L "a scheduled future reminder consumes no active-thread capacity"

        Expect.equal (StatusPage.total whenDue) 1L "the scheduled thread becomes active at the due instant"
    finally
        fence dispatcher

let tests =
    testList
        "Galatea.Runtime.ReminderTests"
        [ testList
              "integration"
              [ testCase
                    "reminders coalesce one pending input and survive delivery and cancellation races"
                    ``reminders coalesce one pending input and survive delivery and cancellation races``
                testCase
                    "a future reminder activates its thread only when due"
                    ``a future reminder activates its thread only when due`` ] ]
