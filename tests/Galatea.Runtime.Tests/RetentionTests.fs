module Galatea.Runtime.RetentionTests

open System
open System.IO
open Expecto
open Galatea.Core
open Galatea.Runtime
open Microsoft.Data.Sqlite

let private requireOk label =
    function
    | Ok value -> value
    | Error failure -> failtestf "%s failed: %A" label failure

let private contentLimits: ContentLimits =
    { maxParts = 8
      maxInlineUtf8Bytes = 16_384L
      maxReferencedBytes = 1024L * 1024L
      maxPreviewUtf8Bytes = 1024L }

let private stateLimits =
    StateLimits.tryCreate contentLimits { maxGoals = 8; maxMemoryItems = 8 } 16
    |> requireOk "state limits"

let private resourceLimit maximum protectedUnits =
    ResourceLimit.tryCreate maximum protectedUnits |> requireOk "resource limit"

let private modelResources =
    ModelResourceLimits.tryCreate
        (resourceLimit 100_000_000L 1_000_000L)
        (resourceLimit 3_600_000L 600_000L)
        (resourceLimit 100L 16L)
        (resourceLimit 100_000_000L 1_000_000L)
        60_000L
        100_000L
        16L
    |> requireOk "model resources"

let private callCapacity =
    ModelCallCapacity.tryCreate 100_000_000L modelResources
    |> requireOk "model-call capacity"

let private threadLimits =
    ThreadLimits.tryCreate 4096L 100_000_000L |> requireOk "thread limits"

let private exact value =
    ExactText.tryCreate contentLimits.maxInlineUtf8Bytes value
    |> requireOk "exact text"

let private nonBlank value =
    exact value |> NonBlankText.tryCreate |> requireOk "non-blank text"

let private content value =
    StateContent.tryCreate contentLimits [ AgentContent.Text(exact value) ]
    |> requireOk "state content"

let private name value =
    ProposalItemName.tryCreate value |> requireOk "proposal item name"

let private createAgent () =
    let directory =
        Path.Combine(Path.GetTempPath(), "galatea-retention-test-" + Guid.NewGuid().ToString("N"))

    let creation: AgentCreation =
        { seed = exact "Retain only supported detail."
          seedSource = nonBlank "/agent/seed.md"
          defaultWorkingDirectory = nonBlank "/workspace"
          createdAt = Instant 10L
          contentLimits = contentLimits }

    let agent = Agent.create directory creation |> requireOk "agent creation"
    agent, Agent.readSnapshot contentLimits agent |> requireOk "agent snapshot"

let private source =
    EventSource.tryCreate "test" "retention" None |> requireOk "event source"

let private admitOn thread agent identity value at =
    let limits =
        AdmissionLimits.tryCreate contentLimits 16 16 100_000_000L 1_000_000L
        |> requireOk "admission limits"

    let occurrence: EventOccurrence =
        { upstreamIdentity = UpstreamIdentity.tryCreate identity |> requireOk "upstream identity"
          thread = thread
          source = source
          kind = EventKind.Input
          content = StateContent.content (content value)
          admittedAt = at }

    Admission.admit limits agent occurrence
    |> requireOk "event admission"
    |> AdmissionResult.event

let private emptyPage kind =
    CandidatePage.tryCreate 0 kind [] None |> requireOk "empty page"

let private noCapabilities =
    ActionCapabilities.tryCreate 0 [] |> requireOk "empty capabilities"

let private buildContext agent event history =
    let pending =
        State.readPending stateLimits agent (AgentEvent.id event)
        |> requireOk "pending state"

    let required =
        RequiredContextItem.create
            (RequiredContextRef.Limit(name "retention-limit"))
            Revision.initial
            (content "retirement is bounded")

    let policy =
        SelectionPolicy.tryCreate
            (nonBlank "ordered current-state prefixes")
            [ CandidateKind.Goal; CandidateKind.History; CandidateKind.Memory ]
        |> requireOk "selection policy"

    let historyPage =
        CandidatePage.tryCreate 1 CandidateKind.History [ ContextCandidate.History history ] None
        |> requireOk "history page"

    ContextRequest.tryCreate
        1
        (content "retire only independent history detail")
        (content "return explicit state changes")
        (PendingState.thread pending)
        (PendingState.views pending)
        (PendingState.event pending)
        (ContextCapabilities.create Revision.initial noCapabilities)
        [ required ]
        policy
        [ emptyPage CandidateKind.Goal; historyPage; emptyPage CandidateKind.Memory ]
    |> requireOk "context request"
    |> Context.build (
        ContextCapacity.tryCreate 10_000_000L 1_000_000L 500_000L 500_000L 32
        |> requireOk "context capacity"
    )
    |> requireOk "model context"

let private record agent at event history =
    ModelCall.record stateLimits callCapacity agent at (buildContext agent event history)
    |> requireOk "model-call record"
    |> ModelCallRecord.call

let private retention history =
    RetentionChange.tryCreate
        1
        [ HistoryRetention.create (HistoryCandidate.id history) (HistoryCandidate.revision history) ]
    |> requireOk "retention change"

let private proposal changes =
    Proposal.tryCreate { maxStateChanges = 4; maxActions = 0 } changes []
    |> requireOk "proposal"

let private retireProposal history additional =
    proposal (
        additional
        @ [ NamedStateChange.create (name "retention") (StateChange.RetireHistoryDetail(retention history)) ]
    )

let private expectBlocked expected (result: Result<ValidatedTransition, TransitionCommitError>) =
    match result with
    | Error { reason = TransitionCommitFailure.Retention(RetentionFailure.Dependency blocker) } ->
        Expect.equal (RetentionBlocker.dependency blocker) expected "the blocking dependency is explicit"
    | Error failure -> failtestf "expected retention dependency %A, got %A" expected failure.reason
    | Ok _ -> failtestf "retention unexpectedly ignored %A" expected

let private loadHistory agent historyId =
    use connection = Store.openConnection SqliteOpenMode.ReadOnly (Agent.store agent)

    use transaction = connection.BeginTransaction(true)

    let history =
        State.loadHistoryInTransaction stateLimits agent connection transaction historyId
        |> Option.defaultWith (fun () -> failtest "history is missing")

    transaction.Commit()
    history

let private acceptedHistory agent event =
    use connection = Store.openConnection SqliteOpenMode.ReadOnly (Agent.store agent)

    use command = connection.CreateCommand()

    command.CommandText <-
        "SELECT h.history_id FROM events e JOIN history h ON h.history_position = e.accepted_history_position WHERE e.event_id = @event_id;"

    command.Parameters.AddWithValue("@event_id", event |> AgentEvent.id |> EventId.toText)
    |> ignore

    command.ExecuteScalar()
    |> Convert.ToString
    |> HistoryId.tryParse
    |> requireOk "accepted history identity"
    |> loadHistory agent

let ``retirement waits for semantic dependencies and preserves compact admission metadata`` () =
    let agent, snapshot = createAgent ()

    let primary =
        admitOn (Agent.defaultThread agent) agent "primary" "primary input" (Instant 20L)

    let currentCall = record agent (Instant 21L) primary snapshot.seedHistory

    TransitionCommit.commit stateLimits (Instant 22L) currentCall (retireProposal snapshot.seedHistory [])
    |> expectBlocked RetentionDependency.CurrentView

    let otherThread =
        Thread.create threadLimits agent "/workspace/other" |> requireOk "other thread"

    let other =
        admitOn (ThreadContext.id otherThread) agent "other" "other input" (Instant 23L)

    let primaryCall = record agent (Instant 24L) primary snapshot.seedHistory
    let otherCall = record agent (Instant 25L) other snapshot.seedHistory

    let replaceProfile =
        NamedStateChange.create
            (name "profile")
            (StateChange.ReplaceProfile(Revision.initial, content "replacement profile"))

    TransitionCommit.commit
        stateLimits
        (Instant 26L)
        primaryCall
        (retireProposal snapshot.seedHistory [ replaceProfile ])
    |> expectBlocked RetentionDependency.ModelCallContext

    TransitionCommit.commit stateLimits (Instant 27L) otherCall (proposal [])
    |> requireOk "close other model call"
    |> ignore

    let evidence =
        Evidence.tryCreate 1 [ EvidenceRef.History(HistoryCandidate.id snapshot.seedHistory) ]
        |> requireOk "history evidence"

    let memory =
        MemoryBody.create (content "retained evidence") evidence MemoryKind.Observation

    let createMemory =
        NamedStateChange.create (name "memory") (StateChange.CreateMemory(memory, MemoryPin.Unpinned))

    let referencedCall = record agent (Instant 28L) primary snapshot.seedHistory

    TransitionCommit.commit
        stateLimits
        (Instant 29L)
        referencedCall
        (retireProposal snapshot.seedHistory [ replaceProfile; createMemory ])
    |> expectBlocked RetentionDependency.RetainedReference

    let finalCall = record agent (Instant 30L) primary snapshot.seedHistory

    TransitionCommit.commit stateLimits (Instant 31L) finalCall (retireProposal snapshot.seedHistory [ replaceProfile ])
    |> requireOk "independent seed retirement"
    |> ignore

    let retiredSeed = loadHistory agent (HistoryCandidate.id snapshot.seedHistory)

    Expect.equal
        (HistoryCandidate.revision retiredSeed |> Revision.toInt64)
        1L
        "retirement advances the detail revision once"

    Expect.isTrue
        (match HistoryCandidate.detail retiredSeed with
         | HistoryDetail.Unavailable _ -> true
         | _ -> false)
        "retirement records an explicit unavailable disposition"

    let primaryHistory = acceptedHistory agent primary

    let compacting =
        admitOn (Agent.defaultThread agent) agent "compact" "compact input" (Instant 32L)

    let compactCall = record agent (Instant 33L) compacting primaryHistory

    TransitionCommit.commit stateLimits (Instant 34L) compactCall (retireProposal primaryHistory [])
    |> requireOk "accepted-event retirement"
    |> ignore

    let compacted = loadHistory agent (HistoryCandidate.id primaryHistory)

    Expect.equal (HistoryCandidate.thread compacted) (HistoryCandidate.thread primaryHistory) "thread identity remains"
    Expect.equal (HistoryCandidate.source compacted) (HistoryCandidate.source primaryHistory) "source remains"
    Expect.equal (HistoryCandidate.kind compacted) (HistoryCandidate.kind primaryHistory) "kind remains"
    Expect.equal (HistoryCandidate.recordedAt compacted) (HistoryCandidate.recordedAt primaryHistory) "time remains"

    Expect.isTrue
        (match HistoryCandidate.detail compacted with
         | HistoryDetail.Unavailable _ -> true
         | _ -> false)
        "the compact admission explicitly reports unavailable detail"

let tests =
    testList
        "Galatea.Runtime.RetentionTests"
        [ testList
              "integration"
              [ testCase
                    "retirement waits for semantic dependencies and preserves compact admission metadata"
                    ``retirement waits for semantic dependencies and preserves compact admission metadata`` ] ]
