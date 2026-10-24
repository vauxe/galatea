module Galatea.Core.GoalTests

open Expecto

let private ok =
    function
    | Ok value -> value
    | Error error -> failtestf "%A" error

let private text value = ExactText.tryCreate 4096L value |> ok

let private goal =
    { revision = 1L
      source = EntryId.derive [ "goal" ] |> ok
      definition = { objective = text "Produce the artifact." }
      state = GoalState.Active
      reason = text "Authorized."
      observations = []
      lastDecision = None
      continuations = 0 }

let tests =
    testList
        "goals"
        [ testList
              "unit"
              [ testCase "goals require a nonblank objective"
                <| fun () ->
                    Expect.isOk (TaskDefinition.validate goal.definition) "ordinary objective"

                    Expect.isError
                        (TaskDefinition.validate
                            { goal.definition with
                                objective = text " " })
                        "blank objective"

                testCase "every decision requires a reason and an open goal"
                <| fun () ->
                    for action in [ GoalAction.Wait; GoalAction.Complete; GoalAction.Fail ] do
                        let decision =
                            { action = action
                              reason = text "Observed outcome."
                              observations = [] }

                        Expect.isOk (Goal.validateDecision goal decision) "open goal"
                        Expect.isError (Goal.validateDecision goal { decision with reason = text " " }) "blank reason"

                        for state in [ GoalState.Completed; GoalState.Failed; GoalState.Cancelled ] do
                            Expect.isError (Goal.validateDecision { goal with state = state } decision) "terminal goal"
                testCase "resume wakes waiting goals without reviving terminal goals"
                <| fun () ->
                    let reason = text "New guidance."

                    Expect.equal
                        (Goal.resume reason { goal with state = GoalState.Waiting }).state
                        GoalState.Active
                        "waiting wakes"

                    for state in [ GoalState.Completed; GoalState.Failed; GoalState.Cancelled ] do
                        let ended = { goal with state = state }
                        Expect.equal (Goal.resume reason ended) ended "terminal remains terminal"
                testCase "observations do not become waiting dependencies or completion certificates"
                <| fun () ->
                    let observations = [ CallId.derive [ "observation" ] |> ok ]

                    for action in [ GoalAction.Wait; GoalAction.Complete; GoalAction.Fail ] do
                        Expect.isOk
                            (Goal.validateDecision
                                goal
                                { action = action
                                  reason = text "My judgment."
                                  observations = observations })
                            "Runtime separately checks source visibility" ] ]
