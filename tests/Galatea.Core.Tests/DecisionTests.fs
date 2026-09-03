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
    [ ExactText.tryCreate 64L value |> requireOk |> ContentPart.Text ]
    |> AgentContent.tryCreate contentLimits
    |> requireOk

let private nonBlank value =
    ExactText.tryCreate 64L value
    |> requireOk
    |> NonBlankText.tryCreate
    |> requireOk

let private goalId = GoalId.derive [ "decision-goal" ] |> requireOk

let private tool =
    ToolContractKey.create (nonBlank "search") (ContentDigest.compute 1L [| 1uy |] |> requireOk)

let ``a decision separates changes calls and continuation`` () =
    let changes = [ StateChange.ReplaceProfile(content "profile") ]

    let calls =
        [ CapabilityCall.Tool(ToolRequest.create tool (content "query"))
          CapabilityCall.Reply(content "answer") ]

    let continuation = Some(content "continue")

    let decision =
        Decision.tryCreate { maxActions = 4 } changes calls continuation |> requireOk

    Expect.equal (Decision.changes decision) changes "state changes retain model order"
    Expect.equal (Decision.calls decision) calls "capability calls retain model order"
    Expect.equal (Decision.continuation decision) continuation "continuation is an internal turn request"

let ``a decision rejects conflicting actions`` () =
    let revise = StateChange.ReviseGoal(goalId, content "revised")

    let defer =
        StateChange.ChangeGoalStatus(goalId, GoalStatus.Deferred(nonBlank "waiting"))

    match Decision.tryCreate { maxActions = 2 } [ revise; defer ] [] None with
    | Error(DecisionError.DuplicateMutation(StateMutationTarget.Goal actual)) ->
        Expect.equal actual goalId "the conflicting current value is reported"
    | result -> failtestf "expected a duplicate-mutation rejection, got %A" result

    Expect.isError
        (Decision.tryCreate
            { maxActions = 2 }
            []
            [ CapabilityCall.Reply(content "first")
              CapabilityCall.Reply(content "second") ]
            None)
        "one decision cannot reply twice"

let ``one decision cannot race two calls for the same reminder key`` () =
    let reminder = ReminderKey.tryCreate "daily" |> requireOk

    match
        Decision.tryCreate
            { maxActions = 2 }
            []
            [ CapabilityCall.ScheduleReminder(reminder, ReminderDue.Relative 100L, content "later")
              CapabilityCall.CancelReminder reminder ]
            None
    with
    | Error(DecisionError.DuplicateReminderKey actual) ->
        Expect.equal actual reminder "the conflicting reminder key is identified"
    | result -> failtestf "expected duplicate reminder-key rejection, got %A" result

let ``decision size has one bound`` () =
    Expect.isError (Decision.tryCreate { maxActions = -1 } [] [] None) "a negative action limit is invalid"

    Expect.isError
        (Decision.tryCreate { maxActions = 0 } [ StateChange.CreateGoal(content "goal") ] [] None)
        "all decision actions share the same count bound"

    Expect.isError
        (Decision.tryCreate { maxActions = 0 } [] [] (Some(content "continue")))
        "a continuation consumes the decision action bound"

let ``tool publication reports missing text as missing`` () =
    Expect.equal
        (ToolPublication.tryCreate 64L 64L null "description" "{}")
        (Error(ToolPublicationError.Missing ToolPublicationField.Name))
        "a missing name is not a size failure"

let tests =
    testList
        "Galatea.Core.DecisionTests"
        [ testList
              "unit"
              [ testCase
                    "a decision separates changes calls and continuation"
                    ``a decision separates changes calls and continuation``
                testCase "a decision rejects conflicting actions" ``a decision rejects conflicting actions``
                testCase
                    "one decision cannot race two calls for the same reminder key"
                    ``one decision cannot race two calls for the same reminder key``
                testCase "decision size has one bound" ``decision size has one bound``
                testCase
                    "tool publication reports missing text as missing"
                    ``tool publication reports missing text as missing`` ] ]
