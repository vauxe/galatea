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
      policy = WorkPolicy.ContinueUntilAccepted
      phase = WorkPhase.Active
      reason = text "Authorized."
      lastDecision = None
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
                    Expect.isError (WorkDefinition.validate Set.empty goal.definition) "unknown check refused"
                    Expect.isOk (WorkDefinition.validate (set [ "tests" ]) goal.definition) "configured check accepted"
                testCase "verification succeeds only when every required check passes"
                <| fun () ->
                    let required = set [ "tests"; "review" ]

                    Expect.isTrue
                        (Work.checksPassed
                            required
                            (Map.ofList [ "tests", CheckVerdict.Pass; "review", CheckVerdict.Pass ]))
                        "all passing checks verify completion"

                    for verdict in [ CheckVerdict.Fail; CheckVerdict.Unknown ] do
                        Expect.isFalse
                            (Work.checksPassed required (Map.ofList [ "tests", CheckVerdict.Pass; "review", verdict ]))
                            "failure and uncertainty cannot support success"

                    Expect.isFalse
                        (Work.checksPassed required (Map.ofList [ "tests", CheckVerdict.Pass ]))
                        "a missing result cannot support success"

                    Expect.isTrue
                        (Work.checksPassed Set.empty Map.empty)
                        "no required checks means unverified completion"
                testCase "completion proposals require exact check coverage and active work"
                <| fun () ->
                    let candidate =
                        { source = AttemptId.derive [ "candidate" ] |> ok
                          checkCalls = Map.empty }

                    Expect.isError (Work.propose candidate goal) "required checks cannot be bypassed"

                    let candidate =
                        { candidate with
                            checkCalls = Map.ofList [ "tests", call "check" ] }

                    let verifying = Work.propose candidate goal |> ok

                    Expect.isError
                        (Work.propose candidate verifying)
                        "a second proposal cannot replace an active verification"
                testCase "work policy changes continuation without changing check identity"
                <| fun () ->
                    let candidate =
                        { source = AttemptId.derive [ "candidate" ] |> ok
                          checkCalls = Map.ofList [ "tests", call "check" ] }

                    for verdict in [ CheckVerdict.Pass; CheckVerdict.Fail; CheckVerdict.Unknown ] do
                        for policy in [ WorkPolicy.ReturnWhenStopped; WorkPolicy.ContinueUntilAccepted ] do
                            let verifying = Work.propose candidate { goal with policy = policy } |> ok
                            let settled = Work.settle (Map.ofList [ "tests", verdict ]) verifying

                            match policy, verdict with
                            | WorkPolicy.ReturnWhenStopped, _ ->
                                Expect.equal
                                    settled.phase
                                    (WorkPhase.Finished(WorkOutcome.Returned, Some candidate))
                                    "ordinary work returns the observations without claiming acceptance"

                                Expect.equal settled.continuations 0 "ordinary work cannot authorize a repair loop"
                            | WorkPolicy.ContinueUntilAccepted, CheckVerdict.Pass ->
                                Expect.equal
                                    settled.phase
                                    (WorkPhase.Finished(WorkOutcome.Accepted, Some candidate))
                                    "accepted work retains its exact candidate"
                            | _ ->
                                Expect.equal
                                    settled.phase
                                    WorkPhase.Active
                                    "failed or unknown acceptance reopens continued work"

                                Expect.equal settled.continuations 1 "one failed verification consumes one continuation"
                testCase "resumption removes the candidate and late observations cannot finish work"
                <| fun () ->
                    let candidate =
                        { source = AttemptId.derive [ "candidate" ] |> ok
                          checkCalls = Map.ofList [ "tests", call "check" ] }

                    let verifying = Work.propose candidate goal |> ok
                    let resumed = Work.resume (text "New guidance") verifying
                    Expect.equal resumed.phase WorkPhase.Active "the transition invalidates verification"
                    Expect.equal resumed.continuations 0 "new guidance does not spend authorization"

                    Expect.equal
                        (Work.settle (Map.ofList [ "tests", CheckVerdict.Pass ]) resumed)
                        resumed
                        "late checks only remain execution history"
                testCase "an open goal includes verification"
                <| fun () ->
                    Expect.isTrue
                        (Work.isOpen
                            { goal with
                                phase =
                                    WorkPhase.Verifying
                                        { source = AttemptId.derive [ "test" ] |> ok
                                          checkCalls = Map.empty } })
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
                        (Work.validateDecision ordinary (set [ pending ]) complete)
                        "the working model determines whether observed pending work belongs to its completed goal"

                    Expect.isOk
                        (Work.validateDecision ordinary (set [ pending ]) (decision GoalAction.Fail))
                        "failure can report unfinished work"

                    Expect.isOk
                        (Work.validateDecision ordinary Set.empty complete)
                        "completion without required checks is allowed but unverified"
                testCase "waiting names pending Calls and retains a required reason"
                <| fun () ->
                    let pending = call "pending"
                    let validate = Work.validateDecision goal (set [ pending ])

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

                    for state in [ WorkOutcome.Accepted; WorkOutcome.Failed; WorkOutcome.Cancelled ] do
                        Expect.isError
                            (Work.validateDecision
                                { goal with
                                    phase = WorkPhase.Finished(state, None) }
                                Set.empty
                                (decision GoalAction.Fail))
                            "ended goals stay ended" ] ]
