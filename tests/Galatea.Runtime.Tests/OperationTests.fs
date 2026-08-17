module Galatea.Runtime.OperationTests

open System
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

let contentLimits: ContentLimits =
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

let private reminderLimits =
    ReminderLimits.tryCreate admissionLimits 8 4096L |> requireOk "reminder limits"

let private workLimits = WorkLimits.tryCreate 32 |> requireOk "work limits"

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

let actionResourceLimits =
    ActionResourceLimits.tryCreate
        (resourceLimit 100_000_000L 1_000_000L)
        (resourceLimit 3_600_000L 600_000L)
        (resourceLimit 100L 16L)
        (resourceLimit 100_000_000L 1_000_000L)
        60_000L
        100_000L
    |> requireOk "action resource limits"

let private exact value =
    ExactText.tryCreate contentLimits.maxInlineUtf8Bytes value
    |> requireOk "exact text"

let private nonBlank value =
    exact value |> NonBlankText.tryCreate |> requireOk "non-blank text"

let content value =
    [ AgentContent.Text(exact value) ]
    |> StateContent.tryCreate contentLimits
    |> requireOk "state content"

let digest value =
    ContentDigest.tryParse (String.replicate 64 value) |> requireOk "content digest"

let private freshDirectory () =
    Path.Combine(Path.GetTempPath(), "galatea-operation-test-" + Guid.NewGuid().ToString("N"))

let private createAgent () =
    let directory = freshDirectory ()

    let creation: AgentCreation =
        { seed = exact "Be exact."
          seedSource = nonBlank "/agent/seed.md"
          defaultWorkingDirectory = nonBlank "/workspace"
          createdAt = Instant 1_725_000_000_000L
          contentLimits = contentLimits }

    Agent.create directory creation |> requireOk "agent creation"

let private source =
    EventSource.tryCreate "console" "stdin" None |> requireOk "event source"

let private buildContext agent event capabilities (requiredItems: RequiredContextItem list) decision proposalFormat =
    let pending =
        State.readPending stateLimits agent (AgentEvent.id event)
        |> requireOk "pending state"

    let policy =
        SelectionPolicy.tryCreate
            (nonBlank "ordered current-state prefixes")
            [ CandidateKind.Goal; CandidateKind.History; CandidateKind.Memory ]
        |> requireOk "selection policy"

    let emptyPage kind =
        CandidatePage.tryCreate 0 kind [] None |> requireOk "empty page"

    let request =
        ContextRequest.tryCreate
            requiredItems.Length
            decision
            proposalFormat
            (PendingState.thread pending)
            (PendingState.views pending)
            event
            capabilities
            requiredItems
            policy
            [ emptyPage CandidateKind.Goal
              emptyPage CandidateKind.History
              emptyPage CandidateKind.Memory ]
        |> requireOk "context request"

    ContextCapacity.tryCreate 1_000_000L 200_000L 100_000L 100_000L 32
    |> requireOk "context capacity"
    |> fun capacity -> Context.build capacity request
    |> requireOk "context"

let acceptWithoutActions dispatcher event at =
    let agent = Dispatcher.agent dispatcher

    let currentInputs =
        ActionCapabilities.tryCreate 0 []
        |> requireOk "empty capabilities"
        |> fun capabilities -> CurrentInputs.synchronize dispatcher (AgentEvent.thread event) capabilities []
        |> requireOk "current inputs"

    let context =
        buildContext
            agent
            event
            (CurrentInputSnapshot.capabilities currentInputs)
            (CurrentInputSnapshot.requiredItems currentInputs)
            (content "accept the operation result")
            (content "return no changes")

    let call =
        ModelCall.record
            stateLimits
            (ModelCallCapacity.tryCreate 10_000_000L modelResourceLimits
             |> requireOk "model call capacity")
            agent
            at
            context
        |> requireOk "model call"
        |> ModelCallRecord.call

    Proposal.tryCreate { maxStateChanges = 0; maxActions = 0 } [] []
    |> requireOk "empty proposal"
    |> TransitionCommit.commit stateLimits at call
    |> requireOk "empty transition"
    |> ignore

let createToolActionsFor requests =
    let agent = createAgent ()

    let occurrence: EventOccurrence =
        { upstreamIdentity = UpstreamIdentity.tryCreate "operation-test" |> requireOk "upstream identity"
          thread = Agent.defaultThread agent
          source = source
          kind = EventKind.Input
          content = [ AgentContent.Text(exact "run both tools") ]
          admittedAt = Instant 10L }

    let event =
        Admission.admit admissionLimits agent occurrence
        |> requireOk "event admission"
        |> AdmissionResult.event

    let contract = ToolContractKey.create (nonBlank "test.run") (digest "a")

    let capabilities =
        ActionCapabilities.tryCreate 1 [ ActionCapability.Tool contract ]
        |> requireOk "tool capabilities"
        |> ContextCapabilities.create Revision.initial

    let required =
        RequiredContextItem.create
            (RequiredContextRef.Limit(ProposalItemName.tryCreate "storage" |> requireOk "limit name"))
            Revision.initial
            (content "storage is finite")

    let context =
        buildContext
            agent
            event
            capabilities
            [ required ]
            (content "decide one transition")
            (content "return explicit actions")

    let call =
        ModelCall.record
            stateLimits
            (ModelCallCapacity.tryCreate 10_000_000L modelResourceLimits
             |> requireOk "call capacity")
            agent
            (Instant 11L)
            context
        |> requireOk "model call"
        |> ModelCallRecord.call

    let request value =
        ToolRequest.create contract (content value) |> ActionIntent.ToolCall

    let proposal =
        Proposal.tryCreate
            { maxStateChanges = 0
              maxActions = List.length requests }
            []
            (List.map request requests)
        |> requireOk "proposal"

    let actions =
        TransitionCommit.commit stateLimits (Instant 12L) call proposal
        |> requireOk "transition commit"
        |> ValidatedTransition.actions
        |> List.map ValidatedAction.id

    agent, actions

let createToolActions () =
    let agent, actions = createToolActionsFor [ "first"; "second" ]

    match actions with
    | [ first; second ] -> agent, first, second
    | other -> failtestf "expected two committed tool actions, got %A" other

let attemptSpec conflicts notificationRule =
    let binding =
        ActionBinding.tryCreate "test-adapter" (digest "b") "test-authority" "test-credential"
        |> requireOk "action binding"

    let repeatability =
        Repeatability.tryDeduplicated "stable action identity"
        |> requireOk "repeatability"

    let limits =
        ActionAttemptLimits.tryCreate 4096L 4096L 4 0
        |> requireOk "action attempt limits"

    let reservation =
        ActionReservation.tryCreate 65_536L 16_384L 16_384L
        |> requireOk "action reservation"

    { binding = binding
      effect = ActionEffectKind.Mutating
      repeatability = repeatability
      conflicts = conflicts
      recovery = RecoveryRule.ReconcileOnly
      limits = limits
      resources = actionResourceLimits
      reservation = reservation
      notificationRule = notificationRule
      authorizedAt = Instant 20L }

let private acquireDispatcher agent =
    let dispatcherOwner =
        DispatcherOwner.tryCreate "operation-test" |> requireOk "dispatcher owner"

    Dispatcher.acquire agent dispatcherOwner CancellationToken.None
    |> fun work -> work.GetAwaiter().GetResult()
    |> requireOk "dispatcher acquisition"

let private fenceDispatcher dispatcher =
    Dispatcher.fence dispatcher
    |> fun work -> work.GetAwaiter().GetResult()
    |> requireOk "dispatcher fence"

let private allowAuthority agent =
    AuthorityGate.setRestriction agent "test-authority" RestrictionDecision.Allowed (digest "c") (Instant 19L)
    |> requireOk "authority restriction"
    |> ignore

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

let ``invocation observations admit only reachable initial outcome and settlement pairs`` () =
    let result = content "observation"
    let handle = content "running-handle"

    let legal =
        [ InvocationOutcome.Returned, EffectSettlement.ProvenStopped, None
          InvocationOutcome.Returned, EffectSettlement.MayStillRun, Some handle
          InvocationOutcome.Refused, EffectSettlement.ProvenStopped, None
          InvocationOutcome.Uncertain, EffectSettlement.MayStillRun, None ]

    for outcome, settlement, runningHandle in legal do
        Expect.isOk
            (InvocationObservation.tryCreate outcome settlement result runningHandle)
            (sprintf "the documented initial pair is reachable: %A/%A" outcome settlement)

    Expect.isError
        (InvocationObservation.tryCreate InvocationOutcome.Refused EffectSettlement.MayStillRun result None)
        "refusal cannot leave an effect running"

    Expect.isError
        (InvocationObservation.tryCreate InvocationOutcome.Uncertain EffectSettlement.ProvenStopped result None)
        "uncertainty can become proven stopped only through later evidence"

    let noConflict = ConflictScope.tryKnown 0 [] |> requireOk "empty conflict scope"

    Expect.isFalse
        (ConflictScope.overlaps ConflictScope.broad noConflict)
        "work with no conflict scope remains independent of broad effects"

let ``notification capacity remains reserved when automatic recovery is disabled`` () =
    let limits =
        ActionAttemptLimits.tryCreate 4096L 4096L 4L 0L
        |> requireOk "notification attempt limits"

    let resultUnits = ActionReservation.operationRecordOverheadUnits + 4096L + 4096L

    let resultOnly =
        ActionReservation.tryCreate resultUnits resultUnits 0L
        |> requireOk "result-only reservation"

    Expect.isTrue
        (ActionReservation.supports limits None resultOnly)
        "the reservation covers an action without notifications"

    Expect.isFalse
        (ActionReservation.supports limits (Some(content "publish matching output")) resultOnly)
        "configured notifications require their own retained capacity"

let ``open action content remains required until settlement`` () =
    let agent, actions = createToolActionsFor [ "only" ]
    let action = actions |> List.exactlyOne
    let limits = WorkLimits.tryCreate 8 |> requireOk "work limits"
    let thread = Agent.defaultThread agent

    let recorded =
        Work.requiredOpenOperations limits stateLimits agent thread
        |> requireOk "recorded open operations"
        |> List.exactlyOne

    Expect.equal
        (RequiredContextItem.reference recorded)
        (RequiredContextRef.OpenOperation action)
        "the recorded action is a required open operation"

    Expect.equal
        (RequiredContextItem.content recorded)
        (content "only")
        "the required item preserves the exact action request"

    allowAuthority agent
    let dispatcher = acquireDispatcher agent

    let current =
        CurrentInputs.synchronize
            dispatcher
            thread
            (ActionCapabilities.tryCreate 0 [] |> requireOk "empty capabilities")
            [ recorded ]
        |> requireOk "current inputs"
        |> CurrentInputSnapshot.requiredItems
        |> List.exactlyOne

    let noConflict = ConflictScope.tryKnown 0 [] |> requireOk "empty conflict scope"

    let attempt =
        AuthorityGate.authorizeAction contentLimits dispatcher action (attemptSpec noConflict None)
        |> requireOk "action authorization"
        |> ActionAttemptRecord.attempt

    let authorized =
        Work.requiredOpenOperations limits stateLimits agent thread
        |> requireOk "authorized open operations"

    Expect.equal
        (authorized |> List.map RequiredContextItem.reference)
        [ RequiredContextRef.OpenOperation action ]
        "the authorized action stays in required context"

    let returned =
        InvocationObservation.tryCreate InvocationOutcome.Returned EffectSettlement.ProvenStopped (content "done") None
        |> requireOk "settled observation"

    Operations.recordInvocation contentLimits agent attempt returned None (Instant 21L)
    |> requireOk "settled invocation"
    |> ignore

    Expect.isEmpty
        (Work.requiredOpenOperations limits stateLimits agent thread
         |> requireOk "settled open operations")
        "settled action content leaves required context"

    let inputStillMatches =
        use connection = openReadOnly agent
        use transaction = connection.BeginTransaction(true)

        let matches =
            CurrentInputs.matches
                connection
                transaction
                (ContextCurrentRef.Required(RequiredContextItem.reference current))
                (RequiredContextItem.revision current)
                (CurrentInputs.requiredItemDigest current)

        transaction.Commit()
        matches

    Expect.isFalse inputStillMatches "settlement invalidates the previously recorded required input"

    fenceDispatcher dispatcher

let ``current inputs discard obsolete capability and limit identities`` () =
    let agent, actions = createToolActionsFor [ "only" ]
    let action = List.exactlyOne actions
    let dispatcher = acquireDispatcher agent
    let thread = Agent.defaultThread agent

    let required reference value =
        RequiredContextItem.create reference Revision.initial (content value)

    let openOperation = required (RequiredContextRef.OpenOperation action) "only"

    let oldCapability =
        required
            (RequiredContextRef.Capability(ProposalItemName.tryCreate "old-capability" |> requireOk "old capability"))
            "old capability"

    let oldLimit =
        required (RequiredContextRef.Limit(ProposalItemName.tryCreate "old-limit" |> requireOk "old limit")) "old limit"

    let values = ActionCapabilities.tryCreate 0 [] |> requireOk "empty capabilities"

    CurrentInputs.synchronize dispatcher thread values [ openOperation; oldCapability; oldLimit ]
    |> requireOk "initial current inputs"
    |> ignore

    let newCapability =
        required
            (RequiredContextRef.Capability(ProposalItemName.tryCreate "new-capability" |> requireOk "new capability"))
            "new capability"

    let newLimit =
        required (RequiredContextRef.Limit(ProposalItemName.tryCreate "new-limit" |> requireOk "new limit")) "new limit"

    CurrentInputs.synchronize dispatcher thread values [ openOperation; newCapability; newLimit ]
    |> requireOk "replacement current inputs"
    |> ignore

    Expect.equal
        (scalarInt64 agent "SELECT COUNT(*) FROM current_inputs WHERE target_kind = 'required_open_operation';")
        1L
        "synchronization does not discard open operations"

    Expect.equal
        (scalarInt64 agent "SELECT COUNT(*) FROM current_inputs WHERE target_kind = 'required_capability';")
        1L
        "only the current capability identity remains"

    Expect.equal
        (scalarInt64 agent "SELECT COUNT(*) FROM current_inputs WHERE target_kind = 'required_limit';")
        1L
        "only the current limit identity remains"

    fenceDispatcher dispatcher

let ``empty conflict scope remains independent of broad work`` () =
    let agent, emptyAction, broadAction = createToolActions ()
    allowAuthority agent
    let dispatcher = acquireDispatcher agent

    let noConflict = ConflictScope.tryKnown 0 [] |> requireOk "empty conflict scope"

    let emptyAttempt =
        AuthorityGate.authorizeAction contentLimits dispatcher emptyAction (attemptSpec noConflict None)
        |> requireOk "independent action authorization"
        |> ActionAttemptRecord.attempt

    let started =
        InvocationObservation.tryCreate
            InvocationOutcome.Returned
            EffectSettlement.MayStillRun
            (content "independent work remains open")
            None
        |> requireOk "independent open observation"

    Operations.recordInvocation contentLimits agent emptyAttempt started None (Instant 21L)
    |> requireOk "independent open invocation"
    |> ignore

    AuthorityGate.authorizeAction contentLimits dispatcher broadAction (attemptSpec ConflictScope.broad None)
    |> requireOk "broad work independent of the empty scope"
    |> ignore

    fenceDispatcher dispatcher

let ``an unrelated action result does not invalidate a recorded action blocker`` () =
    let agent, blockedAction, completedAction = createToolActions ()
    let dispatcher = acquireDispatcher agent

    let candidates =
        Work.candidates workLimits reminderLimits dispatcher (Instant 20L)
        |> requireOk "initial work candidates"

    let blockedCandidate =
        candidates
        |> List.find (fun value ->
            SchedulerCandidate.kind value = ScheduledWorkKind.Action
            && String.Equals(
                SchedulerCandidate.identity value,
                ActionId.toText blockedAction,
                StringComparison.Ordinal
            ))

    let schedulerLimits =
        SchedulerLimits.tryCreate 16 1024L |> requireOk "scheduler limits"

    let claim =
        Scheduler.claim schedulerLimits dispatcher (Instant 21L) [ blockedCandidate ]
        |> requireOk "recorded action claim"
        |> Option.defaultWith (fun () -> failtest "the recorded action was not selected")

    SchedulerBlocker.tryCreate schedulerLimits "adapter unavailable" None
    |> requireOk "recorded action blocker"
    |> Scheduler.block dispatcher claim (Instant 22L)
    |> requireOk "block recorded action"

    allowAuthority agent

    let attempt =
        AuthorityGate.authorizeAction contentLimits dispatcher completedAction (attemptSpec ConflictScope.empty None)
        |> requireOk "unrelated action authorization"
        |> ActionAttemptRecord.attempt

    InvocationObservation.tryCreate
        InvocationOutcome.Returned
        EffectSettlement.ProvenStopped
        (content "unrelated result")
        None
    |> requireOk "unrelated action result"
    |> fun observation -> Operations.recordInvocation contentLimits agent attempt observation None (Instant 23L)
    |> requireOk "record unrelated action result"
    |> ignore

    let afterUnrelatedResult =
        Work.candidates workLimits reminderLimits dispatcher (Instant 24L)
        |> requireOk "work after unrelated action result"

    let stillBlocked =
        afterUnrelatedResult
        |> List.find (fun value ->
            SchedulerCandidate.kind value = ScheduledWorkKind.Action
            && String.Equals(
                SchedulerCandidate.identity value,
                ActionId.toText blockedAction,
                StringComparison.Ordinal
            ))

    Expect.isNone
        (Scheduler.claim schedulerLimits dispatcher (Instant 25L) [ stillBlocked ]
         |> requireOk "reclaim blocked action")
        "a recorded action blocker depends only on that action"

    fenceDispatcher dispatcher

let ``action changes persist one event and retain only their exact conflict scope`` () =
    let agent, knownAction, otherAction = createToolActions ()
    allowAuthority agent
    let dispatcher = acquireDispatcher agent

    let knownScope =
        ConflictScope.tryKnown 4 [ "file:a" ] |> requireOk "known conflict scope"

    let knownSpec = attemptSpec knownScope (Some(content "notify on output or exit"))

    let knownAttempt =
        AuthorityGate.authorizeAction contentLimits dispatcher knownAction knownSpec
        |> requireOk "known action attempt"
        |> ActionAttemptRecord.attempt

    let replayedAuthorization =
        AuthorityGate.authorizeAction
            contentLimits
            dispatcher
            knownAction
            { knownSpec with
                authorizedAt = Instant 99L }
        |> requireOk "replayed action authorization"

    Expect.equal
        (ActionAttemptRecord.disposition replayedAuthorization)
        ActionAttemptDisposition.Existing
        "authorization recovery reuses the durable attempt and its original time"

    let started =
        InvocationObservation.tryCreate
            InvocationOutcome.Returned
            EffectSettlement.MayStillRun
            (content "started")
            (Some(content "handle-1"))
        |> requireOk "running observation"

    Operations.recordInvocation contentLimits agent knownAttempt started (Some ResourceUsage.zero) (Instant 21L)
    |> requireOk "running invocation"
    |> ignore

    let notificationIdentity =
        UpstreamIdentity.tryCreate "output-1" |> requireOk "notification identity"

    let firstNotification =
        Operations.recordNotification
            contentLimits
            agent
            knownAttempt
            notificationIdentity
            (content "one output chunk")
            (Instant 22L)
        |> requireOk "notification"

    Expect.equal
        (ActionChangeRecord.disposition firstNotification)
        ActionChangeDisposition.Created
        "the first matching notification creates one event"

    let usageAfterNotification =
        scalarInt64
            agent
            "SELECT ordinary_admission_units + retained_record_units + open_reserve_units FROM resource_usage WHERE singleton = 1;"

    let duplicateNotification =
        Operations.recordNotification
            contentLimits
            agent
            knownAttempt
            notificationIdentity
            (content "one output chunk")
            (Instant 23L)
        |> requireOk "duplicate notification"

    Expect.equal
        (ActionChangeRecord.disposition duplicateNotification)
        ActionChangeDisposition.Existing
        "a repeated notification identity reuses the durable event"

    Expect.equal
        (scalarInt64
            agent
            "SELECT ordinary_admission_units + retained_record_units + open_reserve_units FROM resource_usage WHERE singleton = 1;")
        usageAfterNotification
        "idempotent change replay does not consume storage twice"

    Operations.recordRecoveryExhausted
        contentLimits
        agent
        knownAttempt
        (content "automatic recovery limit reached")
        (Instant 24L)
    |> requireOk "recovery exhaustion"
    |> ignore

    let exhaustedRecoveryIsEligible =
        Work.candidates workLimits reminderLimits dispatcher (Instant 24L)
        |> requireOk "work after recovery exhaustion"
        |> List.exists (fun candidate ->
            SchedulerCandidate.kind candidate = ScheduledWorkKind.Recovery
            && String.Equals(
                SchedulerCandidate.identity candidate,
                ActionId.toText knownAction,
                StringComparison.Ordinal
            ))

    Expect.isFalse exhaustedRecoveryIsEligible "finite recovery exhaustion removes automatic recovery work"

    match AuthorityGate.authorizeAction contentLimits dispatcher otherAction (attemptSpec ConflictScope.broad None) with
    | Error { reason = AuthorityFailure.Operation operation } ->
        match operation.reason with
        | OperationFailure.ConflictingAction blocker ->
            Expect.equal blocker knownAction "the open known effect blocks a broad action atomically"
        | other -> failtestf "expected a conflict blocker, got %A" other
    | other -> failtestf "expected a conflict blocker, got %A" other

    let disjointScope =
        ConflictScope.tryKnown 4 [ "file:b" ] |> requireOk "disjoint scope"

    let otherAttempt =
        AuthorityGate.authorizeAction contentLimits dispatcher otherAction (attemptSpec disjointScope None)
        |> requireOk "disjoint action attempt"
        |> ActionAttemptRecord.attempt

    let uncertain =
        InvocationObservation.tryCreate
            InvocationOutcome.Uncertain
            EffectSettlement.MayStillRun
            (content "the adapter lost the response")
            None
        |> requireOk "uncertain observation"

    Operations.recordInvocation contentLimits agent otherAttempt uncertain None (Instant 25L)
    |> requireOk "uncertain invocation"
    |> ignore

    let state =
        Operations.openState contentLimits agent knownAction
        |> requireOk "open action state"

    Expect.equal (ActionState.invocation state) (Some InvocationOutcome.Returned) "outcome is retained"

    Expect.equal (ActionState.settlement state) (Some EffectSettlement.MayStillRun) "settlement remains independent"

    Expect.equal (ActionState.runningHandle state) (Some(content "handle-1")) "the exact handle is retained"
    Expect.equal (ActionState.notificationCount state) 1L "the duplicate notification is coalesced"
    Expect.isTrue (ActionState.recoveryExhausted state) "finite polling exhaustion remains visible"

    let storedKnownScope =
        state
        |> ActionState.latestAttempt
        |> Option.defaultWith (fun () -> failtest "known action attempt is missing")
        |> ActionAttempt.spec
        |> _.conflicts

    Expect.equal storedKnownScope knownScope "the known action retains its exact conflict scope"

    let otherState =
        Operations.openState contentLimits agent otherAction
        |> requireOk "other action state"

    let storedDisjointScope =
        otherState
        |> ActionState.latestAttempt
        |> Option.defaultWith (fun () -> failtest "disjoint action attempt is missing")
        |> ActionAttempt.spec
        |> _.conflicts

    Expect.equal storedDisjointScope disjointScope "the independent action retains its disjoint conflict scope"

    Operations.recordProvenStopped contentLimits agent knownAttempt (content "the running handle exited") (Instant 26L)
    |> requireOk "settlement evidence"
    |> ignore

    let settled =
        Operations.openState contentLimits agent knownAction
        |> requireOk "settled action state"

    Expect.equal
        (ActionState.settlement settled)
        (Some EffectSettlement.ProvenStopped)
        "later evidence changes only settlement"

    Expect.equal
        (ActionState.invocation settled)
        (Some InvocationOutcome.Returned)
        "settlement evidence does not rewrite invocation outcome"

    Expect.equal
        (otherState |> ActionState.settlement)
        (Some EffectSettlement.MayStillRun)
        "settling one action does not rewrite an independent open action"

    Expect.equal (scalarInt64 agent "SELECT COUNT(*) FROM action_attempts;") 2L "both exact attempts are retained"
    Expect.equal (scalarInt64 agent "SELECT COUNT(*) FROM action_changes;") 5L "five distinct operation changes exist"

    Expect.equal
        (scalarInt64 agent "SELECT COUNT(*) FROM events WHERE kind = 'operation_change';")
        5L
        "each operation change owns exactly one pending event"

    Expect.equal
        (scalarInt64 agent "SELECT ordinary_admission_units FROM resource_usage WHERE singleton = 1;")
        (scalarInt64 agent "SELECT COALESCE(SUM(capacity_units), 0) FROM events WHERE status = 'pending';")
        "every operation-change event consumes ordinary admission capacity"

    Expect.equal
        (scalarInt64 agent "SELECT open_reserve_units FROM resource_usage WHERE singleton = 1;")
        (scalarInt64 agent "SELECT COALESCE(SUM(open_reserve_units), 0) FROM actions;")
        "the global open reserve equals the remaining per-action holds"

    Expect.isGreaterThan
        (scalarInt64 agent "SELECT retained_record_units FROM resource_usage WHERE singleton = 1;")
        (scalarInt64 agent "SELECT COALESCE(SUM(capacity_units), 0) FROM action_changes;")
        "durable attempt and change records are retained in storage accounting"

    fenceDispatcher dispatcher

let tests =
    testList
        "Galatea.Runtime.OperationTests"
        [ testList
              "unit"
              [ testCase
                    "invocation observations admit only reachable initial outcome and settlement pairs"
                    ``invocation observations admit only reachable initial outcome and settlement pairs``
                testCase
                    "notification capacity remains reserved when automatic recovery is disabled"
                    ``notification capacity remains reserved when automatic recovery is disabled``
                testCase
                    "open action content remains required until settlement"
                    ``open action content remains required until settlement``
                testCase
                    "current inputs discard obsolete capability and limit identities"
                    ``current inputs discard obsolete capability and limit identities``
                testCase
                    "empty conflict scope remains independent of broad work"
                    ``empty conflict scope remains independent of broad work``
                testCase
                    "an unrelated action result does not invalidate a recorded action blocker"
                    ``an unrelated action result does not invalidate a recorded action blocker``
                testCase
                    "action changes persist one event and retain only their exact conflict scope"
                    ``action changes persist one event and retain only their exact conflict scope`` ] ]
