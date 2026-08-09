module Galatea.Runtime.AdmissionTests

open System
open System.IO
open Expecto
open Galatea.Core
open Galatea.Runtime
open Microsoft.Data.Sqlite

let private contentLimits =
    { maxParts = 8
      maxInlineUtf8Bytes = 4096L
      maxReferencedBytes = 1024L * 1024L
      maxPreviewUtf8Bytes = 1024L }

let private freshDirectory () =
    Path.Combine(Path.GetTempPath(), "galatea-admission-test-" + Guid.NewGuid().ToString("N"))

let private exact maximum value =
    ExactText.tryCreate maximum value
    |> Result.defaultWith (fun error -> failtestf "invalid test text: %A" error)

let private nonBlank value =
    exact 4096L value
    |> NonBlankText.tryCreate
    |> Result.defaultWith (fun error -> failtestf "invalid test non-blank text: %A" error)

let private creation () =
    { seed = exact 4096L "Be curious, exact, and kind."
      seedSource = nonBlank "/agent/seed.md"
      defaultWorkingDirectory = nonBlank "/workspace"
      createdAt = Instant 1_725_000_000_000L
      contentLimits = contentLimits }

let private createAgent () =
    let directory = freshDirectory ()

    let agent =
        Agent.create directory (creation ())
        |> Result.defaultWith (fun error -> failtestf "target agent create failed: %A" error)

    directory, agent

let private source adapter channel =
    EventSource.tryCreate adapter channel None
    |> Result.defaultWith (fun error -> failtestf "invalid test source: %A" error)

let private upstream value =
    UpstreamIdentity.tryCreate value
    |> Result.defaultWith (fun error -> failtestf "invalid test upstream identity: %A" error)

let private limits maxPendingEvents totalCapacityUnits recoveryReserveUnits =
    AdmissionLimits.tryCreate contentLimits maxPendingEvents 8 totalCapacityUnits recoveryReserveUnits
    |> Result.defaultWith (fun error -> failtestf "invalid test admission limits: %A" error)

let private occurrence upstreamIdentity thread eventSource kind content admittedAt =
    { upstreamIdentity = upstreamIdentity
      thread = thread
      source = eventSource
      kind = kind
      content = content
      admittedAt = admittedAt }

let private stateContentText stateContent =
    match StateContent.content stateContent with
    | [ AgentContent.Text text ] -> ExactText.value text
    | other -> failtestf "expected one text content part, got %A" other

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

let ``agent creation publishes one complete recorded seed`` () =
    let directory, created = createAgent ()

    let snapshot =
        Agent.readSnapshot contentLimits created
        |> Result.defaultWith (fun error -> failtestf "target agent read failed: %A" error)

    Expect.equal snapshot.identity (Agent.id created) "the snapshot retains the generated agent identity"
    Expect.equal snapshot.createdAt (Instant 1_725_000_000_000L) "creation time is exact"
    Expect.equal (NonBlankText.text snapshot.seedSource |> ExactText.value) "/agent/seed.md" "seed source is recorded"
    Expect.equal (Profile.revision snapshot.profile) Revision.initial "the initial profile starts at revision zero"

    Expect.equal
        (Profile.content snapshot.profile |> stateContentText)
        "Be curious, exact, and kind."
        "the seed initializes the profile"

    Expect.equal (ThreadContext.id snapshot.defaultThread) (Agent.defaultThread created) "the default thread is stable"

    Expect.equal
        (ThreadContext.revision snapshot.defaultThread)
        Revision.initial
        "the default thread starts at revision zero"

    Expect.equal
        (ThreadContext.position snapshot.defaultThread |> EventPosition.toInt64)
        0L
        "no event is accepted at creation"

    Expect.equal
        (ThreadContext.workingDirectory snapshot.defaultThread
         |> NonBlankText.text
         |> ExactText.value)
        "/workspace"
        "the thread working directory is recorded"

    Expect.equal
        (HistoryCandidate.position snapshot.seedHistory |> HistoryPosition.toInt64)
        1L
        "the seed is first in history"

    Expect.equal (HistoryCandidate.revision snapshot.seedHistory) Revision.initial "seed detail starts at revision zero"

    Expect.equal
        (HistoryCandidate.recordedAt snapshot.seedHistory)
        snapshot.createdAt
        "seed history uses the creation time"

    Expect.equal
        (HistoryCandidate.source snapshot.seedHistory)
        (HistorySource.Agent snapshot.identity)
        "seed history is attributed to the new agent"

    Expect.equal
        (HistoryCandidate.kind snapshot.seedHistory)
        HistoryCandidateKind.StateChange
        "seed history records a state change"

    match HistoryCandidate.detail snapshot.seedHistory with
    | HistoryDetail.Empty -> failtest "seed history was unexpectedly empty"
    | HistoryDetail.Available content ->
        Expect.equal (stateContentText content) "Be curious, exact, and kind." "history retains the exact seed"
    | HistoryDetail.Unavailable reason -> failtestf "seed history was unavailable: %A" reason

    let reopened =
        Agent.openExisting directory
        |> Result.defaultWith (fun error -> failtestf "target agent reopen failed: %A" error)

    Expect.equal (Agent.id reopened) (Agent.id created) "open resumes the recorded agent"

    Expect.equal (Agent.defaultThread reopened) (Agent.defaultThread created) "open resumes the default thread"

    match Agent.create directory (creation ()) with
    | Ok _ -> failtest "create unexpectedly opened or replaced an existing agent"
    | Error error ->
        Expect.equal
            error.reason
            (AgentFailure.Store StoreFailure.AlreadyExists)
            "create refuses existing state instead of falling back to open"

let ``failed creation publishes no partial agent`` () =
    let directory = freshDirectory ()

    let invalid =
        { creation () with
            contentLimits =
                { contentLimits with
                    maxInlineUtf8Bytes = 1L } }

    match Agent.create directory invalid with
    | Ok _ -> failtest "oversized seed unexpectedly created an agent"
    | Error error ->
        Expect.equal
            error.reason
            (AgentFailure.InvalidSeed(
                StateContentError.Invalid(ContentValidationError.LimitExceeded ContentLimit.InlineUtf8Bytes)
            ))
            "the failed seed remains typed"

    Expect.isFalse (File.Exists(Path.Combine(directory, "state.sqlite"))) "failed creation publishes no database"

    Agent.create directory (creation ())
    |> Result.defaultWith (fun error -> failtestf "retry after failed creation failed: %A" error)
    |> ignore

let ``startup admission is idempotent per run identity`` () =
    let _, agent = createAgent ()
    let admissionLimits = limits 4 100_000L 10_000L
    let startupSource = source "runtime" "startup"

    let runA =
        occurrence (upstream "run-a") (Agent.defaultThread agent) startupSource EventKind.Startup [] (Instant 20L)

    let first =
        Admission.admit admissionLimits agent runA
        |> Result.defaultWith (fun error -> failtestf "startup admission failed: %A" error)

    let duplicate =
        Admission.admit admissionLimits agent runA
        |> Result.defaultWith (fun error -> failtestf "startup retry failed: %A" error)

    Expect.equal
        (AdmissionResult.disposition first)
        AdmissionDisposition.Created
        "the first occurrence creates an event"

    Expect.equal
        (AdmissionResult.disposition duplicate)
        AdmissionDisposition.Existing
        "the retry returns the durable admission"

    Expect.equal
        (AdmissionResult.event duplicate |> AgentEvent.id)
        (AdmissionResult.event first |> AgentEvent.id)
        "one run identity has one event"

    let runB =
        { runA with
            upstreamIdentity = upstream "run-b"
            admittedAt = Instant 21L }

    let second =
        Admission.admit admissionLimits agent runB
        |> Result.defaultWith (fun error -> failtestf "second startup admission failed: %A" error)

    Expect.equal
        (AdmissionResult.disposition second)
        AdmissionDisposition.Created
        "a new run creates another occurrence"

    Expect.notEqual
        (AdmissionResult.event second |> AgentEvent.id)
        (AdmissionResult.event first |> AgentEvent.id)
        "different runs have different events"

    Expect.equal
        (scalarInt64 agent "SELECT COUNT(*) FROM events WHERE status = 'pending';")
        2L
        "both runs remain pending"

let ``one scoped upstream identity cannot change content`` () =
    let _, agent = createAgent ()
    let admissionLimits = limits 4 100_000L 10_000L

    let first =
        occurrence
            (upstream "message-42")
            (Agent.defaultThread agent)
            (source "console" "stdin")
            EventKind.Input
            [ AgentContent.Text(exact 4096L "first") ]
            (Instant 30L)

    Admission.admit admissionLimits agent first
    |> Result.defaultWith (fun error -> failtestf "input admission failed: %A" error)
    |> ignore

    let changed =
        { first with
            content = [ AgentContent.Text(exact 4096L "changed") ]
            admittedAt = Instant 31L }

    match Admission.admit admissionLimits agent changed with
    | Ok _ -> failtest "changed redelivery unexpectedly reused the admission"
    | Error error -> Expect.equal error.reason AdmissionFailure.Conflict "changed content is a typed conflict"

    Expect.equal (scalarInt64 agent "SELECT COUNT(*) FROM events;") 1L "the conflict creates no second event"

let ``capacity refusal rolls back and a valid content reference admits later`` () =
    let _, agent = createAgent ()
    let bytes = [| 1uy; 3uy; 3uy; 7uy |]

    let reference =
        Content.publish 1024L (Agent.store agent) "application/octet-stream" bytes
        |> Result.defaultWith (fun error -> failtestf "content publication failed: %A" error)

    let first =
        occurrence
            (upstream "message-a")
            (Agent.defaultThread agent)
            (source "console" "stdin")
            EventKind.Input
            [ AgentContent.Text(exact 4096L "occupies the only pending slot") ]
            (Instant 40L)

    Admission.admit (limits 1 100_000L 10_000L) agent first
    |> Result.defaultWith (fun error -> failtestf "first input admission failed: %A" error)
    |> ignore

    let second =
        occurrence
            (upstream "message-b")
            (Agent.defaultThread agent)
            (source "console" "stdin")
            EventKind.Input
            [ AgentContent.Media reference ]
            (Instant 41L)

    match Admission.admit (limits 1 100_000L 10_000L) agent second with
    | Ok _ -> failtest "full pending capacity unexpectedly admitted another event"
    | Error error -> Expect.equal error.reason AdmissionFailure.PendingCapacityExhausted "capacity refusal is explicit"

    Expect.equal (scalarInt64 agent "SELECT COUNT(*) FROM events;") 1L "refusal leaves no partial event"
    Expect.equal (scalarInt64 agent "SELECT COUNT(*) FROM admissions;") 1L "refusal leaves no partial deduplication key"

    let usageAfterRefusal =
        scalarInt64 agent "SELECT ordinary_admission_units FROM resource_usage WHERE singleton = 1;"

    let admitted =
        Admission.admit (limits 2 100_000L 10_000L) agent second
        |> Result.defaultWith (fun error -> failtestf "reference admission after capacity increase failed: %A" error)

    Expect.equal
        (AdmissionResult.disposition admitted)
        AdmissionDisposition.Created
        "the refused identity can be admitted later"

    Expect.equal
        (AdmissionResult.event admitted |> AgentEvent.content)
        [ AgentContent.Media reference ]
        "the exact reference is retained"

    Expect.isGreaterThan
        (scalarInt64 agent "SELECT ordinary_admission_units FROM resource_usage WHERE singleton = 1;")
        usageAfterRefusal
        "only the successful retry consumes capacity"

let ``idle thread identities do not consume active capacity`` () =
    let _, agent = createAgent ()

    let threadLimits =
        ThreadLimits.tryCreate 4096L 100_000L
        |> Result.defaultWith (fun error -> failtestf "invalid test thread limits: %A" error)

    let otherThread =
        Thread.create threadLimits agent "/workspace/other"
        |> Result.defaultWith (fun error -> failtestf "idle thread creation failed: %A" error)

    Expect.equal
        (scalarInt64 agent "SELECT COUNT(*) FROM threads;")
        2L
        "a dormant identity remains durable without consuming the active-thread limit"

    let activeLimits =
        AdmissionLimits.tryCreate contentLimits 4 1 100_000L 10_000L
        |> Result.defaultWith (fun error -> failtestf "invalid active-thread limits: %A" error)

    let eventSource = source "console" "stdin"

    occurrence (upstream "active-default") (Agent.defaultThread agent) eventSource EventKind.Input [] (Instant 50L)
    |> Admission.admit activeLimits agent
    |> Result.defaultWith (fun error -> failtestf "first active thread admission failed: %A" error)
    |> ignore

    let refused =
        occurrence
            (upstream "activate-other")
            (ThreadContext.id otherThread)
            eventSource
            EventKind.Input
            []
            (Instant 51L)
        |> Admission.admit activeLimits agent

    match refused with
    | Ok _ -> failtest "an idle thread activated beyond the active-thread limit"
    | Error error ->
        Expect.equal
            error.reason
            AdmissionFailure.ActiveThreadCapacityExhausted
            "capacity is enforced when durable work activates the thread"

    Expect.equal (scalarInt64 agent "SELECT COUNT(*) FROM events;") 1L "refusal leaves the idle thread unchanged"

let tests =
    testList
        "Galatea.Runtime.AdmissionTests"
        [ testList
              "integration"
              [ testCase
                    "agent creation publishes one complete recorded seed"
                    ``agent creation publishes one complete recorded seed``
                testCase "failed creation publishes no partial agent" ``failed creation publishes no partial agent``
                testCase
                    "startup admission is idempotent per run identity"
                    ``startup admission is idempotent per run identity``
                testCase
                    "one scoped upstream identity cannot change content"
                    ``one scoped upstream identity cannot change content``
                testCase
                    "capacity refusal rolls back and a valid content reference admits later"
                    ``capacity refusal rolls back and a valid content reference admits later``
                testCase
                    "idle thread identities do not consume active capacity"
                    ``idle thread identities do not consume active capacity`` ] ]
