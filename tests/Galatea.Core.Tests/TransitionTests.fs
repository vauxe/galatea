module Galatea.Core.TransitionTests

open Expecto
open Galatea.Core

let private requireOk =
    function
    | Ok value -> value
    | Error error -> failtestf "expected valid transition value: %A" error

let private contentLimits: ContentLimits =
    { maxParts = 3
      maxInlineUtf8Bytes = 128L
      maxReferencedBytes = 128L
      maxPreviewUtf8Bytes = 64L }

let private viewLimits: CurrentViewLimits = { maxGoals = 4; maxMemoryItems = 4 }
let private decisionLimits: DecisionLimits = { maxEffects = 10 }

let private content value =
    [ ExactText.tryCreate 128L value |> requireOk |> AgentContent.Text ]
    |> StateContent.tryCreate contentLimits
    |> requireOk

let private nonBlank value =
    ExactText.tryCreate 128L value
    |> requireOk
    |> NonBlankText.tryCreate
    |> requireOk

let private eventId = EventId.derive [ "transition-event" ] |> requireOk
let private threadId = ThreadId.derive [ "transition-thread" ] |> requireOk
let private goalId = GoalId.derive [ "existing-goal" ] |> requireOk
let private memoryId = MemoryItemId.derive [ "existing-memory" ] |> requireOk

let private source = EventSource.tryCreate "stdin" "terminal" None |> requireOk

let private event =
    AgentEvent.tryAdmit
        contentLimits
        eventId
        threadId
        source
        EventKind.Input
        [ ExactText.tryCreate 128L "work" |> requireOk |> AgentContent.Text ]
    |> requireOk

let private evidence =
    Evidence.tryCreate 1 [ EvidenceRef.Event eventId ] |> requireOk

let private memoryBody value =
    MemoryBody.create (content value) evidence MemoryKind.Observation

let private initialViews () =
    CurrentViews.tryCreate
        viewLimits
        (Profile.create (content "profile"))
        [ Goal.create goalId (content "goal") GoalStatus.Active ]
        [ Memory.create memoryId (memoryBody "memory") MemoryPin.Unpinned ]
    |> requireOk

let private toolContract =
    ToolContractKey.create (nonBlank "search") (ContentDigest.compute 2L [| 1uy; 2uy |] |> requireOk)

let private capabilities values =
    EffectCapabilities.tryCreate (List.length values) values |> requireOk

let private allCapabilities =
    capabilities
        [ EffectCapability.State
          EffectCapability.Reply
          EffectCapability.Tool toolContract
          EffectCapability.Reminder
          EffectCapability.Continue ]

let private decision effects =
    Decision.tryCreate decisionLimits effects |> requireOk

let ``transition accepts only offered capabilities`` () =
    let reply = decision [ Effect.Reply(content "answer") ]
    let none = capabilities []

    match Transition.validate viewLimits (initialViews ()) event none reply with
    | Error(TransitionError.UnavailableEffect EffectCapability.Reply) -> ()
    | result -> failtestf "expected unavailable reply, got %A" result

    let otherContract =
        ToolContractKey.create (nonBlank "search") (ContentDigest.compute 1L [| 9uy |] |> requireOk)

    let call =
        decision [ Effect.CallTool(ToolRequest.create otherContract (content "query")) ]

    match
        Transition.validate
            viewLimits
            (initialViews ())
            event
            (capabilities [ EffectCapability.Tool toolContract ])
            call
    with
    | Error(TransitionError.UnavailableEffect(EffectCapability.Tool actual)) ->
        Expect.equal actual otherContract "the contract digest is part of the capability"
    | result -> failtestf "expected unavailable tool contract, got %A" result

let ``valid transition applies state once and preserves effect order`` () =
    let original = initialViews ()

    let effects =
        [ Effect.ReplaceProfile(content "new profile")
          Effect.ReviseGoal(goalId, content "new goal")
          Effect.CreateGoal(content "created goal")
          Effect.ReviseMemory(memoryId, memoryBody "new memory")
          Effect.CreateMemory(memoryBody "created memory", MemoryPin.Pinned)
          Effect.CallTool(ToolRequest.create toolContract (content "query"))
          Effect.Reply(content "answer")
          Effect.Continue(content "continue") ]

    let accepted =
        Transition.validate viewLimits original event allCapabilities (decision effects)
        |> requireOk

    let repeated =
        Transition.validate viewLimits original event allCapabilities (decision effects)
        |> requireOk

    let validated = ValidatedTransition.effects accepted
    let next = ValidatedTransition.nextViews accepted

    Expect.equal (ValidatedTransition.event accepted) eventId "the transition names its triggering event"
    Expect.equal (validated |> List.map ValidatedEffect.effect) effects "effect order is unchanged"
    Expect.equal (validated |> List.map ValidatedEffect.position) [ 0..7 ] "positions are stable"
    Expect.equal (ValidatedTransition.nextViews repeated) next "derived state identities are deterministic"
    Expect.equal (CurrentViews.goals next |> List.length) 2 "the new goal joins current state"
    Expect.equal (CurrentViews.memories next |> List.length) 2 "the new memory joins current state"

    Expect.equal
        (Profile.content (CurrentViews.profile original))
        (content "profile")
        "validation does not mutate its input"

let ``missing targets and capacity reject the whole transition`` () =
    let missingGoal = GoalId.derive [ "missing-goal" ] |> requireOk

    match
        Transition.validate
            viewLimits
            (initialViews ())
            event
            allCapabilities
            (decision [ Effect.ReviseGoal(missingGoal, content "no") ])
    with
    | Error(TransitionError.MissingGoal actual) -> Expect.equal actual missingGoal "the missing goal is explicit"
    | result -> failtestf "expected missing goal, got %A" result

    let full = initialViews ()
    let oneGoal = { viewLimits with maxGoals = 1 }

    match
        Transition.validate oneGoal full event allCapabilities (decision [ Effect.CreateGoal(content "overflow") ])
    with
    | Error(TransitionError.CurrentViewLimitExceeded CurrentViewCollection.Goals) -> ()
    | result -> failtestf "expected goal capacity rejection, got %A" result

    Expect.equal (CurrentViews.goals full |> List.length) 1 "rejected transitions leave state unchanged"

let tests =
    testList
        "Galatea.Core.TransitionTests"
        [ testList
              "unit"
              [ testCase "transition accepts only offered capabilities" ``transition accepts only offered capabilities``
                testCase
                    "valid transition applies state once and preserves effect order"
                    ``valid transition applies state once and preserves effect order``
                testCase
                    "missing targets and capacity reject the whole transition"
                    ``missing targets and capacity reject the whole transition`` ] ]
