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
let private decisionLimits: DecisionLimits = { maxActions = 10 }

let private content value =
    [ ExactText.tryCreate 128L value |> requireOk |> ContentPart.Text ]
    |> AgentContent.tryCreate contentLimits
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
        [ ExactText.tryCreate 128L "work" |> requireOk |> ContentPart.Text ]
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
    DecisionPermissions.tryCreate (List.length values) values |> requireOk

let private fingerprint =
    ContentDigest.compute 1L [| 3uy |] |> requireOk |> CapabilityFingerprint.create

let private basisWith stateTargets permissions =
    let fingerprints =
        permissions
        |> DecisionPermissions.values
        |> List.choose (function
            | DecisionPermission.Call capability -> Some(capability, fingerprint)
            | _ -> None)

    DecisionBasis.tryCreate
        16
        permissions
        decisionLimits
        (stateTargets |> List.map (fun target -> target, Revision.initial))
        fingerprints
        Revision.initial
        (ContentDigest.compute 1L [| 4uy |] |> requireOk)
        (ContentDigest.compute 1L [| 5uy |] |> requireOk)
    |> requireOk

let private basis permissions =
    basisWith
        [ StateMutationTarget.Profile
          StateMutationTarget.Goal goalId
          StateMutationTarget.Memory memoryId ]
        permissions

let private allCapabilities =
    capabilities
        [ DecisionPermission.Change StateChangeKind.Profile
          DecisionPermission.Change StateChangeKind.Goal
          DecisionPermission.Change StateChangeKind.Memory
          DecisionPermission.Call Capability.Reply
          DecisionPermission.Call(Capability.Tool toolContract)
          DecisionPermission.Call Capability.Reminder
          DecisionPermission.Continue ]

let private allBasis = basis allCapabilities

let private decision changes calls continuation =
    Decision.tryCreate decisionLimits changes calls continuation |> requireOk

let ``a basis can select no shared state`` () =
    let isolated = basisWith [] (capabilities [])
    let empty = decision [] [] None

    Expect.isOk
        (Transition.validate viewLimits (initialViews ()) event isolated empty)
        "an isolated decision need not depend on hidden shared values"

let ``transition accepts only offered capabilities`` () =
    let reply = decision [] [ CapabilityCall.Reply(content "answer") ] None
    let none = capabilities []

    match Transition.validate viewLimits (initialViews ()) event (basis none) reply with
    | Error(TransitionError.UnavailablePermission(DecisionPermission.Call Capability.Reply)) -> ()
    | result -> failtestf "expected unavailable reply, got %A" result

    let otherContract =
        ToolContractKey.create (nonBlank "search") (ContentDigest.compute 1L [| 9uy |] |> requireOk)

    let call =
        decision [] [ CapabilityCall.Tool(ToolRequest.create otherContract (content "query")) ] None

    match
        Transition.validate
            viewLimits
            (initialViews ())
            event
            (basis (capabilities [ DecisionPermission.Call(Capability.Tool toolContract) ]))
            call
    with
    | Error(TransitionError.UnavailablePermission(DecisionPermission.Call(Capability.Tool actual))) ->
        Expect.equal actual otherContract "the contract digest is part of the capability"
    | result -> failtestf "expected unavailable tool contract, got %A" result

let ``one decision cannot race two calls for the same reminder key`` () =
    let key = ReminderKey.tryCreate "daily" |> requireOk

    let conflicting =
        decision
            []
            [ CapabilityCall.ScheduleReminder(key, ReminderDue.Relative 100L, content "later")
              CapabilityCall.CancelReminder key ]
            None

    match Transition.validate viewLimits (initialViews ()) event allBasis conflicting with
    | Error(TransitionError.DuplicateReminderKey actual) ->
        Expect.equal actual key "the conflicting reminder key is identified"
    | result -> failtestf "expected duplicate reminder-key rejection, got %A" result

let ``valid transition applies state once and preserves call order`` () =
    let original = initialViews ()

    let changes =
        [ StateChange.ReplaceProfile(content "new profile")
          StateChange.ReviseGoal(goalId, content "new goal")
          StateChange.CreateGoal(content "created goal")
          StateChange.ReviseMemory(memoryId, memoryBody "new memory")
          StateChange.CreateMemory(memoryBody "created memory", MemoryPin.Pinned) ]

    let calls =
        [ CapabilityCall.Tool(ToolRequest.create toolContract (content "query"))
          CapabilityCall.Reply(content "answer") ]

    let continuation = Some(content "continue")

    let accepted =
        Transition.validate viewLimits original event allBasis (decision changes calls continuation)
        |> requireOk

    let repeated =
        Transition.validate viewLimits original event allBasis (decision changes calls continuation)
        |> requireOk

    let validatedChanges = ValidatedTransition.changes accepted
    let validatedCalls = ValidatedTransition.calls accepted
    let next = ValidatedTransition.nextViews accepted

    Expect.equal (ValidatedTransition.event accepted) eventId "the transition names its triggering event"
    Expect.equal (validatedChanges |> List.map ValidatedChange.change) changes "state-change order is unchanged"

    Expect.equal (validatedChanges |> List.map ValidatedChange.position) [ 0..4 ] "state-change positions are stable"

    Expect.equal (validatedCalls |> List.map ValidatedCall.call) calls "call order is unchanged"
    Expect.equal (validatedCalls |> List.map ValidatedCall.position) [ 0..1 ] "call positions are stable"
    Expect.equal (ValidatedTransition.continuation accepted) continuation "continuation stays separate"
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
            (basisWith
                [ StateMutationTarget.Profile
                  StateMutationTarget.Goal goalId
                  StateMutationTarget.Goal missingGoal
                  StateMutationTarget.Memory memoryId ]
                allCapabilities)
            (decision [ StateChange.ReviseGoal(missingGoal, content "no") ] [] None)
    with
    | Error(TransitionError.MissingGoal actual) -> Expect.equal actual missingGoal "the missing goal is explicit"
    | result -> failtestf "expected missing goal, got %A" result

    let full = initialViews ()
    let oneGoal = { viewLimits with maxGoals = 1 }

    match
        Transition.validate
            oneGoal
            full
            event
            allBasis
            (decision [ StateChange.CreateGoal(content "overflow") ] [] None)
    with
    | Error(TransitionError.CurrentViewLimitExceeded CurrentViewCollection.Goals) -> ()
    | result -> failtestf "expected goal capacity rejection, got %A" result

    Expect.equal (CurrentViews.goals full |> List.length) 1 "rejected transitions leave state unchanged"

let ``terminal goals release current goal capacity`` () =
    let oneGoal = { viewLimits with maxGoals = 1 }

    for terminal in
        [ GoalStatus.Completed(nonBlank "done", evidence)
          GoalStatus.Retired(nonBlank "obsolete") ] do
        let accepted =
            Transition.validate
                oneGoal
                (initialViews ())
                event
                allBasis
                (decision
                    [ StateChange.ChangeGoalStatus(goalId, terminal)
                      StateChange.CreateGoal(content "next goal") ]
                    []
                    None)
            |> requireOk

        let goals = accepted |> ValidatedTransition.nextViews |> CurrentViews.goals

        Expect.equal goals.Length 1 "only the new current goal occupies capacity"
        Expect.equal (goals |> List.exactlyOne |> Goal.status) GoalStatus.Active "the new goal is active"

let ``transition cannot mutate a value omitted from its basis`` () =
    let selected = basisWith [ StateMutationTarget.Profile ] allCapabilities

    match
        Transition.validate
            viewLimits
            (initialViews ())
            event
            selected
            (decision [ StateChange.ReviseGoal(goalId, content "hidden change") ] [] None)
    with
    | Error(TransitionError.UnselectedMutation(StateMutationTarget.Goal actual)) ->
        Expect.equal actual goalId "the omitted target is identified"
    | result -> failtestf "expected an unselected mutation, got %A" result

let tests =
    testList
        "Galatea.Core.TransitionTests"
        [ testList
              "unit"
              [ testCase "a basis can select no shared state" ``a basis can select no shared state``
                testCase "transition accepts only offered capabilities" ``transition accepts only offered capabilities``
                testCase
                    "one decision cannot race two calls for the same reminder key"
                    ``one decision cannot race two calls for the same reminder key``
                testCase
                    "valid transition applies state once and preserves call order"
                    ``valid transition applies state once and preserves call order``
                testCase
                    "missing targets and capacity reject the whole transition"
                    ``missing targets and capacity reject the whole transition``
                testCase "terminal goals release current goal capacity" ``terminal goals release current goal capacity``
                testCase
                    "transition cannot mutate a value omitted from its basis"
                    ``transition cannot mutate a value omitted from its basis`` ] ]
