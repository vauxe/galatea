module Galatea.Core.OutcomeTests

open Expecto
open Galatea.Core

let private requireOk =
    function
    | Ok value -> value
    | Error error -> failtestf "expected a valid value: %A" error

let private contentLimits: ContentLimits =
    { maxParts = 1
      maxInlineUtf8Bytes = 64L
      maxReferencedBytes = 64L
      maxPreviewUtf8Bytes = 32L }

let private content value =
    [ ExactText.tryCreate 64L value |> requireOk |> ContentPart.Text ]
    |> AgentContent.tryCreate contentLimits
    |> requireOk

let ``one outcome algebra preserves invocation meaning`` () =
    let problem = Problem.create (content "the call did not finish")
    let retry = CallOutcome.RetryAt(Instant 42L, problem)

    Expect.equal (Problem.detail problem) (content "the call did not finish") "the problem retains bounded detail"
    Expect.equal retry (CallOutcome.RetryAt(Instant 42L, problem)) "retry time and reason stay together"

let ``a problem is distinct from ordinary agent content`` () =
    Expect.notEqual typeof<Problem> typeof<AgentContent> "the type system must distinguish failures from content"

let ``attempt identity derives from its operation and number`` () =
    let operation = OperationId.derive [ "operation" ] |> requireOk
    let first = AttemptId.derive operation 1L |> requireOk
    let repeated = AttemptId.derive operation 1L |> requireOk
    let second = AttemptId.derive operation 2L |> requireOk

    Expect.equal first repeated "the same logical attempt has one identity"
    Expect.notEqual first second "different physical attempts have different identities"
    Expect.isError (AttemptId.derive operation 0L) "attempt numbers start at one"

let tests =
    testList
        "Galatea.Core.OutcomeTests"
        [ testList
              "unit"
              [ testCase
                    "one outcome algebra preserves invocation meaning"
                    ``one outcome algebra preserves invocation meaning``
                testCase
                    "a problem is distinct from ordinary agent content"
                    ``a problem is distinct from ordinary agent content``
                testCase
                    "attempt identity derives from its operation and number"
                    ``attempt identity derives from its operation and number`` ] ]
