module Galatea.Core.DecisionTests

open Expecto
open Galatea.Core

let private requireOk =
    function
    | Ok value -> value
    | Error error -> failtestf "expected a valid decision value: %A" error

let private contentLimits: ContentLimits =
    { maxParts = 2
      maxInlineUtf8Bytes = 64L
      maxReferencedBytes = 64L
      maxPreviewUtf8Bytes = 32L }

let private content value =
    [ ExactText.tryCreate 64L value |> requireOk |> AgentContent.Text ]
    |> StateContent.tryCreate contentLimits
    |> requireOk

let private nonBlank value =
    ExactText.tryCreate 64L value
    |> requireOk
    |> NonBlankText.tryCreate
    |> requireOk

let private goalId = GoalId.derive [ "decision-goal" ] |> requireOk

let private tool =
    ToolContractKey.create (nonBlank "search") (ContentDigest.compute 1L [| 1uy |] |> requireOk)

let ``a decision is one ordered list of effects`` () =
    let effects =
        [ Effect.ReplaceProfile(content "profile")
          Effect.CallTool(ToolRequest.create tool (content "query"))
          Effect.Reply(content "answer")
          Effect.Continue(content "continue") ]

    let decision = Decision.tryCreate { maxEffects = 4 } effects |> requireOk

    Expect.equal (Decision.effects decision) effects "state and external effects retain model order"

let ``a decision rejects conflicting effects`` () =
    let revise = Effect.ReviseGoal(goalId, content "revised")

    let defer = Effect.ChangeGoalStatus(goalId, GoalStatus.Deferred(nonBlank "waiting"))

    match Decision.tryCreate { maxEffects = 2 } [ revise; defer ] with
    | Error(DecisionError.DuplicateMutation(StateMutationTarget.Goal actual)) ->
        Expect.equal actual goalId "the conflicting current value is reported"
    | result -> failtestf "expected a duplicate-mutation rejection, got %A" result

    Expect.isError
        (Decision.tryCreate { maxEffects = 2 } [ Effect.Reply(content "first"); Effect.Reply(content "second") ])
        "one decision cannot reply twice"

    Expect.isError
        (Decision.tryCreate { maxEffects = 2 } [ Effect.Continue(content "first"); Effect.Continue(content "second") ])
        "one decision cannot request two continuations"

let ``decision size has one bound`` () =
    Expect.isError (Decision.tryCreate { maxEffects = -1 } []) "a negative effect limit is invalid"

    Expect.isError
        (Decision.tryCreate { maxEffects = 0 } [ Effect.CreateGoal(content "goal") ])
        "all effect cases share the same count bound"

let tests =
    testList
        "Galatea.Core.DecisionTests"
        [ testList
              "unit"
              [ testCase "a decision is one ordered list of effects" ``a decision is one ordered list of effects``
                testCase "a decision rejects conflicting effects" ``a decision rejects conflicting effects``
                testCase "decision size has one bound" ``decision size has one bound`` ] ]
