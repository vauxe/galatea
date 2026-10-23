module Galatea.Runtime.DelegationTests

open System
open System.IO
open Expecto
open Galatea.Core
open Galatea.Runtime

let private ok =
    function
    | Ok value -> value
    | Error detail -> failtestf "%A" detail

let private limits =
    { maxParts = 32
      maxInlineUtf8Bytes = 65536L
      maxReferencedBytes = 1048576L
      maxPreviewUtf8Bytes = 1024L }

let private body value = Content.text limits value |> ok
let private exact value = ExactText.tryCreate 65536L value |> ok

let private owner = InputSource.User

let private response items =
    { items = items
      envelope = None
      visibleReasoning = None
      stopReason = StopReason.Natural
      usage = ModelUsage.unknown }

let private temporary action =
    let root =
        Path.Combine(Path.GetTempPath(), "galatea-delegation-" + Guid.NewGuid().ToString("N"))

    try
        action root
    finally
        if Directory.Exists root then
            Directory.Delete(root, true)

let private request (store: Store) session =
    match store.PresentationEpoch session |> ok with
    | Some epoch -> store.RecordPresentation(limits, session, epoch, None) |> ok
    | None -> ()

    let current = store.Session session |> ok |> Option.get
    let history, envelopes = store.Conversation(session, limits) |> ok
    let inputs = store.PendingInputs session |> ok

    { session = session
      purpose = ModelPurpose.Respond
      binding = current.binding
      prefix = body "instructions"
      prefixDigest = "prefix"
      tools = []
      conversation = Transcript.appendInputs history inputs
      envelopes = envelopes
      inputs = inputs |> List.map _.id }

let private prepareWithGoal (store: Store) root count goal =
    store.Configure
        { ExecutionLimits.defaults with
            maxOutputTokens = 128L }

    let binding =
        { model = "test"
          dialect = "test"
          reasoningEffort = None
          workingDirectory = root
          tools = set [ "delegate"; "patch"; "check" ]
          readScope = [ root ]
          writeScope = [ root ] }

    let receipt =
        store.AdmitMessage(
            limits,
            { requestId = "start"
              selector = "main"
              requestedWorkdir = None
              binding = binding
              content = body "divide work" }
        )
        |> ok

    goal
    |> Option.iter (fun definition ->
        store.ApplyControl(
            limits,
            receipt.session,
            "goal",
            owner,
            SessionControl.Goal(0L, Some definition),
            Instant 0L
        )
        |> ok
        |> ignore)

    let declaration =
        { name = "delegate"
          description = "delegate"
          inputSchema = exact "{}"
          contractKey = "delegate" }

    let _, attempt =
        store.ClaimTurn(
            { request store receipt.session with
                tools = [ declaration ] },
            "model",
            Instant 1L
        )
        |> ok

    let items =
        [ for index in 1..count ->
              ModelItem.ToolCall
                  { name = "delegate"
                    providerCallId = string index
                    arguments = exact "{}" } ]

    let _, calls, _ =
        store.CommitTurn(
            limits,
            attempt.id,
            { response items with
                visibleReasoning = None
                stopReason = StopReason.ToolUse },
            (fun _ _ -> Ok("delegate", ReplayPolicy.Repeatable, None)),
            Instant 2L
        )
        |> ok

    receipt.session, calls

let private prepare store root count = prepareWithGoal store root count None

let private start (store: Store) (call: Call) =
    let _, attempt = store.ClaimCall(limits, call.id, Instant 3L) |> ok

    let brief =
        { definition =
            { objective = exact "Produce a useful result."
              requiredChecks = Set.empty
              deadline = None }
          inputs = body "Selected context."
          binding = call.binding
          goal = false }

    let child = store.StartChild(limits, call.id, brief) |> ok

    store.CompleteCall(
        limits,
        attempt.id,
        CallOutcome.Returned(ToolOutput.Content(Some(body "pending child"))),
        Instant 4L
    )
    |> ok
    |> ignore

    child, brief

let private noRevision: DelegationRevision =
    { objective = None
      inputs = None
      tools = None
      workingDirectory = None
      readScope = None
      writeScope = None
      requiredChecks = None
      goal = None
      deadline = None }

let tests =
    testList
        "delegation"
        [ testList
              "integration"
              [ testCase "clearing an absent goal preserves ordinary assigned work"
                <| fun () ->
                    temporary (fun root ->
                        use store = Store.openDirectory root |> ok
                        let _, calls = prepare store root 1
                        let child, _ = start store calls.Head
                        let before = store.Work child |> ok |> Option.get
                        Expect.isNone (store.Goal child |> ok) "ordinary work has no continued goal"

                        let clear () =
                            store.ApplyControl(
                                limits,
                                child,
                                "clear-absent-goal",
                                owner,
                                SessionControl.Goal(0L, None),
                                Instant 5L
                            )
                            |> ok

                        let accepted = clear ()
                        Expect.isFalse accepted.duplicate "first control is admitted"
                        Expect.isTrue (clear ()).duplicate "retry returns the same receipt"

                        Expect.equal
                            (store.Work child |> ok |> Option.get)
                            before
                            "clearing no goal cannot cancel or revise its assignment"

                        Expect.isFalse (store.Controls child |> ok).ended "the child remains available")
                testCase "child preview falls back to its saved brief objective"
                <| fun () ->
                    temporary (fun root ->
                        use store = Store.openDirectory root |> ok
                        let parent, calls = prepare store root 1
                        let child, brief = start store calls.Head
                        Expect.equal (store.BudgetOwner child |> ok) parent "child budget belongs to root"
                        Expect.equal (store.BudgetOwner parent |> ok) parent "root owns its budget"

                        Expect.equal
                            (store.SessionPreview child |> ok)
                            (ExactText.value brief.definition.objective)
                            "brief objective provides a readable child preview"

                        let matching =
                            store.ListSessions(true, Some "useful result", None, None, None, 10) |> ok

                        Expect.equal matching.sessions.Head.session.id child "brief objective is searchable")
                testCase "large child reports become exact references and survive restart without redelivery"
                <| fun () ->
                    temporary (fun root ->
                        let parent, child, reportId, reference =
                            use store = Store.openDirectory root |> ok
                            let parent, calls = prepare store root 1
                            let child, _ = start store calls.Head
                            let _, turn = store.ClaimTurn(request store child, "model", Instant 5L) |> ok

                            store.CommitTurn(limits, turn.id, response [], (fun _ _ -> Error "no tools"), Instant 6L)
                            |> ok
                            |> ignore

                            let bounded =
                                { limits with
                                    maxInlineUtf8Bytes = 128L }

                            Expect.equal
                                (store.AdvanceChildren(bounded, Instant 7L, (fun _ _ -> Error "no checks")) |> ok)
                                1
                                "large report delivered"

                            let report =
                                store.PendingInputs parent
                                |> ok
                                |> List.find (fun input -> input.kind = InputKind.DeferredResult)

                            let reference = AgentContent.references report.content |> List.exactlyOne

                            Expect.isGreaterThan
                                (ExactContentRef.byteLength reference)
                                bounded.maxInlineUtf8Bytes
                                "full report exceeds inline limit"

                            Expect.isTrue
                                (store.CanReadContent(parent, ExactContentRef.digest reference) |> ok)
                                "parent can read exact report"

                            use document =
                                System.Text.Json.JsonDocument.Parse(store.ReadContent(reference, 0L, 4096, 4096) |> ok)

                            Expect.equal
                                (document.RootElement.GetProperty("status").GetString())
                                "returned"
                                "structured report is complete"

                            Expect.equal
                                (document.RootElement.GetProperty("child").GetString())
                                (SessionId.toText child)
                                "original child identity retained"

                            parent, child, report.id, reference

                        use reopened = Store.openDirectory root |> ok

                        Expect.equal
                            (reopened.AdvanceChildren(limits, Instant 8L, (fun _ _ -> Error "no checks"))
                             |> ok)
                            0
                            "restart does not deliver twice"

                        Expect.equal
                            (reopened.SessionState child |> ok)
                            "ended"
                            "child completion committed with report"

                        Expect.equal
                            (reopened.PendingInputs parent
                             |> ok
                             |> List.filter (fun input -> input.kind = InputKind.DeferredResult)
                             |> List.map _.id)
                            [ reportId ]
                            "one durable report"

                        Expect.isGreaterThan
                            (reopened.ReadContent(reference, 0L, 4096, 4096) |> ok).Length
                            128
                            "exact bytes survive restart")
                testCase "a delegated goal continues past a natural stop and reports its terminal outcome"
                <| fun () ->
                    temporary (fun root ->
                        use store = Store.openDirectory root |> ok
                        let parent, calls = prepare store root 2
                        let call = calls.Head
                        let _, started = store.ClaimCall(limits, call.id, Instant 3L) |> ok

                        let brief: DelegationBrief =
                            { definition =
                                { objective = exact "Finish the artifact"
                                  requiredChecks = Set.empty
                                  deadline = None }
                              inputs = body "Evidence"
                              binding = call.binding
                              goal = true }

                        let child = store.StartChild(limits, call.id, brief) |> ok

                        store.CompleteCall(
                            limits,
                            started.id,
                            CallOutcome.Returned(ToolOutput.Content None),
                            Instant 4L
                        )
                        |> ok
                        |> ignore

                        let bind _ _ = Error "No checks"

                        let turn () =
                            let _, attempt = store.ClaimTurn(request store child, "model", Instant 5L) |> ok

                            store.CommitTurn(limits, attempt.id, response [], bind, Instant 6L)
                            |> ok
                            |> ignore

                        let nativeDecision decision =
                            store.PrepareContinuation(child, limits) |> ok |> ignore

                            let request =
                                { request store child with
                                    tools = [ GoalTool.declaration ] }

                            let _, model = store.ClaimTurn(request, "model", Instant 7L) |> ok

                            let native =
                                { name = "goal_decide"
                                  providerCallId = "decision"
                                  arguments = exact decision }

                            let bind _ _ =
                                Ok(GoalTool.fingerprint, ReplayPolicy.Repeatable, None)

                            let _, calls, _ =
                                store.CommitTurn(
                                    limits,
                                    model.id,
                                    { response [ ModelItem.ToolCall native ] with
                                        stopReason = StopReason.ToolUse },
                                    bind,
                                    Instant 8L
                                )
                                |> ok

                            let _, attempt =
                                store.ClaimCall(limits, (List.exactlyOne calls).id, Instant 8L) |> ok

                            store.CompleteCall(
                                limits,
                                attempt.id,
                                CallOutcome.Returned(ToolOutput.Content None),
                                Instant 8L,
                                goalBinding = bind
                            )
                            |> ok
                            |> ignore

                        turn ()

                        Expect.equal
                            (store.AdvanceChildren(limits, Instant 6L, bind) |> ok)
                            0
                            "natural stop cannot end a goal child"

                        nativeDecision """{"action":"wait","reason":"Select an output format.","calls":[]}"""

                        Expect.equal
                            (store.AdvanceChildren(limits, Instant 8L, bind) |> ok)
                            0
                            "waiting does not end assignment"

                        let question =
                            store.ActiveCalls()
                            |> ok
                            |> List.find (fun (call, _) -> call.session = child)
                            |> fst

                        let questionBody =
                            match question.target with
                            | CallTarget.Reply(body, Some _) -> body
                            | _ -> failtest "Expected waiting notice"

                        let _, delivery = store.ClaimCall(limits, question.id, Instant 8L) |> ok

                        store.CompleteChildReply(limits, delivery.id, questionBody, Instant 8L)
                        |> ok
                        |> ignore

                        Expect.isTrue
                            (store.PendingInputs parent
                             |> ok
                             |> List.exists (fun input ->
                                 input.source = InputSource.Session child
                                 && Content.preview input.content = "Select an output format."))
                            "waiting need reaches parent"

                        store.ClaimCall(limits, calls[1].id, Instant 8L) |> ok |> ignore
                        store.SteerChild(limits, calls[1].id, call.id, body "Use JSON.", None) |> ok

                        turn ()

                        nativeDecision
                            """{"action":"complete","reason":"Finished, without configured verification."}"""

                        Expect.equal
                            (store.AdvanceChildren(limits, Instant 9L, bind) |> ok)
                            1
                            "goal outcome ends assignment"

                        Expect.equal (store.AdvanceChildren(limits, Instant 10L, bind) |> ok) 0 "one terminal report"

                        let report =
                            store.PendingInputs parent
                            |> ok
                            |> List.find (fun input -> input.kind = InputKind.DeferredResult)

                        use json = System.Text.Json.JsonDocument.Parse(Content.preview report.content)

                        Expect.equal
                            (json.RootElement.GetProperty("goal").GetProperty("state").GetString())
                            "completed"
                            "report carries structured outcome"

                        Expect.equal (store.SessionState child |> ok) "ended" "child cannot run again")
                testCase "ordinary child model failures report once after restart and release capacity"
                <| fun () ->
                    for failure in [ CallOutcome.Failed; CallOutcome.Refused ] do
                        temporary (fun root ->
                            let parent, child, calls, brief =
                                use store = Store.openDirectory root |> ok
                                store.ConfigureChecks(set [ "tests" ])
                                let parent, calls = prepare store root 2

                                store.Configure
                                    { ExecutionLimits.defaults with
                                        maxOutputTokens = 128L
                                        maxSubagents = 1 }

                                let _, started = store.ClaimCall(limits, calls.Head.id, Instant 3L) |> ok

                                let brief: DelegationBrief =
                                    { definition =
                                        { objective = exact "Inspect the artifact"
                                          requiredChecks = set [ "tests" ]
                                          deadline = None }
                                      inputs = body "Evidence"
                                      binding = calls.Head.binding
                                      goal = false }

                                let child = store.StartChild(limits, calls.Head.id, brief) |> ok

                                store.CompleteCall(
                                    limits,
                                    started.id,
                                    CallOutcome.Returned(ToolOutput.Content None),
                                    Instant 4L
                                )
                                |> ok
                                |> ignore

                                let model, attempt = store.ClaimTurn(request store child, "model", Instant 5L) |> ok

                                store.FailTurn(
                                    attempt.id,
                                    failure (Problem.create (body "Provider rejected the model request.")),
                                    Instant 6L
                                )
                                |> ok
                                |> ignore

                                Expect.equal (store.CallState model.id |> ok) "blocked" "failure is recorded"

                                Expect.isTrue
                                    (store.HasPendingChildReport(Instant 7L) |> ok)
                                    "the scheduler wakes to deliver a failure without a deadline"

                                store.ClaimCall(limits, calls[1].id, Instant 7L) |> ok |> ignore

                                Expect.isError
                                    (store.StartChild(limits, calls[1].id, brief))
                                    "the unfinished child occupies the only child slot"

                                parent, child, calls, brief

                            use reopened = Store.openDirectory root |> ok
                            reopened.ConfigureChecks(set [ "tests" ])

                            reopened.Configure
                                { ExecutionLimits.defaults with
                                    maxOutputTokens = 128L
                                    maxSubagents = 1 }

                            Expect.equal
                                (reopened.AdvanceChildren(
                                    limits,
                                    Instant 8L,
                                    (fun _ _ -> failtest "failure reporting must not run missing checks")
                                 )
                                 |> ok)
                                1
                                "failure delivery survives restart"

                            let report =
                                reopened.PendingInputs parent
                                |> ok
                                |> List.find (fun input -> input.kind = InputKind.DeferredResult)

                            let text =
                                AgentContent.parts report.content
                                |> List.choose (function
                                    | ContentPart.Text text -> Some(ExactText.value text)
                                    | _ -> None)
                                |> List.exactlyOne

                            use json = System.Text.Json.JsonDocument.Parse text

                            Expect.equal
                                (json.RootElement.GetProperty("status").GetString())
                                "failed"
                                "failure is explicit"

                            Expect.stringContains
                                (json.RootElement.GetProperty("reason").GetString()
                                 |> Option.ofObj
                                 |> Option.defaultValue "")
                                "Provider rejected the model request."
                                "the parent receives the failure reason"

                            let check =
                                json.RootElement.GetProperty("checks").EnumerateArray() |> Seq.exactlyOne

                            Expect.equal
                                (check.GetProperty("verdict").GetString())
                                "unknown"
                                "missing evidence cannot prevent failure delivery"

                            Expect.equal (reopened.SessionState child |> ok) "ended" "the failed child cannot restart"

                            Expect.equal
                                (reopened.AdvanceChildren(limits, Instant 9L, (fun _ _ -> Error "No checks"))
                                 |> ok)
                                0
                                "failure is delivered once"

                            Expect.isFalse
                                (reopened.HasPendingChildReport(Instant 9L) |> ok)
                                "the delivered failure does not keep the backend awake"

                            reopened.StartChild(limits, calls[1].id, brief) |> ok |> ignore)
                testCase "ordinary children preserve retryable and unknown model outcomes"
                <| fun () ->
                    for outcome in
                        [ CallOutcome.RetryAt(Instant 100L, Problem.create (body "Retry later."))
                          CallOutcome.Indeterminate(Problem.interrupted (body "The response is unknown."))
                          CallOutcome.Refused(Problem.tooLarge (body "Context repair is needed.")) ] do
                        temporary (fun root ->
                            use store = Store.openDirectory root |> ok
                            let parent, calls = prepare store root 1
                            let child, _ = start store calls.Head

                            store.Configure
                                { ExecutionLimits.defaults with
                                    maxOutputTokens = 128L
                                    maxAttempts = 1 }

                            let model, attempt = store.ClaimTurn(request store child, "model", Instant 5L) |> ok
                            store.FailTurn(attempt.id, outcome, Instant 6L) |> ok |> ignore

                            Expect.equal
                                (store.CallState model.id |> ok)
                                "blocked"
                                "the attempt limit stops automatic work"

                            Expect.isFalse
                                (store.HasPendingChildReport(Instant 7L) |> ok)
                                "an exhausted retry or unknown outcome is not a definitive failure"

                            Expect.equal
                                (store.AdvanceChildren(limits, Instant 7L, (fun _ _ -> Error "No checks")) |> ok)
                                0
                                "the assignment remains available for recovery"

                            Expect.isFalse (store.Controls child |> ok).ended "recovery can still resume the child"

                            Expect.isEmpty
                                (store.PendingInputs parent
                                 |> ok
                                 |> List.filter (fun input -> input.kind = InputKind.DeferredResult))
                                "no false failure reaches the parent")
                testCase "ordinary verification cannot finish after parent guidance or cancellation"
                <| fun () ->
                    for cancelled in [ false; true ] do
                        temporary (fun root ->
                            let child, expected =
                                use store = Store.openDirectory root |> ok
                                store.ConfigureChecks(set [ "tests" ])
                                let parent, calls = prepare store root 2
                                let _, started = store.ClaimCall(limits, calls.Head.id, Instant 3L) |> ok

                                let brief: DelegationBrief =
                                    { definition =
                                        { objective = exact "Inspect"
                                          requiredChecks = set [ "tests" ]
                                          deadline = None }
                                      inputs = body "Context"
                                      binding = calls.Head.binding
                                      goal = false }

                                let child = store.StartChild(limits, calls.Head.id, brief) |> ok

                                store.CompleteCall(
                                    limits,
                                    started.id,
                                    CallOutcome.Returned(ToolOutput.Content None),
                                    Instant 4L
                                )
                                |> ok
                                |> ignore

                                let bind _ _ =
                                    Ok("checker", ReplayPolicy.Repeatable, None)

                                let _, model = store.ClaimTurn(request store child, "model", Instant 5L) |> ok

                                store.CommitTurn(limits, model.id, response [], bind, Instant 6L)
                                |> ok
                                |> ignore

                                store.AdvanceChildren(limits, Instant 7L, bind) |> ok |> ignore
                                let work = store.Work child |> ok |> Option.get

                                Expect.equal
                                    work.policy
                                    WorkPolicy.ReturnWhenStopped
                                    "ordinary work has an explicit policy"

                                Expect.equal
                                    work.state
                                    WorkState.Verifying
                                    "ordinary work shares the verification phase"

                                let _, check =
                                    store.ClaimCall(limits, List.exactlyOne work.verificationCalls, Instant 8L)
                                    |> ok

                                if cancelled then
                                    store.ApplyControl(
                                        limits,
                                        parent,
                                        "cancel",
                                        owner,
                                        SessionControl.Cancel,
                                        Instant 9L
                                    )
                                    |> ok
                                    |> ignore
                                else
                                    store.ClaimCall(limits, calls[1].id, Instant 9L) |> ok |> ignore

                                    store.SteerChild(
                                        limits,
                                        calls[1].id,
                                        calls.Head.id,
                                        body "Inspect the revised artifact",
                                        None
                                    )
                                    |> ok

                                    Expect.equal
                                        (store.Work child |> ok |> Option.get).phase
                                        WorkPhase.Active
                                        "parent guidance invalidates the proposal in its transaction"

                                store.CompleteCall(
                                    limits,
                                    check.id,
                                    CallOutcome.Returned(
                                        ToolOutput.Check
                                            { checkName = "tests"
                                              verdict = CheckVerdict.Pass
                                              details = body "Old checks passed" }
                                    ),
                                    Instant 10L
                                )
                                |> ok
                                |> ignore
                                // Settlement must enforce inherited revocation even without a child-report scan.
                                store.SettleWorkVerifications(limits, Instant 11L) |> ok |> ignore
                                child, if cancelled then WorkState.Cancelled else WorkState.Active

                            use restored = Store.openDirectory root |> ok

                            Expect.equal
                                (restored.Work child |> ok |> Option.get).state
                                expected
                                "late results cannot restore a superseded or cancelled candidate after restart")
                testCase "ordinary child reports a failed required check without an assessment"
                <| fun () ->
                    temporary (fun root ->
                        use store = Store.openDirectory root |> ok
                        store.ConfigureChecks(set [ "tests" ])
                        let parent, calls = prepare store root 3
                        let call = calls.Head
                        let _, started = store.ClaimCall(limits, call.id, Instant 3L) |> ok

                        let brief: DelegationBrief =
                            { definition =
                                { objective = exact "Inspect the artifact"
                                  requiredChecks = set [ "tests" ]
                                  deadline = None }
                              inputs = body "Evidence"
                              binding = call.binding
                              goal = false }

                        let child = store.StartChild(limits, call.id, brief) |> ok

                        store.CompleteCall(
                            limits,
                            started.id,
                            CallOutcome.Returned(ToolOutput.Content None),
                            Instant 4L
                        )
                        |> ok
                        |> ignore

                        let bind _ _ =
                            Ok("checker", ReplayPolicy.Repeatable, None)

                        store.ClaimCall(limits, calls[1].id, Instant 4L) |> ok |> ignore

                        store.SteerChild(limits, calls[1].id, call.id, body "Accepted guidance", None)
                        |> ok

                        let _, attempt = store.ClaimTurn(request store child, "model", Instant 5L) |> ok

                        store.CommitTurn(limits, attempt.id, response [], bind, Instant 6L)
                        |> ok
                        |> ignore

                        Expect.isTrue
                            (store.HasPendingChildReport(Instant 10L) |> ok)
                            "a final child can admit required checks before the first scheduler scan"

                        Expect.equal
                            (store.AdvanceChildren(limits, Instant 7L, bind) |> ok)
                            0
                            "check is admitted before reporting"

                        let check =
                            store.ActiveCalls()
                            |> ok
                            |> List.find (fun (call, _) -> call.session = child)
                            |> fst

                        let _, execution = store.ClaimCall(limits, check.id, Instant 8L) |> ok

                        let reference =
                            store.CaptureContent(limits, "text/plain", Utf8.encode "Failed test details")

                        let details =
                            AgentContent.tryCreate limits [ ContentPart.Reference reference ] |> ok


                        let result =
                            { checkName = "tests"
                              verdict = CheckVerdict.Fail
                              details = details }

                        store.CompleteCall(
                            limits,
                            execution.id,
                            CallOutcome.Returned(ToolOutput.Check result),
                            Instant 9L
                        )
                        |> ok
                        |> ignore

                        store.SettleWorkVerifications(limits, Instant 10L) |> ok |> ignore

                        Expect.equal
                            (store.Work child |> ok |> Option.get).state
                            WorkState.Completed
                            "work can finish before report delivery"

                        Expect.isFalse (store.Controls child |> ok).ended "the Session still owes its final report"

                        store.SteerChild(limits, calls[1].id, call.id, body "Accepted guidance", None)
                        |> ok

                        store.ClaimCall(limits, calls[2].id, Instant 10L) |> ok |> ignore

                        Expect.isError
                            (store.SteerChild(limits, calls[2].id, call.id, body "Too late", None))
                            "new parent guidance is rejected before it can be silently retired"

                        let childSession = store.Session child |> ok |> Option.get

                        Expect.isError
                            (store.AdmitMessage(
                                limits,
                                { requestId = "late-user"
                                  selector = childSession.selector
                                  requestedWorkdir = None
                                  binding = childSession.binding
                                  content = body "Too late" },
                                target = child
                            ))
                            "new user guidance cannot enter terminal child work"

                        Expect.equal
                            (store.AdvanceChildren(limits, Instant 10L, bind) |> ok)
                            1
                            "failure accompanies ordinary partial result"

                        Expect.isNone (store.Goal child |> ok) "no implicit goal"

                        Expect.isTrue
                            (store.CanReadContent(parent, ExactContentRef.digest reference) |> ok)
                            "parent can read check log"

                        let report =
                            store.PendingInputs parent
                            |> ok
                            |> List.find (fun input -> input.kind = InputKind.DeferredResult)

                        use json = System.Text.Json.JsonDocument.Parse(Content.preview report.content)

                        let check =
                            json.RootElement.GetProperty("checks").EnumerateArray() |> Seq.exactlyOne

                        Expect.equal (check.GetProperty("verdict").GetString()) "fail" "failed check is explicit"

                        Expect.equal
                            (json.RootElement.GetProperty("status").GetString())
                            "returned"
                            "returned does not mean verified success")
                testCase "brief revisions update goals and cannot remove assigned requirements"
                <| fun () ->
                    temporary (fun root ->
                        use store = Store.openDirectory root |> ok
                        store.ConfigureChecks(set [ "tests" ])
                        let _, calls = prepare store root 3
                        let _, started = store.ClaimCall(limits, calls[0].id, Instant 3L) |> ok

                        let brief: DelegationBrief =
                            { definition =
                                { objective = exact "Original task"
                                  requiredChecks = set [ "tests" ]
                                  deadline = Some(Instant 100L) }
                              inputs = body "Evidence"
                              binding = calls[0].binding
                              goal = true }

                        let child = store.StartChild(limits, calls[0].id, brief) |> ok

                        store.CompleteCall(
                            limits,
                            started.id,
                            CallOutcome.Returned(ToolOutput.Content None),
                            Instant 4L
                        )
                        |> ok
                        |> ignore

                        store.ClaimCall(limits, calls[1].id, Instant 5L) |> ok |> ignore

                        store.SteerChild(
                            limits,
                            calls[1].id,
                            calls[0].id,
                            body "New task",
                            Some
                                { noRevision with
                                    objective = Some(exact "Revised task") }
                        )
                        |> ok

                        let goal = store.Goal child |> ok |> Option.get
                        Expect.equal goal.revision 2L "goal revision follows brief"

                        Expect.equal
                            (ExactText.value goal.definition.objective)
                            "Revised task"
                            "goal reads new objective"

                        Expect.equal goal.definition.requiredChecks brief.definition.requiredChecks "checks persist"
                        let epoch = store.PresentationEpoch child |> ok |> Option.get
                        store.RecordPresentation(limits, child, epoch, None) |> ok

                        let presented =
                            store.PendingInputs child
                            |> ok
                            |> List.filter (fun input -> input.kind = InputKind.Presentation)
                            |> List.map (fun input -> Content.preview input.content)
                            |> String.concat "\n"

                        Expect.equal
                            (presented.Split("Revised task", StringSplitOptions.None).Length - 1)
                            1
                            "the shared brief and goal definition appears once"

                        Expect.stringContains presented "Evidence" "selected child context is retained"
                        store.ClaimCall(limits, calls[2].id, Instant 6L) |> ok |> ignore

                        Expect.isError
                            (store.SteerChild(
                                limits,
                                calls[2].id,
                                calls[0].id,
                                body "Skip tests",
                                Some
                                    { noRevision with
                                        requiredChecks = Some Set.empty }
                            ))
                            "steering cannot weaken the assignment"

                        Expect.equal (store.Goal child |> ok |> Option.get).revision 2L "rejected revision is atomic")
                testCase "brief revisions are atomic durable and deduplicated across later revisions"
                <| fun () ->
                    temporary (fun root ->
                        let child, finalEpoch =
                            use store = Store.openDirectory root |> ok
                            let _, calls = prepare store root 3
                            let _, startAttempt = store.ClaimCall(limits, calls[0].id, Instant 3L) |> ok

                            let original: DelegationBrief =
                                { definition =
                                    { objective = exact "Original"
                                      requiredChecks = Set.empty
                                      deadline = None }
                                  inputs = body "Original context"
                                  binding = calls[0].binding
                                  goal = false }

                            let child = store.StartChild(limits, calls[0].id, original) |> ok
                            let originalEpoch = store.PresentationEpoch child |> ok |> Option.get
                            store.RecordPresentation(limits, child, originalEpoch, None) |> ok
                            let _, first = store.ClaimCall(limits, calls[1].id, Instant 4L) |> ok

                            let firstRevision =
                                Some
                                    { noRevision with
                                        objective = Some(exact "Revised")
                                        inputs = Some(body "New evidence")
                                        writeScope = Some []
                                        deadline = Some(Instant 100L) }

                            store.SteerChild(limits, calls[1].id, calls[0].id, body "Please revise.", firstRevision)
                            |> ok

                            let secondEpoch = store.PresentationEpoch child |> ok |> Option.get

                            Expect.notEqual
                                secondEpoch
                                originalEpoch
                                "brief revision refreshes the presentation without compaction"

                            store.RecordPresentation(limits, child, secondEpoch, None) |> ok
                            let _, second = store.ClaimCall(limits, calls[2].id, Instant 5L) |> ok

                            store.SteerChild(
                                limits,
                                calls[2].id,
                                calls[0].id,
                                body "Final direction.",
                                Some
                                    { noRevision with
                                        objective = Some(exact "Final objective")
                                        deadline = Some(Instant 50L) }
                            )
                            |> ok

                            store.SteerChild(limits, calls[1].id, calls[0].id, body "Please revise.", firstRevision)
                            |> ok

                            Expect.equal
                                (store.StartChild(limits, calls[0].id, original) |> ok)
                                child
                                "start retry compares its original brief rather than the revised assignment"

                            let current = store.Session child |> ok |> Option.get

                            Expect.equal
                                current.assignment.Value.revision
                                3L
                                "retry does not increment the revision or restore obsolete work"

                            Expect.equal
                                current.assignment.Value.grant.definition.objective
                                (exact "Final objective")
                                "latest objective survives an old retry"

                            Expect.isEmpty current.binding.writeScope "access is narrowed"

                            for attempt in [ startAttempt; first; second ] do
                                store.CompleteCall(
                                    limits,
                                    attempt.id,
                                    CallOutcome.Returned(ToolOutput.Content None),
                                    Instant 6L
                                )
                                |> ok
                                |> ignore

                            child, store.PresentationEpoch child |> ok |> Option.get

                        use restored = Store.openDirectory root |> ok

                        Expect.equal
                            (restored.PresentationEpoch child |> ok)
                            (Some finalEpoch)
                            "unpresented revision survives restart"

                        let request = request restored child

                        Expect.isTrue
                            (let text =
                                request.conversation
                                |> List.choose (function
                                    | TranscriptItem.Input(_, value) -> Some(Content.preview value)
                                    | _ -> None)
                                |> String.concat "\n"

                             text.Contains("Final objective") && text.Contains("New evidence"))
                            "next request includes the latest assignment and retained context"

                        Expect.isNone (restored.PresentationEpoch child |> ok) "presentation records once")
                testCase "invalid brief revisions and full child queues leave no partial update"
                <| fun () ->
                    temporary (fun root ->
                        use store = Store.openDirectory root |> ok
                        let _, calls = prepare store root 3
                        let child, original = start store calls[0]
                        let _, _ = store.ClaimCall(limits, calls[1].id, Instant 5L) |> ok

                        for revision in
                            [ { noRevision with
                                  tools = Some(set [ "forbidden" ]) }
                              { noRevision with
                                  readScope = Some [ Path.GetPathRoot root |> Option.ofObj |> Option.get ] }
                              { noRevision with
                                  objective = Some(exact "") } ] do
                            Expect.isError
                                (store.SteerChild(limits, calls[1].id, calls[0].id, body "change", Some revision))
                                "invalid update refused"

                            Expect.equal
                                (store.Session child |> ok |> Option.get).assignment.Value.grant
                                { definition = original.definition
                                  inputs = original.inputs
                                  binding = original.binding }
                                "grant unchanged"

                        store.Configure
                            { ExecutionLimits.defaults with
                                maxPendingInputs = 1 }

                        Expect.isError
                            (store.SteerChild(
                                limits,
                                calls[1].id,
                                calls[0].id,
                                body "change",
                                Some
                                    { noRevision with
                                        objective = Some(exact "Changed") }
                            ))
                            "full queue rolls back both changes"

                        Expect.equal
                            (store.Session child |> ok |> Option.get).assignment.Value.revision
                            1L
                            "no partial revision"

                        store.Configure ExecutionLimits.defaults

                        let accepted =
                            Some
                                { noRevision with
                                    deadline = Some(Instant 20L) }

                        store.SteerChild(limits, calls[1].id, calls[0].id, body "change", accepted)
                        |> ok

                        Expect.isError
                            (store.SteerChild(limits, calls[1].id, calls[0].id, body "different", accepted))
                            "same identity cannot change meaning"

                        store.ClaimCall(limits, calls[2].id, Instant 6L) |> ok |> ignore

                        Expect.isError
                            (store.SteerChild(
                                limits,
                                calls[2].id,
                                calls[0].id,
                                body "Extend",
                                Some
                                    { noRevision with
                                        deadline = Some(Instant 21L) }
                            ))
                            "revision cannot extend the admitted deadline"

                        store.ApplyControl(limits, child, "cancel-child", owner, SessionControl.Cancel, Instant 7L)
                        |> ok
                        |> ignore

                        store.SteerChild(limits, calls[1].id, calls[0].id, body "change", accepted)
                        |> ok

                        Expect.equal
                            (store.Session child |> ok |> Option.get).assignment.Value.revision
                            2L
                            "redelivery remains acknowledged after the child ends")
                testCase "bounded child scans reach later reports and revisit earlier work"
                <| fun () ->
                    temporary (fun root ->
                        use store = Store.openDirectory root |> ok
                        let parent, calls = prepare store root 130

                        store.Configure
                            { ExecutionLimits.defaults with
                                maxSubagents = 129
                                maxOutputTokens = 128L }

                        let children = calls |> List.take 129 |> List.map (start store >> fst)

                        let finish child =
                            let _, attempt = store.ClaimTurn(request store child, "model", Instant 5L) |> ok

                            store.CommitTurn(
                                limits,
                                attempt.id,
                                response [],
                                (fun _ _ -> Error "No tools"),
                                Instant 6L
                            )
                            |> ok
                            |> ignore

                        let advance () =
                            store.AdvanceChildren(limits, Instant 10L, (fun _ _ -> Error "No checks")) |> ok

                        finish (List.last children)
                        Expect.isTrue (store.HasPendingChildReport(Instant 10L) |> ok) "later report is ready"
                        Expect.equal (advance ()) 0 "the first batch inspects only the first 128 waiting children"
                        Expect.equal (advance ()) 1 "the next batch reaches the ready child beyond the limit"

                        let later, _ = start store (List.last calls)
                        finish children.Head
                        Expect.equal (advance ()) 1 "new children cannot postpone revisiting earlier work"
                        Expect.equal (advance ()) 0 "completed reports are not delivered again"
                        Expect.equal (store.SessionState later |> ok) "runnable" "newer work remains available"

                        Expect.equal
                            (store.PendingInputs parent
                             |> ok
                             |> List.filter (fun input -> input.kind = InputKind.DeferredResult)
                             |> List.length)
                            2
                            "each ready child reports once"

                        Expect.isFalse
                            (store.HasPendingChildReport(Instant 10L) |> ok)
                            "waiting children owe no ready report")
                testCase "child identity report and exact brief survive restart without finish"
                <| fun () ->
                    temporary (fun root ->
                        let parent, child, handle =
                            use store = Store.openDirectory root |> ok
                            let parent, calls = prepare store root 1
                            let _, attempt = store.ClaimCall(limits, calls.Head.id, Instant 3L) |> ok

                            let brief =
                                { definition =
                                    { objective = exact "Analyze the evidence."
                                      requiredChecks = Set.empty
                                      deadline = None }
                                  inputs = body "Evidence A."
                                  binding = calls.Head.binding
                                  goal = false }

                            let child = store.StartChild(limits, calls.Head.id, brief) |> ok

                            Expect.equal
                                (store.StartChild(limits, calls.Head.id, brief) |> ok)
                                child
                                "retry finds the same child"

                            Expect.isError
                                (store.StartChild(
                                    limits,
                                    calls.Head.id,
                                    { brief with
                                        definition =
                                            { brief.definition with
                                                objective = exact "changed" } }
                                ))
                                "same Call cannot change its brief"

                            store.CompleteCall(
                                limits,
                                attempt.id,
                                CallOutcome.Returned(ToolOutput.Content(Some(body "pending child"))),
                                Instant 4L
                            )
                            |> ok
                            |> ignore

                            let request = request store child

                            Expect.isTrue
                                (request.conversation
                                 |> List.exists (function
                                     | TranscriptItem.Input(_, content) ->
                                         (Content.preview content).Contains("Analyze the evidence.")
                                     | _ -> false))
                                "authorized brief reaches the request"

                            let _, turn = store.ClaimTurn(request, "model", Instant 5L) |> ok

                            store.CommitTurn(limits, turn.id, response [], (fun _ _ -> Error "no tools"), Instant 6L)
                            |> ok
                            |> ignore

                            parent, child, calls.Head.id

                        use reopened = Store.openDirectory root |> ok

                        Expect.isTrue
                            (reopened.HasPendingChildReport(Instant 10L) |> ok)
                            "a terminal child report is visible before the first scheduler scan"

                        Expect.equal
                            (reopened.AdvanceChildren(limits, Instant 10L, (fun _ _ -> Error "No checks"))
                             |> ok)
                            1
                            "recovery recognizes the natural final turn"

                        Expect.equal
                            (reopened.AdvanceChildren(limits, Instant 11L, (fun _ _ -> Error "No checks"))
                             |> ok)
                            0
                            "report is deduplicated"

                        Expect.isFalse
                            (reopened.HasPendingChildReport(Instant 10L) |> ok)
                            "delivered child report no longer keeps the host alive"

                        Expect.equal (reopened.SessionState child |> ok) "ended" "child assignment ended"

                        let report =
                            reopened.PendingInputs parent
                            |> ok
                            |> List.find (fun input -> input.kind = InputKind.DeferredResult)

                        Expect.equal
                            report.source
                            (InputSource.Session child)
                            "child report never impersonates the user"

                        Expect.stringContains
                            (Content.preview report.content)
                            (CallId.toText handle)
                            "report belongs to the start Call"

                        Expect.stringContains
                            (Content.preview report.content)
                            "returned"
                            "ordinary return does not claim verified success")
                testCase "parent pause and scope narrowing are inherited without overwriting child controls"
                <| fun () ->
                    temporary (fun root ->
                        use store = Store.openDirectory root |> ok
                        let parent, calls = prepare store root 1
                        let child, _ = start store calls.Head

                        let control id target value =
                            store.ApplyControl(limits, target, id, owner, value, Instant 10L)
                            |> ok
                            |> ignore

                        control "parent-pause" parent SessionControl.Pause
                        Expect.isTrue (store.Controls child |> ok).paused "parent pause applies immediately"
                        control "child-pause" child SessionControl.Pause
                        control "parent-resume" parent SessionControl.Resume
                        Expect.isTrue (store.Controls child |> ok).paused "independent child pause remains"
                        control "child-resume" child SessionControl.Resume
                        Expect.isFalse (store.Controls child |> ok).paused "both pauses lifted"

                        control
                            "narrow"
                            parent
                            (SessionControl.Bind
                                { BindingChange.empty with
                                    writeScope = Some []
                                    tools = Some(set [ "delegate" ]) })

                        let effective = (store.Session child |> ok |> Option.get).binding
                        Expect.isEmpty effective.writeScope "ancestor authority changes affect existing children"

                        Expect.equal
                            effective.tools
                            (set [ "delegate" ])
                            "removed tools cannot remain granted below the parent")
                testCase "parent backpressure waits for messages but pending acknowledgements cannot deadlock delivery"
                <| fun () ->
                    temporary (fun root ->
                        use store = Store.openDirectory root |> ok
                        let parent, calls = prepare store root 1
                        let child, _ = start store calls.Head

                        store.Configure
                            { ExecutionLimits.defaults with
                                maxPendingInputs = 1 }

                        Expect.isTrue
                            (store.CanDeliverReply child |> ok)
                            "the native pending acknowledgement is exempt from capacity"

                        let binding = (store.Session parent |> ok |> Option.get).binding

                        store.AdmitMessage(
                            limits,
                            { requestId = "guidance"
                              selector = "main"
                              requestedWorkdir = None
                              binding = binding
                              content = body "new guidance" }
                        )
                        |> ok
                        |> ignore

                        Expect.isFalse
                            (store.CanDeliverReply child |> ok)
                            "a full message queue delays progress delivery"

                        let _, turn = store.ClaimTurn(request store parent, "model", Instant 10L) |> ok

                        store.CommitTurn(limits, turn.id, response [], (fun _ _ -> Error "no tools"), Instant 11L)
                        |> ok
                        |> ignore

                        Expect.isTrue
                            (store.CanDeliverReply child |> ok)
                            "delivery resumes after the parent consumes its messages")
                testCase "child reply receipt and parent input commit together and roll back together"
                <| fun () ->
                    temporary (fun root ->
                        use store = Store.openDirectory root |> ok
                        let parent, calls = prepare store root 1
                        let child, _ = start store calls.Head
                        let _, turn = store.ClaimTurn(request store child, "model", Instant 5L) |> ok
                        let text = body "A child result."

                        let _, replies, _ =
                            store.CommitTurn(
                                limits,
                                turn.id,
                                response [ ModelItem.Text text ],
                                (fun _ _ -> Error "no tools"),
                                Instant 6L
                            )
                            |> ok

                        let reply = replies.Head
                        let _, delivery = store.ClaimCall(limits, reply.id, Instant 7L) |> ok

                        store.Configure
                            { ExecutionLimits.defaults with
                                maxPendingInputs = 1 }

                        let binding = (store.Session parent |> ok |> Option.get).binding

                        store.AdmitMessage(
                            limits,
                            { requestId = "guidance"
                              selector = "main"
                              requestedWorkdir = None
                              binding = binding
                              content = body "new guidance" }
                        )
                        |> ok
                        |> ignore

                        Expect.isError
                            (store.CompleteChildReply(limits, delivery.id, text, Instant 8L))
                            "capacity changed before delivery"

                        Expect.equal
                            (store.CallState reply.id |> ok)
                            "running"
                            "failed transaction did not commit a receipt"

                        Expect.isFalse
                            (store.PendingInputs parent
                             |> ok
                             |> List.exists (fun input -> input.source = InputSource.Session child))
                            "failed transaction admitted no parent message"

                        let _, consuming = store.ClaimTurn(request store parent, "model", Instant 9L) |> ok

                        store.CommitTurn(limits, consuming.id, response [], (fun _ _ -> Error "no tools"), Instant 10L)
                        |> ok
                        |> ignore

                        let completed =
                            store.CompleteChildReply(limits, delivery.id, text, Instant 11L) |> ok

                        let delivered =
                            store.PendingInputs parent
                            |> ok
                            |> List.find (fun input -> input.source = InputSource.Session child)

                        Expect.isLessThan completed.position delivered.position "receipt precedes its delivered input"

                        Expect.equal
                            (store.CallState reply.id |> ok)
                            "settled"
                            "receipt and message are visible together"

                        Expect.isError
                            (store.CompleteChildReply(limits, delivery.id, text, Instant 12L))
                            "an already completed Attempt cannot redeliver"

                        Expect.equal
                            (store.PendingInputs parent
                             |> ok
                             |> List.filter (fun input -> input.source = InputSource.Session child)
                             |> List.length)
                            1
                            "exactly one parent message")
                testCase "children reserve tokens atomically from the same root budget"
                <| fun () ->
                    temporary (fun root ->
                        use store = Store.openDirectory root |> ok
                        let parent, calls = prepare store root 2
                        let first, _ = start store calls[0]
                        let second, _ = start store calls[1]
                        let requestA = request store first
                        let requestB = request store second
                        let charged = store.BudgetUsage parent |> ok
                        let reservation = Context.estimate requestA + 128L

                        store.ApplyControl(
                            limits,
                            parent,
                            "budget",
                            owner,
                            SessionControl.Budget(charged + reservation),
                            Instant 10L
                        )
                        |> ok
                        |> ignore

                        store.ClaimTurn(requestA, "model", Instant 11L) |> ok |> ignore

                        Expect.isError
                            (store.ClaimTurn(requestB, "model", Instant 11L))
                            "a sibling cannot spend the same remaining tokens"

                        Expect.equal
                            (store.BudgetUsage second |> ok)
                            (charged + reservation)
                            "all descendants report root usage"

                        Expect.isError
                            (store.ApplyControl(
                                limits,
                                first,
                                "child-budget",
                                owner,
                                SessionControl.Budget Int64.MaxValue,
                                Instant 12L
                            ))
                            "child cannot create a separate budget")
                testCase "backup preserves owed child reports and inherited pause without inventing child pauses"
                <| fun () ->
                    temporary (fun root ->
                        use store = Store.openDirectory (Path.Combine(root, "source", "store")) |> ok
                        let parent, calls = prepare store root 2
                        let completed, _ = start store calls[0]
                        let pending, _ = start store calls[1]
                        let _, turn = store.ClaimTurn(request store completed, "model", Instant 5L) |> ok

                        store.CommitTurn(limits, turn.id, response [], (fun _ _ -> Error "no tools"), Instant 6L)
                        |> ok
                        |> ignore

                        let archive = Path.Combine(root, "archive")
                        Backup.create store (Path.Combine(root, "source", "notes")) archive |> ok
                        let destination = Path.Combine(root, "restored")
                        Backup.restore limits archive destination |> ok
                        use restored = Store.openDirectory (Path.Combine(destination, "store")) |> ok
                        Expect.isTrue (restored.Controls pending |> ok).paused "children inherit restored root pause"

                        Expect.equal
                            (restored.AdvanceChildren(limits, Instant 7L, (fun _ _ -> Error "No checks"))
                             |> ok)
                            1
                            "completed report survives snapshot"

                        Expect.equal
                            (restored.AdvanceChildren(limits, Instant 8L, (fun _ _ -> Error "No checks"))
                             |> ok)
                            0
                            "report still deduplicates"

                        restored.ApplyControl(limits, parent, "resume", owner, SessionControl.Resume, Instant 9L)
                        |> ok
                        |> ignore

                        Expect.isFalse
                            (restored.Controls pending |> ok).paused
                            "root resume lifts the inherited restore pause"

                        Expect.equal (restored.SessionState completed |> ok) "ended" "completed child stays ended")
                testCase "restored child briefs follow notes paths and remain revisable"
                <| fun () ->
                    temporary (fun root ->
                        use store = Store.openDirectory (Path.Combine(root, "source", "store")) |> ok
                        let parent, calls = prepare store root 2
                        let notes = Path.Combine(root, "source", "notes")
                        Directory.CreateDirectory notes |> ignore
                        let _, startAttempt = store.ClaimCall(limits, calls[0].id, Instant 3L) |> ok

                        let original: DelegationBrief =
                            { definition =
                                { objective = exact "Review notes"
                                  deadline = None
                                  requiredChecks = Set.empty }
                              inputs = body "context"
                              goal = false
                              binding =
                                { calls[0].binding with
                                    workingDirectory = notes
                                    readScope = [ notes ]
                                    writeScope = [ notes ] } }

                        let child = store.StartChild(limits, calls[0].id, original) |> ok

                        store.CompleteCall(
                            limits,
                            startAttempt.id,
                            CallOutcome.Returned(ToolOutput.Content None),
                            Instant 4L
                        )
                        |> ok
                        |> ignore

                        let archive = Path.Combine(root, "archive")
                        Backup.create store notes archive |> ok
                        let destination = Path.Combine(root, "restored")
                        Backup.restore limits archive destination |> ok
                        use restored = Store.openDirectory (Path.Combine(destination, "store")) |> ok
                        let current = restored.Session child |> ok |> Option.get

                        Expect.equal
                            current.assignment.Value.grant.binding.workingDirectory
                            (Path.Combine(destination, "notes"))
                            "live brief follows restored notes"

                        restored.ApplyControl(limits, parent, "resume", owner, SessionControl.Resume, Instant 5L)
                        |> ok
                        |> ignore

                        restored.ClaimCall(limits, calls[1].id, Instant 6L) |> ok |> ignore

                        restored.SteerChild(
                            limits,
                            calls[1].id,
                            calls[0].id,
                            body "Update",
                            Some
                                { noRevision with
                                    objective = Some(exact "Review revised notes") }
                        )
                        |> ok

                        Expect.equal
                            (restored.Session child |> ok |> Option.get).assignment.Value.revision
                            2L
                            "restored assignment still accepts updates")
                testCase "a brief cannot expand its parent's tool paths or selected content"
                <| fun () ->
                    temporary (fun root ->
                        use store = Store.openDirectory root |> ok
                        let _, calls = prepare store root 1
                        store.ClaimCall(limits, calls.Head.id, Instant 3L) |> ok |> ignore
                        let original = calls.Head.binding

                        let brief binding =
                            { definition =
                                { objective = exact "Inspect."
                                  requiredChecks = Set.empty
                                  deadline = None }
                              inputs = body "context"
                              binding = binding
                              goal = false }

                        for widened in
                            [ { original with
                                  tools = Set.add "unknown" original.tools }
                              { original with
                                  readScope = [ Path.GetPathRoot root |> Option.ofObj |> Option.get ] }
                              { original with
                                  writeScope = [ Path.GetPathRoot root |> Option.ofObj |> Option.get ] } ] do
                            Expect.isError
                                (store.StartChild(limits, calls.Head.id, brief widened))
                                "brief cannot enlarge parent authority"

                        let reference =
                            store.RetainContent(1024L, "text/plain", None, Utf8.encode "not granted") |> ok

                        let content =
                            AgentContent.tryCreate limits [ ContentPart.Reference reference ] |> ok

                        Expect.isError
                            (store.StartChild(limits, calls.Head.id, { brief original with inputs = content }))
                            "knowing a digest does not grant its bytes"

                        let child =
                            store.StartChild(
                                limits,
                                calls.Head.id,
                                brief
                                    { original with
                                        writeScope = []
                                        tools = Set.empty }
                            )
                            |> ok

                        Expect.isEmpty
                            (store.Session child |> ok |> Option.get).binding.writeScope
                            "narrowed brief is admitted")
                testCase "cancelling a goal revision ends its child without cancelling the parent Session"
                <| fun () ->
                    temporary (fun root ->
                        use store = Store.openDirectory root |> ok

                        let goal =
                            { objective = exact "First objective"
                              requiredChecks = Set.empty
                              deadline = None }

                        let parent, calls = prepareWithGoal store root 1 (Some goal)
                        let child, _ = start store calls.Head

                        store.ApplyControl(
                            limits,
                            parent,
                            "new-goal",
                            owner,
                            SessionControl.Goal(
                                1L,
                                Some
                                    { goal with
                                        objective = exact "New objective" }
                            ),
                            Instant 5L
                        )
                        |> ok
                        |> ignore

                        store.Transact(fun transaction ->
                            StoreRecords.cancelCalls transaction limits parent (Instant 6L) (Some 1L))
                        |> ok
                        |> ignore

                        Expect.isTrue
                            (store.Controls child |> ok).ended
                            "the cancelled delegation source stops child dispatch immediately"

                        Expect.equal
                            (store.Controls parent |> ok).cancelPosition
                            0L
                            "parent conversation remains open without a global cancellation boundary"

                        Expect.equal
                            (store.AdvanceChildren(limits, Instant 7L, (fun _ _ -> Error "No checks")) |> ok)
                            1
                            "child terminal report is committed"

                        Expect.equal (store.Goal parent |> ok |> Option.get).revision 2L "new objective survives"
                        Expect.isTrue (store.HasUsefulInput parent |> ok) "new objective can run"

                        Expect.isFalse
                            (store.PendingInputs parent
                             |> ok
                             |> List.exists (fun input -> input.source = InputSource.Session child))
                            "old child cannot wake the new objective")
                testCase "revised parent deadlines constrain old children and clearing retains assignments"
                <| fun () ->
                    for expire in [ false; true ] do
                        temporary (fun root ->
                            use store = Store.openDirectory root |> ok

                            let parent, calls =
                                prepareWithGoal
                                    store
                                    root
                                    1
                                    (Some
                                        { objective = exact "Original goal"
                                          requiredChecks = Set.empty
                                          deadline = Some(Instant 100L) })

                            let _, attempt = store.ClaimCall(limits, calls.Head.id, Instant 3L) |> ok

                            let brief =
                                { definition =
                                    { objective = exact "Child work"
                                      requiredChecks = Set.empty
                                      deadline = Some(Instant 90L) }
                                  inputs = body "context"
                                  binding = calls.Head.binding
                                  goal = false }

                            let child = store.StartChild(limits, calls.Head.id, brief) |> ok

                            store.CompleteCall(
                                limits,
                                attempt.id,
                                CallOutcome.Returned(ToolOutput.Content(Some(body "pending"))),
                                Instant 4L
                            )
                            |> ok
                            |> ignore

                            let definition =
                                if expire then
                                    Some
                                        { objective = exact "Revised goal"
                                          requiredChecks = Set.empty
                                          deadline = Some(Instant 50L) }
                                else
                                    None

                            store.ApplyControl(
                                limits,
                                parent,
                                "revise",
                                owner,
                                SessionControl.Goal(1L, definition),
                                Instant 5L
                            )
                            |> ok
                            |> ignore

                            let childRequest = request store child

                            Expect.isError
                                (store.ClaimTurn(childRequest, "model", Instant(if expire then 50L else 90L)))
                                "the inherited or assignment deadline rejects a new child turn"

                            if expire then
                                store.ExpireWork(parent, limits, Instant 50L) |> ok |> ignore

                                Expect.isTrue
                                    (store.Controls child |> ok).ended
                                    "parent expiry retires a delegate from the earlier revision"
                            else
                                Expect.isOk
                                    (store.ClaimTurn(childRequest, "model", Instant 89L))
                                    "clearing the parent goal retains the independent assignment limit")
                testCase "parent cancellation and child deadlines produce durable terminal reports"
                <| fun () ->
                    temporary (fun root ->
                        use store = Store.openDirectory root |> ok
                        let parent, calls = prepare store root 2
                        let cancelled, _ = start store calls[0]
                        let _, attempt = store.ClaimCall(limits, calls[1].id, Instant 3L) |> ok

                        let brief =
                            { definition =
                                { objective = exact "Work before the deadline."
                                  requiredChecks = Set.empty
                                  deadline = Some(Instant 5L) }
                              inputs = body "context"
                              binding = calls[1].binding
                              goal = false }

                        let expired = store.StartChild(limits, calls[1].id, brief) |> ok

                        store.CompleteCall(
                            limits,
                            attempt.id,
                            CallOutcome.Returned(ToolOutput.Content(Some(body "pending"))),
                            Instant 4L
                        )
                        |> ok
                        |> ignore

                        Expect.equal
                            (store.AdvanceChildren(limits, Instant 5L, (fun _ _ -> Error "No checks")) |> ok)
                            1
                            "deadline ends only its child"

                        Expect.equal (store.SessionState expired |> ok) "ended" "expired task ends"

                        store.ApplyControl(limits, parent, "cancel", owner, SessionControl.Cancel, Instant 6L)
                        |> ok
                        |> ignore

                        Expect.isTrue
                            (store.Controls cancelled |> ok).ended
                            "cancel prevents further child dispatch immediately"

                        Expect.isTrue
                            (store.HasPendingChildReport(Instant 10L) |> ok)
                            "cancelled child still owes a terminal report before the scan"

                        Expect.equal
                            (store.AdvanceChildren(limits, Instant 7L, (fun _ _ -> Error "No checks")) |> ok)
                            1
                            "cancelled report commits"

                        Expect.isFalse
                            (store.PendingInputs parent
                             |> ok
                             |> List.exists (fun input -> input.kind = InputKind.DeferredResult))
                            "cancelled reports cannot wake the parent") ] ]
