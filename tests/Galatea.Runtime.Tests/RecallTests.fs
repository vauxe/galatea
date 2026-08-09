module Galatea.Runtime.RecallTests

open System
open System.IO
open Expecto
open Galatea.Core
open Galatea.Runtime

let private requireOk label =
    function
    | Ok value -> value
    | Error error -> failtestf "%s failed: %A" label error

let private contentLimits: ContentLimits =
    { maxParts = 8
      maxInlineUtf8Bytes = 16_384L
      maxReferencedBytes = 1024L * 1024L
      maxPreviewUtf8Bytes = 1024L }

let private stateLimits =
    StateLimits.tryCreate contentLimits { maxGoals = 8; maxMemoryItems = 8 } 8
    |> requireOk "state limits"

let private admissionLimits =
    AdmissionLimits.tryCreate contentLimits 8 8 10_000_000L 100_000L
    |> requireOk "admission limits"

let private recallLimits =
    RecallLimits.tryCreate 128 4096L 8 |> requireOk "recall limits"

let private resourceLimit maximum protectedUnits =
    ResourceLimit.tryCreate maximum protectedUnits |> requireOk "resource limit"

let private modelResourceLimits =
    ModelResourceLimits.tryCreate
        (resourceLimit 100_000_000L 1_000_000L)
        (resourceLimit 3_600_000L 600_000L)
        (resourceLimit 100L 16L)
        (resourceLimit 100_000_000L 1_000_000L)
        60_000L
        100_000L
        16L
    |> requireOk "model resource limits"

let private actionResourceLimits =
    ActionResourceLimits.tryCreate
        (resourceLimit 100_000_000L 1_000_000L)
        (resourceLimit 3_600_000L 600_000L)
        (resourceLimit 100L 16L)
        (resourceLimit 100_000_000L 1_000_000L)
        60_000L
        100_000L
    |> requireOk "action resource limits"

let private statusLimits =
    StatusLimits.tryCreate 2 admissionLimits actionResourceLimits
    |> requireOk "status limits"

let private proposalLimits: ProposalLimits = { maxStateChanges = 8; maxActions = 4 }

let private exact value =
    ExactText.tryCreate contentLimits.maxInlineUtf8Bytes value
    |> requireOk "exact text"

let private nonBlank value =
    exact value |> NonBlankText.tryCreate |> requireOk "non-blank text"

let private content value =
    [ AgentContent.Text(exact value) ]
    |> StateContent.tryCreate contentLimits
    |> requireOk "state content"

let private name value =
    ProposalItemName.tryCreate value |> requireOk "proposal item name"

let private freshDirectory () =
    Path.Combine(Path.GetTempPath(), "galatea-recall-test-" + Guid.NewGuid().ToString("N"))

let private createAgent () =
    let directory = freshDirectory ()

    let creation: AgentCreation =
        { seed = exact "Be exact."
          seedSource = nonBlank "/agent/seed.md"
          defaultWorkingDirectory = nonBlank "/workspace"
          createdAt = Instant 10L
          contentLimits = contentLimits }

    directory, Agent.create directory creation |> requireOk "agent creation"

let private source =
    EventSource.tryCreate "console" "stdin" None |> requireOk "event source"

let private admit agent identity text admittedAt =
    let occurrence: EventOccurrence =
        { upstreamIdentity = UpstreamIdentity.tryCreate identity |> requireOk "upstream identity"
          thread = Agent.defaultThread agent
          source = source
          kind = EventKind.Input
          content = [ AgentContent.Text(exact text) ]
          admittedAt = admittedAt }

    Admission.admit admissionLimits agent occurrence
    |> requireOk "event admission"
    |> AdmissionResult.event

let private emptyPage kind =
    CandidatePage.tryCreate 0 kind [] None |> requireOk "empty candidate page"

let private buildContext agent event history =
    let pending =
        State.readPending stateLimits agent (AgentEvent.id event)
        |> requireOk "pending state"

    let capabilities =
        ActionCapabilities.tryCreate 1 [ ActionCapability.Reply ]
        |> requireOk "reply capabilities"
        |> ContextCapabilities.create Revision.initial

    let required =
        RequiredContextItem.create
            (RequiredContextRef.Limit(name "storage-limit"))
            Revision.initial
            (content "storage is finite")

    let policy =
        SelectionPolicy.tryCreate
            (nonBlank "ordered current-state prefixes")
            [ CandidateKind.Goal; CandidateKind.History; CandidateKind.Memory ]
        |> requireOk "selection policy"

    let historyPage =
        history
        |> List.map ContextCandidate.History
        |> fun candidates ->
            CandidatePage.tryCreate candidates.Length CandidateKind.History candidates None
            |> requireOk "history candidate page"

    let request =
        ContextRequest.tryCreate
            1
            (content "decide one transition")
            (content "return explicit state changes and actions")
            (PendingState.thread pending)
            (PendingState.views pending)
            (PendingState.event pending)
            capabilities
            [ required ]
            policy
            [ emptyPage CandidateKind.Goal; historyPage; emptyPage CandidateKind.Memory ]
        |> requireOk "context request"

    let capacity =
        ContextCapacity.tryCreate 1_000_000L 200_000L 100_000L 100_000L 32
        |> requireOk "context capacity"

    Context.build capacity request |> requireOk "context build"

let private commit agent identity admittedAt committedAt history changes =
    let event = admit agent identity (identity + " content") admittedAt
    let context = buildContext agent event history

    let callCapacity =
        ModelCallCapacity.tryCreate 10_000_000L modelResourceLimits
        |> requireOk "model call capacity"

    let call =
        ModelCall.record stateLimits callCapacity agent admittedAt context
        |> requireOk "model call record"
        |> ModelCallRecord.call

    let proposal = Proposal.tryCreate proposalLimits changes [] |> requireOk "proposal"

    let transition =
        TransitionCommit.commit stateLimits committedAt call proposal
        |> requireOk "transition commit"

    event, transition

let private emptyFilter =
    { scope = None
      text = None
      source = None
      kind = None
      identity = None
      fromInclusive = None
      untilInclusive = None }

let private search agent filter continuation pageSize =
    Recall.search
        recallLimits
        stateLimits
        agent
        { filter = filter
          continuation = continuation
          pageSize = pageSize }
    |> requireOk "recall search"

let private key item =
    RecallItem.scope item, RecallItem.identity item

let rec private collect agent filter continuation collected =
    match continuation with
    | None -> collected
    | Some value ->
        let page = search agent filter (Some value) 2

        collect agent filter (RecallPage.continuation page) (collected @ (RecallPage.items page |> List.map key))

let ``recall pages a fixed store snapshot and preserves result meaning`` () =
    let _, agent = createAgent ()

    let snapshot = Agent.readSnapshot contentLimits agent |> requireOk "agent snapshot"

    let firstEvent = admit agent "first" "first content" (Instant 20L)

    let evidence =
        Evidence.tryCreate 4 [ EvidenceRef.Event(AgentEvent.id firstEvent) ]
        |> requireOk "memory evidence"

    let summary =
        MemoryBody.create
            (content "summary marker")
            evidence
            (MemoryKind.Summary
                { scope = nonBlank "recall test"
                  knownOmissions = nonBlank "none" })

    let reference =
        let published =
            Content.publish
                contentLimits.maxReferencedBytes
                (Agent.store agent)
                "application/octet-stream"
                (Utf8.encode "referenced bytes")
            |> requireOk "content publish"

        ExactContentRef.tryCreate
            (ExactContentRef.digest published)
            (ExactContentRef.mediaType published)
            (ExactContentRef.byteLength published)
            (Some(exact "reference preview"))
        |> requireOk "content reference"
        |> AgentContent.Reference
        |> List.singleton
        |> StateContent.tryCreate contentLimits
        |> requireOk "referenced state content"

    let referenceMemory = MemoryBody.create reference evidence MemoryKind.Observation

    let retention =
        HistoryRetention.create
            (HistoryCandidate.id snapshot.seedHistory)
            (HistoryCandidate.revision snapshot.seedHistory)
        |> List.singleton
        |> RetentionChange.tryCreate 1
        |> requireOk "history retention"

    let firstContext = buildContext agent firstEvent [ snapshot.seedHistory ]

    let callCapacity =
        ModelCallCapacity.tryCreate 10_000_000L modelResourceLimits
        |> requireOk "model call capacity"

    let firstCall =
        ModelCall.record stateLimits callCapacity agent (Instant 21L) firstContext
        |> requireOk "first model call"
        |> ModelCallRecord.call

    let openStatus =
        Status.read statusLimits stateLimits (Instant 21L) agent
        |> requireOk "open-work status"

    Expect.equal (openStatus |> StatusSnapshot.pendingEvents |> StatusPage.total) 1L "status counts the pending event"

    Expect.equal
        (openStatus |> StatusSnapshot.recordedModelCalls |> StatusPage.total)
        1L
        "status counts the recorded model call"

    Expect.equal
        (openStatus |> StatusSnapshot.activeThreads |> StatusPage.total)
        1L
        "status identifies the thread that owns open work"

    Proposal.tryCreate
        proposalLimits
        [ NamedStateChange.create
              (name "profile")
              (StateChange.ReplaceProfile(Revision.initial, content "current recall profile"))
          NamedStateChange.create (name "summary") (StateChange.CreateMemory(summary, MemoryPin.Pinned))
          NamedStateChange.create (name "reference") (StateChange.CreateMemory(referenceMemory, MemoryPin.Unpinned))
          NamedStateChange.create (name "retention") (StateChange.RetireHistoryDetail retention) ]
        []
    |> requireOk "first proposal"
    |> TransitionCommit.commit stateLimits (Instant 22L) firstCall
    |> requireOk "first transition"
    |> ignore

    let baseline = search agent emptyFilter None 128 |> RecallPage.items |> List.map key

    let firstPage = search agent emptyFilter None 2

    commit agent "later" (Instant 30L) (Instant 32L) [] [] |> ignore

    let continued =
        collect agent emptyFilter (RecallPage.continuation firstPage) (RecallPage.items firstPage |> List.map key)

    Expect.sequenceEqual
        continued
        baseline
        "continuation visits every result from its fixed high-water marks exactly once"

    let current = search agent emptyFilter None 128 |> RecallPage.items |> List.map key

    Expect.isGreaterThan current.Length baseline.Length "a fresh search sees records written after the earlier cursor"

    let memories =
        search
            agent
            { emptyFilter with
                scope = Some RecallScope.Memory }
            None
            128
        |> RecallPage.items

    Expect.contains
        (memories |> List.map RecallItem.exactness)
        RecallExactness.Summary
        "summary memory is labeled as a lossy summary"

    Expect.contains
        (memories |> List.map RecallItem.exactness)
        RecallExactness.Reference
        "referenced content is not mislabeled as inline exact bytes"

    let summaryResults =
        search
            agent
            { emptyFilter with
                scope = Some RecallScope.Memory
                text = Some "summary marker"
                source = Some(EventId.toText (AgentEvent.id firstEvent))
                kind = Some "summary" }
            None
            8
        |> RecallPage.items

    Expect.equal summaryResults.Length 1 "text, source, and kind filters identify the summary"

    Expect.equal
        (summaryResults |> List.exactlyOne |> RecallItem.exactness)
        RecallExactness.Summary
        "the filtered result retains its exactness label"

    Expect.isSome
        (summaryResults |> List.exactlyOne |> RecallItem.contentIdentity)
        "a recalled value keeps a stable content identity for reference delivery"

    Expect.contains
        (summaryResults |> List.exactlyOne |> RecallItem.sources)
        ("event:" + EventId.toText (AgentEvent.id firstEvent))
        "the source that matched the filter remains visible"

    let memoriesAtCommit =
        search
            agent
            { emptyFilter with
                scope = Some RecallScope.Memory
                fromInclusive = Some(Instant 22L)
                untilInclusive = Some(Instant 22L) }
            None
            8
        |> RecallPage.items

    Expect.equal memoriesAtCommit.Length 2 "memory time filtering follows its durable state-change records"

    let retired =
        search
            agent
            { emptyFilter with
                scope = Some RecallScope.History
                identity = Some(HistoryId.toText (HistoryCandidate.id snapshot.seedHistory)) }
            None
            8
        |> RecallPage.items
        |> List.exactlyOne

    Expect.equal
        (RecallItem.exactness retired)
        RecallExactness.Unavailable
        "retired source detail remains explicitly unavailable"

    Expect.isSome (RecallItem.unavailableReason retired) "unavailable detail includes its recorded reason"

    let committedAt =
        search
            agent
            { emptyFilter with
                scope = Some RecallScope.History
                fromInclusive = Some(Instant 22L)
                untilInclusive = Some(Instant 22L) }
            None
            128
        |> RecallPage.items

    Expect.isNonEmpty committedAt "time filtering returns records committed at the exact instant"

    Expect.all
        committedAt
        (RecallItem.recordedAt >> (=) (Some(Instant 22L)))
        "every time-filtered result lies inside the requested interval"

    let profileContent =
        search
            agent
            { emptyFilter with
                scope = Some RecallScope.Content
                source = Some "profile" }
            None
            8
        |> RecallPage.items
        |> List.exactlyOne

    Expect.contains (RecallItem.sources profileContent) "profile" "content source filtering uses full backreferences"

    Expect.equal
        (RecallItem.contentIdentity profileContent)
        (Some(RecallItem.identity profileContent))
        "a content result exposes its own stable identity as the delivery reference"

    let settledStatus =
        Status.read statusLimits stateLimits (Instant 100L) agent
        |> requireOk "settled status"

    Expect.equal
        (settledStatus |> StatusSnapshot.pendingEvents |> StatusPage.total)
        0L
        "status no longer reports accepted inputs as pending"

    Expect.isSome (StatusSnapshot.latestAcceptedEvent settledStatus) "status includes the latest accepted event"

    Expect.equal
        (StatusSnapshot.limits settledStatus |> List.length)
        5
        "status reports storage and every external resource ledger"

    let projection =
        StateProjection.rebuild stateLimits agent |> requireOk "state projection"

    let profilePath = StateProjectionResult.profilePath projection
    let goalsPath = StateProjectionResult.goalsPath projection
    let memoryPath = StateProjectionResult.memoryPath projection
    let expectedProfile = File.ReadAllText profilePath
    let expectedGoals = File.ReadAllText goalsPath
    let expectedMemory = File.ReadAllText memoryPath

    Expect.stringContains expectedProfile "not authoritative state" "the generated profile labels its authority"
    Expect.stringContains expectedMemory "summary marker" "the generated memory view contains current state"

    let memoryKeysBefore =
        search
            agent
            { emptyFilter with
                scope = Some RecallScope.Memory }
            None
            128
        |> RecallPage.items
        |> List.map key

    File.WriteAllText(profilePath, "tampered projection")
    File.Delete goalsPath
    File.WriteAllText(memoryPath, "tampered projection")

    let statusAfterTamper =
        Status.read statusLimits stateLimits (Instant 100L) agent
        |> requireOk "status after projection tamper"

    Expect.equal
        (statusAfterTamper |> StatusSnapshot.profile |> Profile.content)
        (content "current recall profile")
        "generated files are never read as current state"

    StateProjection.rebuild stateLimits agent
    |> requireOk "projection rebuild"
    |> ignore

    Expect.equal (File.ReadAllText profilePath) expectedProfile "profile projection rebuilds exactly"
    Expect.equal (File.ReadAllText goalsPath) expectedGoals "deleted goals projection rebuilds exactly"
    Expect.equal (File.ReadAllText memoryPath) expectedMemory "memory projection rebuilds exactly"

    let memoryKeysAfter =
        search
            agent
            { emptyFilter with
                scope = Some RecallScope.Memory }
            None
            128
        |> RecallPage.items
        |> List.map key

    Expect.sequenceEqual memoryKeysAfter memoryKeysBefore "projection rebuild does not mutate authoritative state"

let tests =
    testList
        "Galatea.Runtime.RecallTests"
        [ testList
              "integration"
              [ testCase
                    "recall pages a fixed store snapshot and preserves result meaning"
                    ``recall pages a fixed store snapshot and preserves result meaning`` ] ]
