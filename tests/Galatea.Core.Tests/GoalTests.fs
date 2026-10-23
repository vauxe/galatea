module Galatea.Core.GoalTests

open Expecto

let private ok =
    function
    | Ok value -> value
    | Error error -> failtestf "%A" error

let private text value = ExactText.tryCreate 4096L value |> ok

let private call value = CallId.derive [ value ] |> ok

let private goal =
    { revision = 1L
      source = InputId.derive [ "goal" ] |> ok
      definition =
        { objective = text "Produce the artifact."
          requiredChecks = set [ "tests" ]
          deadline = None }
      state = GoalState.Active
      reason = text "Authorized."
      evidence = []
      lastDecision = None
      waitingFor = []
      continuations = 0 }

let private decision action =
    { action = action
      reason = text "The requested work is ready." }

let tests =
    testList
        "goals"
        [ testList
              "unit"
              [ testCase "required checks must exist before a goal is admitted"
                <| fun () ->
                    Expect.isError (Goals.validateDefinition Set.empty goal.definition) "unknown check refused"
                    Expect.isOk (Goals.validateDefinition (set [ "tests" ]) goal.definition) "configured check accepted"
                testCase "verification succeeds only when every required check passes"
                <| fun () ->
                    let required = set [ "tests"; "review" ]

                    Expect.isTrue
                        (Goals.verified
                            required
                            (Map.ofList [ "tests", CheckVerdict.Pass; "review", CheckVerdict.Pass ]))
                        "all passing checks verify completion"

                    for verdict in [ CheckVerdict.Fail; CheckVerdict.Unknown ] do
                        Expect.isFalse
                            (Goals.verified required (Map.ofList [ "tests", CheckVerdict.Pass; "review", verdict ]))
                            "failure and uncertainty cannot support success"

                    Expect.isFalse
                        (Goals.verified required (Map.ofList [ "tests", CheckVerdict.Pass ]))
                        "a missing result cannot support success"

                    Expect.isTrue (Goals.verified Set.empty Map.empty) "no required checks means unverified completion"
                testCase "an open goal includes verification"
                <| fun () ->
                    Expect.isTrue
                        (Goals.isOpen
                            { goal with
                                state = GoalState.Verifying })
                        "verification is still open"
                testCase "completion and failure may report a goal with recorded pending work"
                <| fun () ->
                    let pending = call "pending"

                    let ordinary =
                        { goal with
                            definition =
                                { goal.definition with
                                    requiredChecks = Set.empty } }

                    let complete = decision GoalAction.Complete

                    Expect.isOk
                        (Goals.validateDecision ordinary (set [ pending ]) complete)
                        "the working model determines whether observed pending work belongs to its completed goal"

                    Expect.isOk
                        (Goals.validateDecision ordinary (set [ pending ]) (decision GoalAction.Fail))
                        "failure can report unfinished work"

                    Expect.isOk
                        (Goals.validateDecision ordinary Set.empty complete)
                        "completion without required checks is allowed but unverified"
                testCase "waiting names pending Calls and retains a required reason"
                <| fun () ->
                    let pending = call "pending"
                    let validate = Goals.validateDecision goal (set [ pending ])

                    Expect.isOk (validate (decision (GoalAction.Wait [ pending ]))) "wait for recorded work"
                    Expect.isOk (validate (decision (GoalAction.Wait []))) "empty calls wait for new guidance"

                    Expect.isError
                        (validate (decision (GoalAction.Wait [ call "unknown" ])))
                        "unknown or settled work cannot be a wake dependency"

                    Expect.isError
                        (validate
                            { decision (GoalAction.Wait []) with
                                reason = text "" })
                        "waiting requires an explanation"

                    for state in [ GoalState.Completed; GoalState.Failed; GoalState.Cancelled ] do
                        Expect.isError
                            (Goals.validateDecision { goal with state = state } Set.empty (decision GoalAction.Fail))
                            "ended goals stay ended" ] ]
