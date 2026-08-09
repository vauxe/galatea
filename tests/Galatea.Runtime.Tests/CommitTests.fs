module Galatea.Runtime.CommitTests

open System
open System.IO
open System.Threading.Tasks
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

let private viewLimits: CurrentViewLimits = { maxGoals = 8; maxMemoryItems = 8 }

let private stateLimits =
    StateLimits.tryCreate contentLimits viewLimits 8 |> requireOk "state limits"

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

let private threadLimits =
    ThreadLimits.tryCreate 4096L 10_000_000L |> requireOk "thread limits"

let private proposalLimits: ProposalLimits = { maxStateChanges = 8; maxActions = 4 }

let private freshDirectory () =
    Path.Combine(Path.GetTempPath(), "galatea-commit-test-" + Guid.NewGuid().ToString("N"))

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

let private createAgent () =
    let directory = freshDirectory ()

    let creation: AgentCreation =
        { seed = exact "Be exact."
          seedSource = nonBlank "/agent/seed.md"
          defaultWorkingDirectory = nonBlank "/workspace"
          createdAt = Instant 1_725_000_000_000L
          contentLimits = contentLimits }

    let agent = Agent.create directory creation |> requireOk "agent creation"
    directory, agent

let private source =
    EventSource.tryCreate "console" "stdin" None |> requireOk "event source"

let private admitContentOn thread agent identity kind eventContent admittedAt =
    let admissionLimits =
        AdmissionLimits.tryCreate contentLimits 8 16 10_000_000L 100_000L
        |> requireOk "admission limits"

    let occurrence: EventOccurrence =
        { upstreamIdentity = UpstreamIdentity.tryCreate identity |> requireOk "upstream identity"
          thread = thread
          source = source
          kind = kind
          content = eventContent
          admittedAt = admittedAt }

    Admission.admit admissionLimits agent occurrence
    |> requireOk "event admission"
    |> AdmissionResult.event

let private admitContent agent identity kind eventContent admittedAt =
    admitContentOn (Agent.defaultThread agent) agent identity kind eventContent admittedAt

let private admit agent identity text admittedAt =
    admitContent agent identity EventKind.Input [ AgentContent.Text(exact text) ] admittedAt

let private admitOn thread agent identity text admittedAt =
    admitContentOn thread agent identity EventKind.Input [ AgentContent.Text(exact text) ] admittedAt

let private emptyPage kind =
    CandidatePage.tryCreate 0 kind [] None |> requireOk "empty candidate page"

let private policy =
    SelectionPolicy.tryCreate
        (nonBlank "ordered current-state prefixes")
        [ CandidateKind.Goal; CandidateKind.History; CandidateKind.Memory ]
    |> requireOk "selection policy"

let private replyCapabilities =
    ActionCapabilities.tryCreate 1 [ ActionCapability.Reply ]
    |> requireOk "reply capabilities"

let private requiredLimitName = name "storage-limit"

let private buildContext responseReserve recoveryReserve agent event =
    let pending =
        State.readPending stateLimits agent (AgentEvent.id event)
        |> requireOk "pending state read"

    let capabilityView = ContextCapabilities.create Revision.initial replyCapabilities

    let required =
        RequiredContextItem.create
            (RequiredContextRef.Limit requiredLimitName)
            Revision.initial
            (content "storage is finite")

    let request =
        ContextRequest.tryCreate
            1
            (content "decide one transition")
            (content "return explicit state changes and actions")
            (PendingState.thread pending)
            (PendingState.views pending)
            (PendingState.event pending)
            capabilityView
            [ required ]
            policy
            [ emptyPage CandidateKind.Goal
              emptyPage CandidateKind.History
              emptyPage CandidateKind.Memory ]
        |> requireOk "context request"

    let capacity =
        ContextCapacity.tryCreate 1_000_000L (responseReserve + recoveryReserve) responseReserve recoveryReserve 32
        |> requireOk "context capacity"

    Context.build capacity request |> requireOk "context build"

let private callCapacity units =
    ModelCallCapacity.tryCreate units modelResourceLimits
    |> requireOk "model-call capacity"

let private recordCall totalCapacity agent recordedAt context =
    ModelCall.record stateLimits (callCapacity totalCapacity) agent recordedAt context
    |> requireOk "model-call record"

let private proposal changes actions =
    Proposal.tryCreate proposalLimits changes actions |> requireOk "proposal"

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

let private scalarText agent sql =
    use connection = openReadOnly agent
    use command = connection.CreateCommand()
    command.CommandText <- sql
    command.ExecuteScalar() |> Convert.ToString

let private acceptedEventPosition agent event =
    use connection = openReadOnly agent
    use command = connection.CreateCommand()
    command.CommandText <- "SELECT accepted_event_position FROM events WHERE event_id = @event_id;"

    command.Parameters.AddWithValue("@event_id", event |> AgentEvent.id |> EventId.toText)
    |> ignore

    command.ExecuteScalar() |> Convert.ToInt64

let ``recorded model call reopens the exact context`` () =
    let directory, agent = createAgent ()
    let event = admit agent "message-1" "remember this exactly" (Instant 10L)
    let context = buildContext 10_000L 10_000L agent event
    let recorded = recordCall 10_000_000L agent (Instant 11L) context
    let call = ModelCallRecord.call recorded

    Expect.equal
        (ModelCallRecord.disposition recorded)
        ModelCallDisposition.Created
        "the first record creates one durable call"

    let reopenedAgent = Agent.openExisting directory |> requireOk "agent reopen"

    let reopened =
        ModelCall.openRecorded reopenedAgent (ModelCall.id call)
        |> requireOk "recorded call reopen"

    Expect.equal (ModelCall.context reopened) context "recovery reads the exact persisted model context"

    let duplicate = recordCall 10_000_000L reopenedAgent (Instant 12L) context

    Expect.equal
        (ModelCallRecord.disposition duplicate)
        ModelCallDisposition.Existing
        "an identical retry returns the open call"

    Expect.equal
        (ModelCall.id (ModelCallRecord.call duplicate))
        (ModelCall.id call)
        "the retry keeps one stable call identity"

    Expect.equal (scalarInt64 agent "SELECT COUNT(*) FROM model_calls;") 1L "one call is stored"

let ``valid proposal commits state history and action intent atomically`` () =
    let directory, agent = createAgent ()
    let event = admitContent agent "run-2" EventKind.Startup [] (Instant 20L)
    let context = buildContext 100_000L 100_000L agent event

    let call =
        recordCall 10_000_000L agent (Instant 21L) context |> ModelCallRecord.call

    let evidence =
        Evidence.tryCreate 1 [ EvidenceRef.Event(AgentEvent.id event) ]
        |> requireOk "memory evidence"

    let memory =
        MemoryBody.create (content "observed preference") evidence MemoryKind.Observation

    let proposed =
        proposal
            [ NamedStateChange.create
                  (name "profile")
                  (StateChange.ReplaceProfile(Revision.initial, content "durable profile"))
              NamedStateChange.create (name "goal") (StateChange.CreateGoal(content "finish the refactor"))
              NamedStateChange.create (name "memory") (StateChange.CreateMemory(memory, MemoryPin.Pinned)) ]
            [ ActionIntent.Reply(content "committed reply") ]

    let committed =
        TransitionCommit.commit stateLimits (Instant 22L) call proposed
        |> requireOk "transition commit"

    Expect.equal (ValidatedTransition.event committed) (AgentEvent.id event) "the pending event is accepted"
    Expect.equal (ValidatedTransition.changes committed |> List.length) 3 "all state changes commit"
    Expect.equal (ValidatedTransition.actions committed |> List.length) 1 "the reply intent commits"

    let reopened = Agent.openExisting directory |> requireOk "agent reopen after commit"

    let nextEvent = admit reopened "message-3" "inspect current state" (Instant 23L)

    let next =
        State.readPending stateLimits reopened (AgentEvent.id nextEvent)
        |> requireOk "current state after commit"

    let views = PendingState.views next

    Expect.equal
        (CurrentViews.profile views |> Profile.content)
        (content "durable profile")
        "the committed profile is current after reopen"

    Expect.equal (CurrentViews.goals views |> List.length) 1 "the new goal is current"
    Expect.equal (CurrentViews.memories views |> List.length) 1 "the new memory is current"

    Expect.equal
        (PendingState.thread next |> ThreadContext.position |> EventPosition.toInt64)
        1L
        "one accepted event advances the thread position once"

    Expect.equal
        (scalarText agent "SELECT status FROM events WHERE event_id = (SELECT event_id FROM transitions LIMIT 1);")
        "accepted"
        "the event is accepted"

    Expect.equal (scalarInt64 agent "SELECT COUNT(*) FROM transitions;") 1L "one transition is durable"
    Expect.equal (scalarInt64 agent "SELECT COUNT(*) FROM state_changes;") 3L "all change records are durable"

    Expect.equal
        (scalarInt64 agent "SELECT COUNT(*) FROM actions WHERE status = 'recorded';")
        1L
        "the action is dispatchable"

    Expect.equal
        (scalarText
            agent
            "SELECT detail_kind FROM history WHERE history_position = (SELECT accepted_history_position FROM events WHERE event_id = (SELECT event_id FROM transitions LIMIT 1));")
        "empty"
        "an empty event remains exactly empty in history"

    Expect.equal
        (scalarInt64 agent "SELECT open_reserve_units FROM resource_usage WHERE singleton = 1;")
        0L
        "the closed call releases its open reserve"

    Expect.isGreaterThan
        (scalarInt64 agent "SELECT protected_reserve_units FROM resource_usage WHERE singleton = 1;")
        0L
        "the next minimum context and recovery reserve stay protected"

let ``different threads conflict safely and a stale FIFO event retries`` () =
    let directory, agent = createAgent ()

    let otherThread =
        Thread.create threadLimits agent "/workspace/other"
        |> requireOk "other thread creation"

    let firstEvent = admit agent "message-4" "first" (Instant 30L)
    let secondEvent = admit agent "message-5" "second" (Instant 31L)

    let otherEvent =
        admitOn (ThreadContext.id otherThread) agent "message-6" "other" (Instant 32L)

    let firstContext = buildContext 100_000L 100_000L agent firstEvent
    let secondContext = buildContext 100_000L 100_000L agent secondEvent
    let otherContext = buildContext 100_000L 100_000L agent otherEvent

    let recorded =
        Task.WhenAll(
            [| Task.Run(fun () ->
                   ModelCall.record stateLimits (callCapacity 10_000_000L) agent (Instant 33L) firstContext)
               Task.Run(fun () ->
                   ModelCall.record stateLimits (callCapacity 10_000_000L) agent (Instant 34L) otherContext) |]
        )
        |> fun work -> work.GetAwaiter().GetResult()

    let firstCall = recorded[0] |> requireOk "first thread call" |> ModelCallRecord.call

    let otherCall = recorded[1] |> requireOk "other thread call" |> ModelCallRecord.call

    Expect.equal
        (scalarInt64 agent "SELECT COUNT(*) FROM model_calls WHERE status = 'recorded';")
        2L
        "different threads may each own one model decision"

    match ModelCall.record stateLimits (callCapacity 10_000_000L) agent (Instant 35L) secondContext with
    | Error error -> Expect.equal error.reason ModelCallFailure.EventNotNext "a thread records only its FIFO head"
    | Ok _ -> failtest "the second event bypassed its thread FIFO head"

    proposal
        [ NamedStateChange.create
              (name "profile")
              (StateChange.ReplaceProfile(Revision.initial, content "profile from other thread")) ]
        []
    |> TransitionCommit.commit stateLimits (Instant 36L) otherCall
    |> requireOk "other thread transition"
    |> ignore

    match TransitionCommit.commit stateLimits (Instant 37L) firstCall (proposal [] []) with
    | Error error ->
        match error.reason with
        | TransitionCommitFailure.InvalidTransition(TransitionError.StaleRead _) -> ()
        | other -> failtestf "expected a stale shared-state read, got %A" other
    | Ok _ -> failtest "the stale context unexpectedly committed"

    let reopenedAgent =
        Agent.openExisting directory |> requireOk "agent reopen after stale call"

    let reopenedOtherThread =
        Thread.openExisting threadLimits reopenedAgent (ThreadContext.id otherThread)
        |> requireOk "other thread reopen"

    Expect.equal
        (reopenedOtherThread |> ThreadContext.position |> EventPosition.toInt64)
        1L
        "the accepted event position survives reopen"

    let firstRetryContext = buildContext 100_000L 100_000L reopenedAgent firstEvent

    Expect.equal
        (firstRetryContext |> ModelContext.profile |> Profile.content)
        (content "profile from other thread")
        "the retry sees the winning shared-state revision"

    let firstRetryCall =
        recordCall 10_000_000L reopenedAgent (Instant 38L) firstRetryContext
        |> ModelCallRecord.call

    Expect.notEqual
        (ModelCall.id firstRetryCall)
        (ModelCall.id firstCall)
        "the rejected attempt remains distinct from its retry"

    proposal [] []
    |> TransitionCommit.commit stateLimits (Instant 39L) firstRetryCall
    |> requireOk "first thread retry"
    |> ignore

    let secondRetryContext = buildContext 100_000L 100_000L reopenedAgent secondEvent

    let secondCall =
        recordCall 10_000_000L reopenedAgent (Instant 40L) secondRetryContext
        |> ModelCallRecord.call

    proposal [] []
    |> TransitionCommit.commit stateLimits (Instant 41L) secondCall
    |> requireOk "second FIFO event"
    |> ignore

    Expect.equal (acceptedEventPosition reopenedAgent firstEvent) 1L "the first thread event keeps position one"
    Expect.equal (acceptedEventPosition reopenedAgent secondEvent) 2L "the second thread event keeps position two"
    Expect.equal (acceptedEventPosition reopenedAgent otherEvent) 1L "the other thread owns its own position one"

    Expect.equal
        (scalarInt64 reopenedAgent "SELECT COUNT(*) FROM model_calls WHERE status = 'rejected';")
        1L
        "the stale attempt remains visible"

    Expect.equal
        (scalarInt64 reopenedAgent "SELECT COUNT(*) FROM events WHERE status = 'pending';")
        0L
        "retry drains both FIFO streams"

let ``insufficient response reserve leaves state and actions untouched`` () =
    let _, agent = createAgent ()
    let event = admit agent "message-6" "bounded result" (Instant 40L)
    let context = buildContext 1L 100L agent event

    let call =
        recordCall 10_000_000L agent (Instant 41L) context |> ModelCallRecord.call

    let proposed =
        proposal
            [ NamedStateChange.create
                  (name "profile")
                  (StateChange.ReplaceProfile(Revision.initial, content "must not commit")) ]
            [ ActionIntent.Reply(content "must not dispatch") ]

    match TransitionCommit.commit stateLimits (Instant 42L) call proposed with
    | Error error -> Expect.equal error.reason TransitionCommitFailure.CapacityExhausted "capacity refusal is explicit"
    | Ok _ -> failtest "a response larger than its reserve unexpectedly committed"

    let pending =
        State.readPending stateLimits agent (AgentEvent.id event)
        |> requireOk "state after capacity refusal"

    Expect.equal
        (PendingState.views pending |> CurrentViews.profile |> Profile.content)
        (content "Be exact.")
        "the profile remains unchanged"

    Expect.equal (scalarInt64 agent "SELECT COUNT(*) FROM transitions;") 0L "no transition is recorded"
    Expect.equal (scalarInt64 agent "SELECT COUNT(*) FROM state_changes;") 0L "no change record is recorded"
    Expect.equal (scalarInt64 agent "SELECT COUNT(*) FROM actions;") 0L "no action intent is recorded"

let ``transition rejects evidence that does not name a retained record`` () =
    let _, agent = createAgent ()

    let event =
        admit agent "message-with-missing-evidence" "remember safely" (Instant 50L)

    let context = buildContext 100_000L 100_000L agent event

    let call =
        recordCall 10_000_000L agent (Instant 51L) context |> ModelCallRecord.call

    let missingEvent =
        EventId.tryParse ("event_" + String.replicate 64 "f")
        |> requireOk "missing evidence identity"

    let evidence =
        Evidence.tryCreate 1 [ EvidenceRef.Event missingEvent ]
        |> requireOk "missing evidence"

    let memory =
        MemoryBody.create (content "must not persist") evidence MemoryKind.Observation

    let proposed =
        proposal [ NamedStateChange.create (name "memory") (StateChange.CreateMemory(memory, MemoryPin.Pinned)) ] []

    match TransitionCommit.commit stateLimits (Instant 52L) call proposed with
    | Error error ->
        Expect.equal
            error.reason
            (TransitionCommitFailure.InvalidEvidenceReference(EvidenceRef.Event missingEvent))
            "the missing evidence identity remains explicit"
    | Ok _ -> failtest "a shape-valid reference without a retained record committed"

    Expect.equal (scalarInt64 agent "SELECT COUNT(*) FROM transitions;") 0L "the transition stays atomic"
    Expect.equal (scalarInt64 agent "SELECT COUNT(*) FROM memories;") 0L "invalid evidence never enters current state"

let tests =
    testList
        "Galatea.Runtime.CommitTests"
        [ testList
              "integration"
              [ testCase
                    "recorded model call reopens the exact context"
                    ``recorded model call reopens the exact context``
                testCase
                    "valid proposal commits state history and action intent atomically"
                    ``valid proposal commits state history and action intent atomically``
                testCase
                    "different threads conflict safely and a stale FIFO event retries"
                    ``different threads conflict safely and a stale FIFO event retries``
                testCase
                    "insufficient response reserve leaves state and actions untouched"
                    ``insufficient response reserve leaves state and actions untouched``
                testCase
                    "transition rejects evidence that does not name a retained record"
                    ``transition rejects evidence that does not name a retained record`` ] ]
