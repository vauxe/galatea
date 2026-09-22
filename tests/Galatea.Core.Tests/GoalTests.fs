module Galatea.Core.GoalTests

open Expecto

let private ok =
    function
    | Ok value -> value
    | Error error -> failtestf "%A" error

let private text value = ExactText.tryCreate 4096L value |> ok

let private version value =
    ContentDigest.compute 4096L (Utf8.encode value) |> ok

let private call value = CallId.derive [ value ] |> ok

let private goal =
    { revision = 1L
      source = InputId.derive [ "goal" ] |> ok
      definition =
        { objective = text "Produce the artifact."
          requirements = set [ "tests" ]
          deadline = None }
      state = GoalState.Active
      reason = text "Authorized."
      versions = Map.empty
      evidence = []
      lastAssessment = None
      waitingFor = []
      noProgress = 0
      progressThrough = 0L }

let private decision action =
    { action = action
      reason = text "The requested work is ready."
      progress = []
      relevant = [] }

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
                        Goals.validateDecision goal evidence Set.empty Set.empty decision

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
                                    requirements = set [ "tests"; "review" ] } }

                    Expect.isOk
                        (Goals.validateDecision
                            combined
                            [ pass; other ]
                            Set.empty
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
                testCase "unfinished relevant work blocks completion but permits reporting failure"
                <| fun () ->
                    let pending = call "pending"

                    let ordinary =
                        { goal with
                            definition =
                                { goal.definition with
                                    requirements = Set.empty } }

                    let complete =
                        { decision (GoalAction.Complete(Map.empty, [])) with
                            relevant = [ pending ] }

                    Expect.isError
                        (Goals.validateDecision ordinary [] Set.empty (set [ pending ]) complete)
                        "unfinished work"

                    Expect.isOk
                        (Goals.validateDecision
                            ordinary
                            []
                            Set.empty
                            (set [ pending ])
                            { complete with
                                action = GoalAction.Fail })
                        "failure reports remain possible"

                    Expect.isOk
                        (Goals.validateDecision
                            ordinary
                            []
                            Set.empty
                            Set.empty
                            (decision (GoalAction.Complete(Map.empty, []))))
                        "completion without required checks is allowed but unverified"
                testCase "continuation and progress require an action and recorded support"
                <| fun () ->
                    Expect.isError
                        (Goals.validateDecision goal [] Set.empty Set.empty (decision (GoalAction.Continue(text ""))))
                        "empty continuation"

                    Expect.isError
                        (Goals.validateDecision
                            goal
                            []
                            Set.empty
                            Set.empty
                            { decision (GoalAction.Wait(text "User decision")) with
                                progress = [ call "invented" ] })
                        "invented progress"

                    Expect.isError
                        (Goals.validateDecision
                            { goal with
                                state = GoalState.Cancelled }
                            []
                            Set.empty
                            Set.empty
                            (decision GoalAction.Fail))
                        "ended goals stay ended" ] ]
