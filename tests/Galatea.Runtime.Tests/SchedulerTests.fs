module Galatea.Runtime.SchedulerTests

open System
open System.IO
open System.Threading
open Expecto
open FsCheck
open Galatea.Core
open Galatea.Runtime
open Galatea.TestSupport
open Microsoft.Data.Sqlite

let private requireOk label =
    function
    | Ok value -> value
    | Error error -> failtestf "%s failed: %A" label error

let private contentLimits: ContentLimits =
    { maxParts = 8
      maxInlineUtf8Bytes = 16_384L
      maxReferencedBytes = 1024L * 1024L
      maxPreviewUtf8Bytes = 1024L }

let private limits =
    SchedulerLimits.tryCreate 16 1024L |> requireOk "scheduler limits"

let private workLimits = WorkLimits.tryCreate 16 |> requireOk "work limits"

let private admissionLimits =
    AdmissionLimits.tryCreate contentLimits 16 16 10_000_000L 100_000L
    |> requireOk "admission limits"

let private reminderLimits =
    ReminderLimits.tryCreate admissionLimits 8 1024L |> requireOk "reminder limits"

let private exact value =
    ExactText.tryCreate contentLimits.maxInlineUtf8Bytes value
    |> requireOk "exact text"

let private nonBlank value =
    exact value |> NonBlankText.tryCreate |> requireOk "non-blank text"

let private freshDirectory () =
    Path.Combine(Path.GetTempPath(), "galatea-scheduler-test-" + Guid.NewGuid().ToString("N"))

let private createAgent () =
    let directory = freshDirectory ()

    let creation: AgentCreation =
        { seed = exact "Be exact."
          seedSource = nonBlank "/agent/seed.md"
          defaultWorkingDirectory = nonBlank "/workspace"
          createdAt = Instant 1_725_000_000_000L
          contentLimits = contentLimits }

    directory, Agent.create directory creation |> requireOk "agent creation"

let private candidate kind identity position version dueAt =
    SchedulerCandidate.tryCreate kind identity position version dueAt
    |> requireOk "scheduler candidate"

let private key value =
    SchedulerCandidate.kind value, SchedulerCandidate.identity value

let private acquireDispatcher agent label =
    let owner = DispatcherOwner.tryCreate label |> requireOk "dispatcher owner"

    Dispatcher.acquire agent owner CancellationToken.None
    |> fun work -> work.GetAwaiter().GetResult()
    |> requireOk "dispatcher acquisition"

let private fenceDispatcher dispatcher =
    Dispatcher.fence dispatcher
    |> fun work -> work.GetAwaiter().GetResult()
    |> requireOk "dispatcher fence"

let private claim dispatcher now candidates =
    Scheduler.claim limits dispatcher now candidates
    |> requireOk "scheduler claim"
    |> Option.defaultWith (fun () -> failtest "expected one scheduler claim")

let private openReadOnly agent =
    let builder = SqliteConnectionStringBuilder()
    builder.DataSource <- Store.databasePath (Agent.store agent)
    builder.Mode <- SqliteOpenMode.ReadOnly
    builder.Pooling <- false
    let connection = new SqliteConnection(builder.ToString())
    connection.Open()
    connection

let private scalarInt64 agent sql =
    use connection = openReadOnly agent
    use command = connection.CreateCommand()
    command.CommandText <- sql
    command.ExecuteScalar() |> Convert.ToInt64

let ``category and item cursors cannot starve stable eligible work``
    (PositiveInt eventSeed)
    (PositiveInt actionSeed)
    (PositiveInt reminderSeed)
    (PositiveInt recoverySeed)
    =
    let counts =
        [ eventSeed % 5 + 1
          actionSeed % 5 + 1
          reminderSeed % 5 + 1
          recoverySeed % 5 + 1 ]

    let candidates =
        (ScheduledWorkKind.all, counts)
        ||> List.map2 (fun kind count ->
            List.init count (fun index ->
                candidate
                    kind
                    (ScheduledWorkKind.text kind
                     + "-"
                     + index.ToString(Globalization.CultureInfo.InvariantCulture))
                    (int64 index + 1L)
                    0L
                    None))
        |> List.concat

    let rec select cursor remaining selected =
        if remaining = 0 then
            selected
        else
            match SchedulerSelection.choose cursor candidates with
            | None -> failtest "stable eligible work unexpectedly disappeared"
            | Some(chosen, next) -> select next (remaining - 1) (Set.add (key chosen) selected)

    let observed = select SchedulerSelection.initial (4 * List.max counts) Set.empty

    let expected = candidates |> List.map key |> Set.ofList

    let sticky = candidate ScheduledWorkKind.Event "sticky" 1L 0L None

    let first, afterFirst =
        SchedulerSelection.choose SchedulerSelection.initial [ sticky ]
        |> Option.defaultWith (fun () -> failtest "the first finite sweep is empty")

    let newcomer = candidate ScheduledWorkKind.Event "newcomer" 2L 0L None

    let second, afterSecond =
        SchedulerSelection.choose afterFirst [ sticky; newcomer ]
        |> Option.defaultWith (fun () -> failtest "the next finite sweep is empty")

    let third, _ =
        SchedulerSelection.choose afterSecond [ sticky; newcomer ]
        |> Option.defaultWith (fun () -> failtest "the finite sweep lost appended work")

    Set.isSubset expected observed
    && key first = key sticky
    && key second = key sticky
    && key third = key newcomer

let ``scheduler persists one fair turn with blockers due time and restart`` () =
    let directory, agent = createAgent ()

    let event version =
        candidate ScheduledWorkKind.Event "event-1" 1L version None

    let secondEvent = candidate ScheduledWorkKind.Event "event-2" 2L 0L None
    let action = candidate ScheduledWorkKind.Action "action-1" 1L 0L None

    let reminder =
        candidate ScheduledWorkKind.Reminder "reminder-1" 1L 0L (Some(Instant 200L))

    let recovery = candidate ScheduledWorkKind.Recovery "recovery-1" 1L 0L None
    let initial = [ event 0L; secondEvent; action; reminder; recovery ]
    let mutable dispatcher = acquireDispatcher agent "scheduler-1"

    try
        let first = claim dispatcher (Instant 100L) initial

        Expect.equal (key (SchedulerClaim.candidate first)) (key (event 0L)) "the initial ring starts at event work"

        let reopenedFirst = claim dispatcher (Instant 100L) initial

        Expect.equal
            (SchedulerClaim.turnNumber reopenedFirst)
            (SchedulerClaim.turnNumber first)
            "a second claim reopens the same bounded turn"

        Expect.equal
            (SchedulerClaim.disposition reopenedFirst)
            SchedulerClaimDisposition.Existing
            "an open turn is recovered rather than duplicated"

        let blocker =
            SchedulerBlocker.tryCreate limits "waiting for a changed event view" None
            |> requireOk "scheduler blocker"

        Scheduler.block dispatcher first (Instant 101L) blocker
        |> requireOk "record scheduler blocker"

        fenceDispatcher dispatcher
        let reopened = Agent.openExisting directory |> requireOk "agent reopen"
        dispatcher <- acquireDispatcher reopened "scheduler-2"
        let actionTurn = claim dispatcher (Instant 102L) initial

        Expect.equal (key (SchedulerClaim.candidate actionTurn)) (key action) "restart preserves the next work category"

        Scheduler.complete dispatcher actionTurn (Instant 103L)
        |> requireOk "complete action turn"

        let afterAction = [ event 0L; secondEvent; reminder; recovery ]
        let recoveryTurn = claim dispatcher (Instant 104L) afterAction

        Expect.equal
            (key (SchedulerClaim.candidate recoveryTurn))
            (key recovery)
            "a future reminder does not hide due recovery"

        Scheduler.complete dispatcher recoveryTurn (Instant 105L)
        |> requireOk "complete recovery turn"

        let eventTurn = claim dispatcher (Instant 106L) [ event 0L; secondEvent; reminder ]

        Expect.equal
            (key (SchedulerClaim.candidate eventTurn))
            (key secondEvent)
            "a blocked item does not stop the next item in its category"

        Scheduler.complete dispatcher eventTurn (Instant 107L)
        |> requireOk "complete second event turn"

        Expect.isNone
            (Scheduler.claim limits dispatcher (Instant 150L) [ event 0L; reminder ]
             |> requireOk "idle scheduler poll")
            "blocked and future work do not create a turn"

        let changedEventTurn = claim dispatcher (Instant 150L) [ event 1L; reminder ]

        Expect.equal
            (key (SchedulerClaim.candidate changedEventTurn))
            (key (event 1L))
            "a changed work version replaces its obsolete blocker"

        Scheduler.complete dispatcher changedEventTurn (Instant 151L)
        |> requireOk "complete changed event turn"

        Expect.isNone
            (Scheduler.claim limits dispatcher (Instant 199L) [ reminder ]
             |> requireOk "pre-due scheduler poll")
            "due time is inclusive and does not fire early"

        let reminderTurn = claim dispatcher (Instant 200L) [ reminder ]
        fenceDispatcher dispatcher

        let restartedAgain = Agent.openExisting directory |> requireOk "second agent reopen"

        dispatcher <- acquireDispatcher restartedAgain "scheduler-3"
        let recoveredReminderTurn = claim dispatcher (Instant 201L) []

        Expect.equal
            (SchedulerClaim.turnNumber recoveredReminderTurn)
            (SchedulerClaim.turnNumber reminderTurn)
            "restart recovers a selected turn even before candidates are rebuilt"

        Scheduler.complete dispatcher recoveredReminderTurn (Instant 202L)
        |> requireOk "complete recovered reminder turn"

        Expect.isNone
            (Scheduler.claim limits dispatcher (Instant 203L) []
             |> requireOk "drained scheduler poll")
            "no durable work means no invented turn"

        Expect.equal
            (scalarInt64 restartedAgain "SELECT COUNT(*) FROM scheduler_turns WHERE status = 'blocked';")
            0L
            "a blocker disappears after that work version advances"

        Expect.equal
            (scalarInt64 restartedAgain "SELECT COUNT(*) FROM scheduler_turns WHERE status = 'selected';")
            0L
            "the completed sequence leaves no open scheduler turn"
    finally
        if Dispatcher.status dispatcher <> DispatcherLeaseStatus.Fenced then
            fenceDispatcher dispatcher

let ``a retry wake disappears when its work source disappears`` () =
    let _, agent = createAgent ()
    let dispatcher = acquireDispatcher agent "stale-retry"

    try
        let vanished =
            candidate ScheduledWorkKind.Action ("action_" + String.replicate 64 "a") 1L 0L None

        let selected = claim dispatcher (Instant 100L) [ vanished ]

        let blocker =
            SchedulerBlocker.tryCreate limits "wait for vanished work" (Some(Instant 200L))
            |> requireOk "retry blocker"

        Scheduler.block dispatcher selected (Instant 101L) blocker
        |> requireOk "block vanished work"

        Expect.isNone
            (Work.nextWakeAt workLimits agent |> requireOk "next wake after source removal")
            "a durable blocker cannot wake the host after its source disappears"

        Expect.isEmpty
            (Work.candidates workLimits reminderLimits dispatcher (Instant 102L)
             |> requireOk "work collection after source removal")
            "removed work cannot be selected"

        Expect.equal
            (scalarInt64 agent "SELECT COUNT(*) FROM scheduler_turns;")
            0L
            "the next poll discards the vanished work blocker"
    finally
        fenceDispatcher dispatcher

let ``closed scheduler turns are bounded by the live candidate set`` () =
    let _, agent = createAgent ()
    let dispatcher = acquireDispatcher agent "bounded-turns"

    try
        for index in 1L .. 64L do
            let work =
                candidate
                    ScheduledWorkKind.Event
                    ("event-" + index.ToString(Globalization.CultureInfo.InvariantCulture))
                    index
                    0L
                    None

            let selected = claim dispatcher (Instant(100L + index)) [ work ]

            Scheduler.complete dispatcher selected (Instant(200L + index))
            |> requireOk "complete scheduler turn"

        Expect.isNone
            (Scheduler.claim limits dispatcher (Instant 300L) []
             |> requireOk "empty scheduler poll")
            "an empty live set has no work"

        Expect.equal
            (scalarInt64 agent "SELECT COUNT(*) FROM scheduler_turns;")
            0L
            "the empty live set leaves no scheduler turn records"
    finally
        fenceDispatcher dispatcher

let tests =
    testList
        "Galatea.Runtime.SchedulerTests"
        [ testList
              "unit"
              [ testPropertyWithConfig
                    fsConfig
                    "category and item cursors cannot starve stable eligible work"
                    ``category and item cursors cannot starve stable eligible work`` ]
          testList
              "integration"
              [ testCase
                    "scheduler persists one fair turn with blockers due time and restart"
                    ``scheduler persists one fair turn with blockers due time and restart``
                testCase
                    "a retry wake disappears when its work source disappears"
                    ``a retry wake disappears when its work source disappears``
                testCase
                    "closed scheduler turns are bounded by the live candidate set"
                    ``closed scheduler turns are bounded by the live candidate set`` ] ]
