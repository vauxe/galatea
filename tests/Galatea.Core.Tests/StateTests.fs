module Galatea.Core.StateTests

open Expecto
open Galatea.Core

let private requireOk =
    function
    | Ok value -> value
    | Error error -> failtestf "expected valid state value: %A" error

let private contentLimits: ContentLimits =
    { maxParts = 2
      maxInlineUtf8Bytes = 128L
      maxReferencedBytes = 128L
      maxPreviewUtf8Bytes = 64L }

let private content value =
    [ ExactText.tryCreate 128L value |> requireOk |> ContentPart.Text ]
    |> AgentContent.tryCreate contentLimits
    |> requireOk

let private nonBlank value =
    ExactText.tryCreate 128L value
    |> requireOk
    |> NonBlankText.tryCreate
    |> requireOk

let private eventId = EventId.derive [ "state-event" ] |> requireOk
let private historyId = HistoryId.ofEvent eventId
let private goalId = GoalId.derive [ "state-goal" ] |> requireOk
let private memoryId = MemoryItemId.derive [ "state-memory" ] |> requireOk

let private evidence =
    Evidence.tryCreate 2 [ EvidenceRef.Event eventId; EvidenceRef.History historyId ]
    |> requireOk

let private memoryBody kind =
    MemoryBody.create (content "remember this") evidence kind

let ``evidence is finite non-empty and unique`` () =
    Expect.isError (Evidence.tryCreate 0 []) "the bound must admit at least one reference"
    Expect.isError (Evidence.tryCreate 2 []) "memory evidence cannot be empty"

    Expect.isError
        (Evidence.tryCreate 2 [ EvidenceRef.Event eventId; EvidenceRef.Event eventId ])
        "one fact is not counted twice"

    Expect.equal
        (Evidence.references evidence)
        [ EvidenceRef.Event eventId; EvidenceRef.History historyId ]
        "valid evidence retains its order"

let ``goal status carries its reason and completion evidence`` () =
    let reason = nonBlank "verified"
    let completed = GoalStatus.Completed(reason, evidence)

    match completed with
    | GoalStatus.Completed(actualReason, actualEvidence) ->
        Expect.equal actualReason reason "completed goals explain why"
        Expect.equal actualEvidence evidence "completed goals cite evidence"
    | status -> failtestf "unexpected goal status: %A" status

let ``current views retain typed values and enforce collection bounds`` () =
    let profile = Profile.create (content "profile")
    let goal = Goal.create goalId (content "goal") GoalStatus.Active

    let memory =
        Memory.create memoryId (memoryBody MemoryKind.Observation) MemoryPin.Pinned

    let limits: CurrentViewLimits = { maxGoals = 1; maxMemoryItems = 1 }

    let views = CurrentViews.tryCreate limits profile [ goal ] [ memory ] |> requireOk

    Expect.equal (CurrentViews.profile views) profile "the profile is exact"
    Expect.equal (CurrentViews.findGoal goalId views) (Some goal) "goals retain runtime identity"
    Expect.equal (CurrentViews.findMemory memoryId views) (Some memory) "memories retain runtime identity"
    Expect.equal (CurrentViews.validate limits views) (Ok()) "the persisted view satisfies its configured bounds"
    Expect.isError (CurrentViews.tryCreate limits profile [ goal; goal ] [ memory ]) "goal identities are unique"
    Expect.isError (CurrentViews.tryCreate limits profile [ goal ] [ memory; memory ]) "memory identities are unique"

    Expect.isError
        (CurrentViews.tryCreate { limits with maxGoals = 0 } profile [ goal ] [ memory ])
        "goal count is bounded"

    for terminal in
        [ GoalStatus.Completed(nonBlank "done", evidence)
          GoalStatus.Retired(nonBlank "obsolete") ] do
        let historical = Goal.create goalId (content "historical goal") terminal

        Expect.isError
            (CurrentViews.tryCreate limits profile [ historical ] [ memory ])
            "terminal goals belong to causal history"

    Expect.isError
        (CurrentViews.validate { limits with maxGoals = 0 } views)
        "a persisted view is checked against the active bound"

let ``memory metadata keeps epistemic meaning explicit`` () =
    let confidence = Confidence.tryCreate 0.75M |> requireOk
    let uncertainty = nonBlank "source may be incomplete"

    let inference =
        MemoryKind.Inference
            { confidence = confidence
              uncertainty = uncertainty }

    let summary =
        MemoryKind.Summary
            { scope = nonBlank "current thread"
              knownOmissions = nonBlank "older tool output" }

    Expect.isError (Confidence.tryCreate -0.01M) "confidence has a lower bound"
    Expect.isError (Confidence.tryCreate 1.01M) "confidence has an upper bound"
    Expect.equal (MemoryBody.kind (memoryBody inference)) inference "inference metadata is retained"
    Expect.equal (MemoryBody.kind (memoryBody summary)) summary "summary metadata is retained"

let tests =
    testList
        "Galatea.Core.StateTests"
        [ testList
              "unit"
              [ testCase "evidence is finite non-empty and unique" ``evidence is finite non-empty and unique``
                testCase
                    "goal status carries its reason and completion evidence"
                    ``goal status carries its reason and completion evidence``
                testCase
                    "current views retain typed values and enforce collection bounds"
                    ``current views retain typed values and enforce collection bounds``
                testCase
                    "memory metadata keeps epistemic meaning explicit"
                    ``memory metadata keeps epistemic meaning explicit`` ] ]
