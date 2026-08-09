module Galatea.Runtime.FiniteLimitTests

open System
open System.Globalization
open System.IO
open System.Threading
open Expecto
open Galatea.Core
open Galatea.Runtime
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

let private admissionLimits =
    AdmissionLimits.tryCreate contentLimits 16 16 10_000_000L 100_000L
    |> requireOk "admission limits"

let private threadLimits =
    ThreadLimits.tryCreate 4096L 10_000_000L |> requireOk "thread limits"

let private stateLimits =
    StateLimits.tryCreate contentLimits { maxGoals = 8; maxMemoryItems = 8 } 8
    |> requireOk "state limits"

let private exact value =
    ExactText.tryCreate contentLimits.maxInlineUtf8Bytes value
    |> requireOk "exact text"

let private nonBlank value =
    exact value |> NonBlankText.tryCreate |> requireOk "non-blank text"

let private freshDirectory () =
    Path.Combine(Path.GetTempPath(), "galatea-finite-limit-test-" + Guid.NewGuid().ToString("N"))

let private createAgent () =
    let directory = freshDirectory ()

    let creation: AgentCreation =
        { seed = exact "Be exact."
          seedSource = nonBlank "/agent/seed.md"
          defaultWorkingDirectory = nonBlank "/workspace"
          createdAt = Instant 1_725_000_000_000L
          contentLimits = contentLimits }

    Agent.create directory creation |> requireOk "agent creation"

let private openReadWrite agent =
    let builder = SqliteConnectionStringBuilder()
    builder.DataSource <- Store.databasePath (Agent.store agent)
    builder.Mode <- SqliteOpenMode.ReadWrite
    builder.Pooling <- false
    let connection = new SqliteConnection(builder.ToString())
    connection.Open()
    connection

let private appendHistory agent (position: int64) =
    let history =
        HistoryId.derive [ "finite-history"; position.ToString(CultureInfo.InvariantCulture) ]
        |> requireOk "history identity"

    use connection = openReadWrite agent
    use command = connection.CreateCommand()

    command.CommandText <-
        "INSERT INTO history(history_position, history_id, thread_id, revision, recorded_at, source_kind, source_identity, source_adapter, source_channel, source_principal, source_assurance, kind, event_kind, detail_kind, content_id, unavailable_reason, unavailable_reason_utf8_bytes) VALUES (@history_position, @history_id, @thread_id, 0, @recorded_at, 'agent', @agent_id, NULL, NULL, NULL, NULL, 'failure', NULL, 'unavailable', NULL, 'retired', 7);"

    command.Parameters.AddWithValue("@history_position", position) |> ignore

    command.Parameters.AddWithValue("@history_id", HistoryId.toText history)
    |> ignore

    command.Parameters.AddWithValue("@thread_id", agent |> Agent.defaultThread |> ThreadId.toText)
    |> ignore

    command.Parameters.AddWithValue("@recorded_at", position) |> ignore

    command.Parameters.AddWithValue("@agent_id", agent |> Agent.id |> AgentId.toText)
    |> ignore

    command.ExecuteNonQuery() |> ignore

    command.Parameters.Clear()
    command.CommandText <- "UPDATE threads SET history_count = history_count + 1 WHERE thread_id = @thread_id;"

    command.Parameters.AddWithValue("@thread_id", agent |> Agent.defaultThread |> ThreadId.toText)
    |> ignore

    command.ExecuteNonQuery() |> ignore

let private source =
    EventSource.tryCreate "finite" "pending" None |> requireOk "event source"

let private admitPending agent (index: int) =
    let occurrence: EventOccurrence =
        { upstreamIdentity =
            UpstreamIdentity.tryCreate ("pending-" + index.ToString(CultureInfo.InvariantCulture))
            |> requireOk "upstream identity"
          thread = Agent.defaultThread agent
          source = source
          kind = EventKind.Input
          content = [ AgentContent.Text(exact "pending") ]
          admittedAt = Instant(int64 index) }

    Admission.admit admissionLimits agent occurrence
    |> requireOk "event admission"
    |> ignore

let private acquireDispatcher agent =
    let owner =
        DispatcherOwner.tryCreate "finite-limit-test" |> requireOk "dispatcher owner"

    Dispatcher.acquire agent owner CancellationToken.None
    |> fun work -> work.GetAwaiter().GetResult()
    |> requireOk "dispatcher acquisition"

let private fenceDispatcher dispatcher =
    Dispatcher.fence dispatcher
    |> fun work -> work.GetAwaiter().GetResult()
    |> requireOk "dispatcher fence"

let ``sentinel scans reserve one representable item beyond every configured maximum`` () =
    Expect.isError (WorkLimits.tryCreate Int32.MaxValue) "work collection reserves a sentinel candidate"

    Expect.isError (ContextSelectionLimits.tryCreate Int32.MaxValue) "history selection reserves finite storage"

    Expect.isError (RecallLimits.tryCreate Int32.MaxValue 4096L 8) "recall paging reserves a sentinel item"

    Expect.isError (RecallLimits.tryCreate 8 4096L Int32.MaxValue) "recall sources reserve a truncation sentinel"

    Expect.isError
        (ReminderLimits.tryCreate admissionLimits Int32.MaxValue 1024L)
        "reminder recovery reserves a sentinel identity"

    Expect.isError
        (SubagentLimits.tryCreate admissionLimits threadLimits 1 1 1 1 1 60_000L Int32.MaxValue)
        "subagent history recovery reserves a sentinel item"

let ``context selection remains bounded after history exceeds its read window`` () =
    let agent = createAgent ()

    for position in 2L .. 6L do
        appendHistory agent position

    let limits =
        ContextSelectionLimits.tryCreate 2 |> requireOk "context-selection limits"

    let policy =
        SelectionPolicy.tryCreate
            (nonBlank "ordered current-state prefixes")
            [ CandidateKind.Goal; CandidateKind.History; CandidateKind.Memory ]
        |> requireOk "selection policy"

    let pages =
        ContextSelection.read limits stateLimits policy agent (Agent.defaultThread agent)
        |> requireOk "bounded context selection"

    let history =
        pages |> List.find (fun page -> CandidatePage.kind page = CandidateKind.History)

    let positions =
        history
        |> CandidatePage.candidates
        |> List.map (function
            | ContextCandidate.History candidate -> candidate |> HistoryCandidate.position |> HistoryPosition.toInt64
            | other -> failtestf "history page contained %A" other)

    Expect.equal positions [ 5L; 6L ] "the latest bounded history window is selected in record order"

    let remainder =
        history
        |> CandidatePage.remainder
        |> Option.defaultWith (fun () -> failtest "older history was not represented by a remainder")

    Expect.equal (CandidateRemainder.count remainder) 4L "all older history remains explicitly represented"

let ``work collection returns a bounded batch when pending work exceeds its window`` () =
    let agent = createAgent ()

    for index in 1..5 do
        admitPending agent index

    let reminderLimits =
        ReminderLimits.tryCreate admissionLimits 8 4096L |> requireOk "reminder limits"

    let workLimits = WorkLimits.tryCreate 4 |> requireOk "work limits"

    let schedulerLimits =
        SchedulerLimits.tryCreate 4 1024L |> requireOk "scheduler limits"

    let dispatcher = acquireDispatcher agent

    try
        let observed =
            [ for step in 1L .. 5L do
                  let candidates =
                      Work.candidates workLimits reminderLimits dispatcher (Instant(100L + step))
                      |> requireOk "bounded work collection"

                  if step = 1L then
                      Expect.equal candidates.Length 4 "one full bounded batch is returned"

                  Expect.isTrue
                      (candidates
                       |> List.forall (fun candidate -> SchedulerCandidate.kind candidate = ScheduledWorkKind.Event))
                      "the pending event batch keeps its work kind"

                  let claim =
                      Scheduler.claim schedulerLimits dispatcher (Instant(100L + step)) candidates
                      |> requireOk "scheduler claim"
                      |> Option.defaultWith (fun () -> failtest "bounded pending work had no scheduler claim")

                  let position = claim |> SchedulerClaim.candidate |> SchedulerCandidate.position

                  Scheduler.complete dispatcher claim (Instant(200L + step))
                  |> requireOk "scheduler completion"

                  yield position ]

        Expect.equal observed [ 1L; 2L; 3L; 4L; 5L ] "the cursor reaches work beyond the first batch"
    finally
        fenceDispatcher dispatcher

let tests =
    testList
        "Galatea.Runtime.FiniteLimitTests"
        [ testList
              "unit"
              [ testCase
                    "sentinel scans reserve one representable item beyond every configured maximum"
                    ``sentinel scans reserve one representable item beyond every configured maximum`` ]
          testList
              "integration"
              [ testCase
                    "context selection remains bounded after history exceeds its read window"
                    ``context selection remains bounded after history exceeds its read window``
                testCase
                    "work collection returns a bounded batch when pending work exceeds its window"
                    ``work collection returns a bounded batch when pending work exceeds its window`` ] ]
