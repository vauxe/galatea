module Galatea.Core.GoalTests

open Expecto

let private ok =
    function
    | Ok value -> value
    | Error error -> failtestf "%A" error

let private text value = ExactText.tryCreate 4096L value |> ok

let private version value =
    ContentDigest.compute (Utf8.encode value)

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
      versions = Map.empty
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
                testCase "completion requires passing evidence for the exact output and its latest check"
                <| fun () ->
                    let output = version "artifact A"

                    let pass =
                        { call = call "pass"
                          position = 1L
                          requirement = "tests"
                          version = Some output
                          verdict = CheckVerdict.Pass }

                    let complete =
                        decision (GoalAction.Complete(Map.ofList [ "tests", output ], [ pass.call ]))

                    let validate evidence decision =
                        Goals.validateDecision goal evidence Set.empty decision

                    Expect.isOk (validate [ pass ] complete) "matching evidence passes"
                    Expect.isError (validate [] complete) "missing evidence"

                    Expect.isError
                        (validate [ { pass with version = None } ] complete)
                        "pass cannot omit the input version"

                    Expect.isError
                        (validate
                            [ pass
                              { pass with
                                  call = call "unversioned"
                                  position = 2L
                                  version = None
                                  verdict = CheckVerdict.Unknown } ]
                            complete)
                        "an unversioned later check cannot leave an old pass in force"


                    let other =
                        { pass with
                            call = call "review"
                            requirement = "review"
                            version = Some(version "review snapshot") }

                    let combined =
                        { goal with
                            definition =
                                { goal.definition with
                                    requiredChecks = set [ "tests"; "review" ] } }

                    Expect.isOk
                        (Goals.validateDecision
                            combined
                            [ pass; other ]
                            Set.empty
                            (decision (
                                GoalAction.Complete(
                                    Map.ofList [ "tests", output; "review", other.version.Value ],
                                    [ pass.call; other.call ]
                                )
                            )))
                        "different requirements can check different exact inputs"


                    Expect.isError
                        (validate
                            [ pass ]
                            (decision (GoalAction.Complete(Map.ofList [ "tests", version "artifact B" ], [ pass.call ]))))
                        "stale artifact"

                    for verdict in [ CheckVerdict.Fail; CheckVerdict.Unknown ] do
                        Expect.isError
                            (validate [ { pass with verdict = verdict } ] complete)
                            "failure and uncertainty cannot support success"

                        Expect.isError
                            (validate
                                [ pass
                                  { pass with
                                      call = call "later"
                                      position = 2L
                                      verdict = verdict } ]
                                complete)
                            "an earlier pass cannot hide a later result"
                testCase "completion and failure may report a goal with recorded pending work"
                <| fun () ->
                    let pending = call "pending"

                    let ordinary =
                        { goal with
                            definition =
                                { goal.definition with
                                    requiredChecks = Set.empty } }

                    let complete = decision (GoalAction.Complete(Map.empty, []))

                    Expect.isOk
                        (Goals.validateDecision ordinary [] (set [ pending ]) complete)
                        "the working model determines whether observed pending work belongs to its completed goal"

                    Expect.isOk
                        (Goals.validateDecision ordinary [] (set [ pending ]) (decision GoalAction.Fail))
                        "failure can report unfinished work"

                    Expect.isOk
                        (Goals.validateDecision ordinary [] Set.empty complete)
                        "completion without required checks is allowed but unverified"
                testCase "waiting names pending Calls and retains a required reason"
                <| fun () ->
                    let pending = call "pending"
                    let validate = Goals.validateDecision goal [] (set [ pending ])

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
                            (Goals.validateDecision { goal with state = state } [] Set.empty (decision GoalAction.Fail))
                            "ended goals stay ended" ] ]
