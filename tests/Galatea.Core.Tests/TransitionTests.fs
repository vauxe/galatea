module Galatea.Core.TransitionTests

open System.Globalization
open Expecto
open FsCheck
open Galatea.Core
open Galatea.TestSupport

let private requireOk =
    function
    | Ok value -> value
    | Error error -> failtestf "expected valid target transition value: %A" error

let private contentLimits: ContentLimits =
    { maxParts = 3
      maxInlineUtf8Bytes = 128L
      maxReferencedBytes = 128L
      maxPreviewUtf8Bytes = 64L }

let private proposalLimits: ProposalLimits = { maxStateChanges = 8; maxActions = 4 }

let private stateLimits: CurrentViewLimits = { maxGoals = 4; maxMemoryItems = 4 }

let private exact value =
    ExactText.tryCreate 128L value |> requireOk

let private content value =
    [ exact value |> AgentContent.Text ]
    |> StateContent.tryCreate contentLimits
    |> requireOk

let private nonBlank value =
    exact value |> NonBlankText.tryCreate |> requireOk

let private name value =
    ProposalItemName.tryCreate value |> requireOk

let private toolContract =
    ToolContractKey.create (nonBlank "search") (ContentDigest.compute 2L [| 1uy; 2uy |] |> requireOk)

let private noActionCapabilities = ActionCapabilities.tryCreate 0 [] |> requireOk

let private allActionCapabilities =
    ActionCapabilities.tryCreate
        3
        [ ActionCapability.Reply
          ActionCapability.InternalContinuation
          ActionCapability.Tool toolContract ]
    |> requireOk

let private replyCapability =
    ActionCapabilities.tryCreate 1 [ ActionCapability.Reply ] |> requireOk

let private eventId = EventId.derive [ "transition-event" ] |> requireOk
let private threadId = ThreadId.derive [ "transition-thread" ] |> requireOk
let private goalId = GoalId.derive [ "existing-goal" ] |> requireOk
let private memoryId = MemoryItemId.derive [ "existing-memory" ] |> requireOk
let private historyId = HistoryId.derive [ "retained-history" ] |> requireOk

let private evidence =
    Evidence.tryCreate 2 [ EvidenceRef.Event eventId ] |> requireOk

let private memoryBody value =
    MemoryBody.create (content value) evidence MemoryKind.Observation

let private source = EventSource.tryCreate "stdin" "terminal" None |> requireOk

let private event =
    AgentEvent.tryAdmit contentLimits eventId threadId source EventKind.Input [ exact "work" |> AgentContent.Text ]
    |> requireOk

let private initialState limits =
    let profile = Profile.create Revision.initial (content "profile")
    let goal = Goal.create goalId Revision.initial (content "goal") GoalStatus.Active

    let memory =
        Memory.create memoryId Revision.initial (memoryBody "memory") MemoryPin.Unpinned

    CurrentViews.tryCreate limits profile [ goal ] [ memory ] |> requireOk

let private contextRead target revision = ContextRead.create target revision

let private read target revision =
    contextRead (ContextCurrentRef.State target) revision

let private reads values =
    ContextReadSet.tryCreate 12 values |> requireOk

let private extendReads additional current =
    ContextReadSet.tryCreate
        12
        ((ContextReadSet.values current
          |> List.map (fun (target, revision) -> ContextRead.create target revision))
         @ additional)
    |> requireOk

let private allReads =
    reads
        [ read CurrentStateRef.Profile Revision.initial
          read (CurrentStateRef.Goal goalId) Revision.initial
          read (CurrentStateRef.Memory memoryId) Revision.initial
          contextRead (ContextCurrentRef.Thread threadId) Revision.initial
          contextRead (ContextCurrentRef.Capabilities threadId) Revision.initial ]

let private requiredReads =
    reads
        [ read CurrentStateRef.Profile Revision.initial
          read (CurrentStateRef.Goal goalId) Revision.initial
          contextRead (ContextCurrentRef.Thread threadId) Revision.initial
          contextRead (ContextCurrentRef.Capabilities threadId) Revision.initial ]

let private named value change =
    NamedStateChange.create (name value) change

let private proposal changes actions =
    Proposal.tryCreate proposalLimits changes actions |> requireOk

let ``proposal validation bounds names changes actions and cardinality`` () =
    Expect.isError (ProposalItemName.tryCreate "") "a state change requires a non-blank local name"
    Expect.isError (ProposalItemName.tryCreate (String.replicate 65 "x")) "local names have a hard byte bound"

    let replace =
        named "profile" (StateChange.ReplaceProfile(Revision.initial, content "next"))

    Expect.isError
        (Proposal.tryCreate
            { proposalLimits with
                maxStateChanges = 0 }
            [ replace ]
            [])
        "state changes stop at the configured bound"

    Expect.isError
        (Proposal.tryCreate { proposalLimits with maxActions = 0 } [] [ ActionIntent.Reply(content "reply") ])
        "actions stop at the configured bound"

    Expect.isError
        (Proposal.tryCreate
            proposalLimits
            []
            [ ActionIntent.Reply(content "first"); ActionIntent.Reply(content "second") ])
        "one proposal cannot contain two replies"

    Expect.isError
        (Proposal.tryCreate
            proposalLimits
            []
            [ ActionIntent.InternalContinuation(content "first")
              ActionIntent.InternalContinuation(content "second") ])
        "one proposal cannot contain two internal continuations"

let ``transition accepts only currently offered action capabilities`` () =
    Expect.isError (ActionCapabilities.tryCreate -1 []) "a negative capability limit is invalid"

    Expect.isError
        (ActionCapabilities.tryCreate 2 [ ActionCapability.Reply; ActionCapability.Reply ])
        "a capability is offered once"

    let state = initialState stateLimits
    let replyProposal = proposal [] [ ActionIntent.Reply(content "reply") ]

    match Transition.validate stateLimits state allReads event allReads noActionCapabilities replyProposal with
    | Error(TransitionError.UnavailableAction ActionCapability.Reply) -> ()
    | result -> failtestf "expected an unavailable-reply rejection, got %A" result

    let otherContract =
        ToolContractKey.create (nonBlank "search") (ContentDigest.compute 1L [| 3uy |] |> requireOk)

    let toolProposal =
        proposal [] [ ActionIntent.ToolCall(ToolRequest.create otherContract (content "query")) ]

    let offeredTool =
        ActionCapabilities.tryCreate 1 [ ActionCapability.Tool toolContract ]
        |> requireOk

    match Transition.validate stateLimits state allReads event allReads offeredTool toolProposal with
    | Error(TransitionError.UnavailableAction(ActionCapability.Tool actual)) ->
        Expect.equal actual otherContract "the exact unavailable contract is reported"
    | result -> failtestf "expected an unavailable-tool rejection, got %A" result

let ``proposal rejects duplicate names and duplicate current-value mutations`` () =
    let revised = StateChange.ReviseGoal(goalId, Revision.initial, content "revised")

    let deferred =
        StateChange.ChangeGoalStatus(goalId, Revision.initial, GoalStatus.Deferred(nonBlank "wait"))

    Expect.isError
        (Proposal.tryCreate
            proposalLimits
            [ named "same" revised; named "same" (StateChange.CreateGoal(content "new")) ]
            [])
        "proposal-local names are unique"

    Expect.isError
        (Proposal.tryCreate proposalLimits [ named "revise" revised; named "defer" deferred ] [])
        "one current goal cannot be changed twice"

    let target = HistoryRetention.create historyId Revision.initial
    let first = RetentionChange.tryCreate 2 [ target ] |> requireOk
    let second = RetentionChange.tryCreate 2 [ target ] |> requireOk

    Expect.isError
        (Proposal.tryCreate
            proposalLimits
            [ named "first-retention" (StateChange.RetireHistoryDetail first)
              named "second-retention" (StateChange.RetireHistoryDetail second) ]
            [])
        "overlapping retention changes cannot retire the same detail twice"

let ``read sets are bounded and contain one revision per current value`` () =
    let profileRead = read CurrentStateRef.Profile Revision.initial

    Expect.isError (ContextReadSet.tryCreate -1 []) "a negative read-set limit is invalid"
    Expect.isError (ContextReadSet.tryCreate 0 [ profileRead ]) "the read set has a hard count bound"

    Expect.isError
        (ContextReadSet.tryCreate 2 [ profileRead; profileRead ])
        "one current value has one recorded revision"

let ``current views reject duplicate identities and excess values`` () =
    let profile = Profile.create Revision.initial (content "profile")
    let goal = Goal.create goalId Revision.initial (content "goal") GoalStatus.Active

    let memory =
        Memory.create memoryId Revision.initial (memoryBody "memory") MemoryPin.Unpinned

    Expect.isError
        (CurrentViews.tryCreate stateLimits profile [ goal; goal ] [ memory ])
        "duplicate goal identities cannot enter current state"

    Expect.isError
        (CurrentViews.tryCreate { stateLimits with maxMemoryItems = 0 } profile [ goal ] [ memory ])
        "current memory count is bounded"

let ``a valid transition applies all changes and assigns stable runtime identities`` () =
    let state = initialState stateLimits

    let toolRequest = ToolRequest.create toolContract (content "query")

    let proposed =
        proposal
            [ named "profile" (StateChange.ReplaceProfile(Revision.initial, content "new profile"))
              named "revise-goal" (StateChange.ReviseGoal(goalId, Revision.initial, content "new goal"))
              named "new-goal" (StateChange.CreateGoal(content "created goal"))
              named "revise-memory" (StateChange.ReviseMemory(memoryId, Revision.initial, memoryBody "new memory"))
              named "new-memory" (StateChange.CreateMemory(memoryBody "created memory", MemoryPin.Pinned)) ]
            [ ActionIntent.ToolCall toolRequest
              ActionIntent.Reply(content "reply")
              ActionIntent.InternalContinuation(content "continue") ]

    let accepted =
        Transition.validate stateLimits state allReads event allReads allActionCapabilities proposed
        |> requireOk

    let repeated =
        Transition.validate stateLimits state allReads event allReads allActionCapabilities proposed
        |> requireOk

    let next = ValidatedTransition.nextViews accepted

    Expect.equal (ValidatedTransition.event accepted) eventId "one transition accepts its one triggering event"
    Expect.equal (Profile.revision (CurrentViews.profile next) |> Revision.toInt64) 1L "profile revision advances once"

    Expect.equal
        (Goal.revision (CurrentViews.findGoal goalId next |> Option.get)
         |> Revision.toInt64)
        1L
        "goal revision advances once"

    Expect.equal
        (Memory.revision (CurrentViews.findMemory memoryId next |> Option.get)
         |> Revision.toInt64)
        1L
        "memory revision advances once"

    Expect.equal (CurrentViews.goals next |> List.length) 2 "the runtime-assigned goal joins current state"
    Expect.equal (CurrentViews.memories next |> List.length) 2 "the runtime-assigned memory joins current state"

    Expect.equal
        (ValidatedTransition.changes accepted)
        (ValidatedTransition.changes repeated)
        "new state identities are deterministic for the durable event and local names"

    let actions = ValidatedTransition.actions accepted

    Expect.equal
        (actions |> List.map ValidatedAction.order)
        [ 0; 1; 2 ]
        "action order is retained only as a stable tie-break"

    Expect.equal
        (actions |> List.map ValidatedAction.thread |> List.distinct)
        [ threadId ]
        "every action remains in the event thread"

    Expect.equal
        (actions |> List.map ValidatedAction.id |> Set.ofList |> Set.count)
        3
        "the runtime assigns one identity per action"

    Expect.equal
        (Profile.content (CurrentViews.profile state))
        (content "profile")
        "pure validation never mutates its input state"

let ``stale reads reject the whole proposal`` () =
    let state = initialState stateLimits
    let stale = Revision.next Revision.initial |> requireOk

    let staleReads =
        reads
            [ read CurrentStateRef.Profile stale
              read (CurrentStateRef.Goal goalId) Revision.initial
              contextRead (ContextCurrentRef.Thread threadId) Revision.initial
              contextRead (ContextCurrentRef.Capabilities threadId) Revision.initial ]

    match Transition.validate stateLimits state allReads event staleReads noActionCapabilities (proposal [] []) with
    | Error(TransitionError.StaleRead(ContextCurrentRef.State CurrentStateRef.Profile, expected, Some actual)) ->
        Expect.equal expected stale "the recorded revision is reported"
        Expect.equal actual Revision.initial "the current revision is reported"
    | result -> failtestf "expected a typed stale-read rejection, got %A" result

    let historyTarget = HistoryRetention.create historyId Revision.initial

    let historyProposal =
        proposal
            [ named
                  "retire-stale-history"
                  (StateChange.RetireHistoryDetail(RetentionChange.tryCreate 1 [ historyTarget ] |> requireOk)) ]
            []

    let recordedHistory =
        allReads
        |> extendReads [ read (CurrentStateRef.History historyId) Revision.initial ]

    let currentHistory =
        allReads |> extendReads [ read (CurrentStateRef.History historyId) stale ]

    match
        Transition.validate stateLimits state currentHistory event recordedHistory noActionCapabilities historyProposal
    with
    | Error(TransitionError.StaleRead(ContextCurrentRef.State(CurrentStateRef.History actual), expected, Some current)) ->
        Expect.equal actual historyId "the retired detail is the stale current value"
        Expect.equal expected Revision.initial "the model read the earlier history revision"
        Expect.equal current stale "the commit sees the advanced history revision"
    | result -> failtestf "expected stale history detail to reject, got %A" result

let ``transitions require the profile and complete current goal identity set`` () =
    let state = initialState stateLimits
    let profileOnly = reads [ read CurrentStateRef.Profile Revision.initial ]

    match Transition.validate stateLimits state allReads event profileOnly noActionCapabilities (proposal [] []) with
    | Error(TransitionError.IncompleteReadSet(ContextCurrentRef.State(CurrentStateRef.Goal actual))) ->
        Expect.equal actual goalId "the omitted current goal is explicit"
    | result -> failtestf "expected an incomplete-read-set rejection, got %A" result

    let stateOnly =
        reads
            [ read CurrentStateRef.Profile Revision.initial
              read (CurrentStateRef.Goal goalId) Revision.initial ]

    match Transition.validate stateLimits state allReads event stateOnly noActionCapabilities (proposal [] []) with
    | Error(TransitionError.IncompleteReadSet(ContextCurrentRef.Thread actual)) ->
        Expect.equal actual threadId "the thread snapshot is mandatory"
    | result -> failtestf "expected a missing-thread rejection, got %A" result

    let withoutCapabilities =
        stateOnly
        |> extendReads [ contextRead (ContextCurrentRef.Thread threadId) Revision.initial ]

    match
        Transition.validate stateLimits state allReads event withoutCapabilities noActionCapabilities (proposal [] [])
    with
    | Error(TransitionError.IncompleteReadSet(ContextCurrentRef.Capabilities actual)) ->
        Expect.equal actual threadId "the capability snapshot is mandatory"
    | result -> failtestf "expected a missing-capabilities rejection, got %A" result

let ``blind and mismatched expected revisions reject before applying changes`` () =
    let state = initialState stateLimits
    let revised = memoryBody "should not apply"

    let blindProposal =
        proposal [ named "blind" (StateChange.ReviseMemory(memoryId, Revision.initial, revised)) ] []

    match Transition.validate stateLimits state allReads event requiredReads noActionCapabilities blindProposal with
    | Error(TransitionError.BlindMutation(ContextCurrentRef.State(CurrentStateRef.Memory actual))) ->
        Expect.equal actual memoryId "the blind target is explicit"
    | result -> failtestf "expected a blind-mutation rejection, got %A" result

    let blindRetention =
        HistoryRetention.create historyId Revision.initial
        |> List.singleton
        |> RetentionChange.tryCreate 1
        |> requireOk
        |> StateChange.RetireHistoryDetail
        |> named "blind-retention"
        |> List.singleton
        |> fun changes -> proposal changes []

    match Transition.validate stateLimits state allReads event allReads noActionCapabilities blindRetention with
    | Error(TransitionError.BlindMutation(ContextCurrentRef.State(CurrentStateRef.History actual))) ->
        Expect.equal actual historyId "history retirement cannot bypass its recorded revision"
    | result -> failtestf "expected blind history retirement to reject, got %A" result

    let wrong = Revision.next Revision.initial |> requireOk

    let mismatch =
        proposal [ named "mismatch" (StateChange.ReviseGoal(goalId, wrong, content "should not apply")) ] []

    match Transition.validate stateLimits state allReads event allReads noActionCapabilities mismatch with
    | Error(TransitionError.ExpectedRevisionMismatch(ContextCurrentRef.State(CurrentStateRef.Goal actual),
                                                     readRevision,
                                                     expectedRevision)) ->
        Expect.equal actual goalId "the mismatched goal is explicit"
        Expect.equal readRevision Revision.initial "the runtime keeps the recorded read revision"
        Expect.equal expectedRevision wrong "the model-supplied expected revision is explicit"
    | result -> failtestf "expected an expected-revision rejection, got %A" result

let ``revision exhaustion and state capacity reject atomically`` () =
    let exhaustedRevision = Revision.tryCreate System.Int64.MaxValue |> requireOk
    let exhaustedProfile = Profile.create exhaustedRevision (content "profile")

    let exhaustedState =
        CurrentViews.tryCreate stateLimits exhaustedProfile [] [] |> requireOk

    let exhaustedReads =
        reads
            [ read CurrentStateRef.Profile exhaustedRevision
              contextRead (ContextCurrentRef.Thread threadId) Revision.initial
              contextRead (ContextCurrentRef.Capabilities threadId) Revision.initial ]

    let replacement =
        proposal [ named "profile" (StateChange.ReplaceProfile(exhaustedRevision, content "replacement")) ] []

    Expect.isError
        (Transition.validate
            stateLimits
            exhaustedState
            exhaustedReads
            event
            exhaustedReads
            noActionCapabilities
            replacement)
        "a revision cannot wrap while applying an otherwise valid proposal"

    let fullState = initialState { stateLimits with maxGoals = 1 }

    let createGoal =
        proposal [ named "new-goal" (StateChange.CreateGoal(content "overflow")) ] []

    Expect.isError
        (Transition.validate
            { stateLimits with maxGoals = 1 }
            fullState
            allReads
            event
            allReads
            noActionCapabilities
            createGoal)
        "a transition cannot exceed the current-state capacity"

    Expect.equal (CurrentViews.goals fullState |> List.length) 1 "a failed transition leaves the original state intact"

let ``state-change set validity does not depend on proposal order`` () =
    let oneMemory = { stateLimits with maxMemoryItems = 1 }
    let state = initialState oneMemory

    let create =
        named "replacement" (StateChange.CreateMemory(memoryBody "replacement", MemoryPin.Unpinned))

    let retire =
        named "retire-old" (StateChange.RetireMemory(memoryId, Revision.initial))

    let createFirst = proposal [ create; retire ] []
    let retireFirst = proposal [ retire; create ] []

    let firstResult =
        Transition.validate oneMemory state allReads event allReads noActionCapabilities createFirst
        |> requireOk

    let secondResult =
        Transition.validate oneMemory state allReads event allReads noActionCapabilities retireFirst
        |> requireOk

    let memoryIds transition =
        transition
        |> ValidatedTransition.nextViews
        |> CurrentViews.memories
        |> List.map Memory.id

    Expect.equal (memoryIds firstResult) (memoryIds secondResult) "the same named change set has the same next state"
    Expect.equal (memoryIds firstResult |> List.length) 1 "retire plus create respects the final memory bound"

let ``new identities remain fresh against the starting state`` () =
    let localName = "replacement"

    let collidingId =
        MemoryItemId.derive [ EventId.toText eventId; localName ] |> requireOk

    let profile = Profile.create Revision.initial (content "profile")
    let goal = Goal.create goalId Revision.initial (content "goal") GoalStatus.Active

    let colliding =
        Memory.create collidingId Revision.initial (memoryBody "old") MemoryPin.Unpinned

    let limits = { stateLimits with maxMemoryItems = 1 }

    let state =
        CurrentViews.tryCreate limits profile [ goal ] [ colliding ] |> requireOk

    let collisionReads =
        reads
            [ read CurrentStateRef.Profile Revision.initial
              read (CurrentStateRef.Goal goalId) Revision.initial
              read (CurrentStateRef.Memory collidingId) Revision.initial
              contextRead (ContextCurrentRef.Thread threadId) Revision.initial
              contextRead (ContextCurrentRef.Capabilities threadId) Revision.initial ]

    let proposed =
        proposal
            [ named "retire-old" (StateChange.RetireMemory(collidingId, Revision.initial))
              named localName (StateChange.CreateMemory(memoryBody "new", MemoryPin.Unpinned)) ]
            []

    match Transition.validate limits state collisionReads event collisionReads noActionCapabilities proposed with
    | Error(TransitionError.IdentityCollision(StateMutationTarget.Memory actual)) ->
        Expect.equal actual collidingId "retiring an item does not make its durable identity fresh"
    | result -> failtestf "expected a fresh-identity rejection, got %A" result

let ``remaining legal state changes produce explicit applied records`` () =
    let state = initialState stateLimits

    let statusProposal =
        proposal
            [ named
                  "defer-goal"
                  (StateChange.ChangeGoalStatus(goalId, Revision.initial, GoalStatus.Deferred(nonBlank "waiting"))) ]
            []

    let statusTransition =
        Transition.validate stateLimits state allReads event allReads noActionCapabilities statusProposal
        |> requireOk

    let changedGoal =
        statusTransition
        |> ValidatedTransition.nextViews
        |> CurrentViews.findGoal goalId
        |> Option.get

    Expect.equal
        (Goal.status changedGoal)
        (GoalStatus.Deferred(nonBlank "waiting"))
        "status changes preserve their judgment"

    let pinProposal =
        proposal [ named "pin-memory" (StateChange.SetMemoryPin(memoryId, Revision.initial, MemoryPin.Pinned)) ] []

    let pinTransition =
        Transition.validate stateLimits state allReads event allReads noActionCapabilities pinProposal
        |> requireOk

    let pinned =
        pinTransition
        |> ValidatedTransition.nextViews
        |> CurrentViews.findMemory memoryId
        |> Option.get

    Expect.equal (Memory.pin pinned) MemoryPin.Pinned "pin changes produce a revised current memory"

    let retireProposal =
        proposal [ named "retire-memory" (StateChange.RetireMemory(memoryId, Revision.initial)) ] []

    let retired =
        Transition.validate stateLimits state allReads event allReads noActionCapabilities retireProposal
        |> requireOk

    Expect.isNone
        (retired |> ValidatedTransition.nextViews |> CurrentViews.findMemory memoryId)
        "retirement removes the current view"

    match
        retired
        |> ValidatedTransition.changes
        |> List.exactlyOne
        |> AppliedStateChange.change
    with
    | AppliedChange.MemoryRetired(actual, resultingRevision) ->
        Expect.equal actual memoryId "the applied retirement names its memory"
        Expect.equal (Revision.toInt64 resultingRevision) 1L "the retirement advances its final revision"
    | change -> failtestf "expected an applied memory retirement, got %A" change

    let retentionTarget = HistoryRetention.create historyId Revision.initial
    let retention = RetentionChange.tryCreate 1 [ retentionTarget ] |> requireOk

    let retentionReads =
        allReads
        |> extendReads [ read (CurrentStateRef.History historyId) Revision.initial ]

    let retentionProposal =
        proposal [ named "retire-detail" (StateChange.RetireHistoryDetail retention) ] []

    let retained =
        Transition.validate stateLimits state retentionReads event retentionReads noActionCapabilities retentionProposal
        |> requireOk

    match
        retained
        |> ValidatedTransition.changes
        |> List.exactlyOne
        |> AppliedStateChange.change
    with
    | AppliedChange.HistoryDetailRetired [ actual ] ->
        Expect.equal (RetiredHistoryDetail.id actual) historyId "history retirement remains explicit"

        Expect.equal
            (RetiredHistoryDetail.revision actual |> Revision.toInt64)
            1L
            "retirement advances the detail revision"
    | change -> failtestf "expected an applied history retirement, got %A" change

let ``runtime identity assignment is deterministic for arbitrary event identities`` (seed: int64) =
    let seedText = seed.ToString(CultureInfo.InvariantCulture)
    let propertyEventId = EventId.derive [ "property-event"; seedText ] |> requireOk
    let propertyThreadId = ThreadId.derive [ "property-thread"; seedText ] |> requireOk

    let propertyEvent =
        AgentEvent.tryAdmit contentLimits propertyEventId propertyThreadId source EventKind.Input []
        |> requireOk

    let propertyState =
        CurrentViews.tryCreate stateLimits (Profile.create Revision.initial (content "profile")) [] []
        |> requireOk

    let propertyReads =
        reads
            [ read CurrentStateRef.Profile Revision.initial
              contextRead (ContextCurrentRef.Thread propertyThreadId) Revision.initial
              contextRead (ContextCurrentRef.Capabilities propertyThreadId) Revision.initial ]

    let propertyProposal =
        proposal
            [ named "created-goal" (StateChange.CreateGoal(content "goal")) ]
            [ ActionIntent.Reply(content "reply") ]

    let first =
        Transition.validate
            stateLimits
            propertyState
            propertyReads
            propertyEvent
            propertyReads
            replyCapability
            propertyProposal
        |> requireOk

    let second =
        Transition.validate
            stateLimits
            propertyState
            propertyReads
            propertyEvent
            propertyReads
            replyCapability
            propertyProposal
        |> requireOk

    ValidatedTransition.event first = propertyEventId
    && ValidatedTransition.changes first = ValidatedTransition.changes second
    && (ValidatedTransition.actions first |> List.map ValidatedAction.id) = (ValidatedTransition.actions second
                                                                             |> List.map ValidatedAction.id)

let tests =
    testList
        "Galatea.Core.TransitionTests"
        [ testList
              "unit"
              [ testCase
                    "proposal validation bounds names changes actions and cardinality"
                    ``proposal validation bounds names changes actions and cardinality``
                testCase
                    "transition accepts only currently offered action capabilities"
                    ``transition accepts only currently offered action capabilities``
                testCase
                    "proposal rejects duplicate names and duplicate current-value mutations"
                    ``proposal rejects duplicate names and duplicate current-value mutations``
                testCase
                    "read sets are bounded and contain one revision per current value"
                    ``read sets are bounded and contain one revision per current value``
                testCase
                    "current views reject duplicate identities and excess values"
                    ``current views reject duplicate identities and excess values``
                testCase
                    "a valid transition applies all changes and assigns stable runtime identities"
                    ``a valid transition applies all changes and assigns stable runtime identities``
                testCase "stale reads reject the whole proposal" ``stale reads reject the whole proposal``
                testCase
                    "transitions require the profile and complete current goal identity set"
                    ``transitions require the profile and complete current goal identity set``
                testCase
                    "blind and mismatched expected revisions reject before applying changes"
                    ``blind and mismatched expected revisions reject before applying changes``
                testCase
                    "revision exhaustion and state capacity reject atomically"
                    ``revision exhaustion and state capacity reject atomically``
                testCase
                    "state-change set validity does not depend on proposal order"
                    ``state-change set validity does not depend on proposal order``
                testCase
                    "new identities remain fresh against the starting state"
                    ``new identities remain fresh against the starting state``
                testCase
                    "remaining legal state changes produce explicit applied records"
                    ``remaining legal state changes produce explicit applied records``
                testPropertyWithConfig
                    fsConfig
                    "runtime identity assignment is deterministic for arbitrary event identities"
                    ``runtime identity assignment is deterministic for arbitrary event identities`` ] ]
