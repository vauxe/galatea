module Galatea.Runtime.GoalTests

open System
open System.IO
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.Core

let private ok =
    function
    | Ok value -> value
    | Error error -> failtestf "%A" error

let private limits =
    { maxParts = 32
      maxInlineUtf8Bytes = 65536L
      maxReferencedBytes = 1048576L
      maxPreviewUtf8Bytes = 1024L }

let private text value = ExactText.tryCreate 4096L value |> ok
let private body value = Content.text limits value |> ok

let private owner = InputSource.User

let private definition objective =
    { objective = text objective
      requiredChecks = set [ "tests" ]
      deadline = None }

let private checkBinding =
    ToolAdapter.binding "check-v1" ReplayPolicy.Repeatable (fun _ _ -> Ok None)

let private goalForChecks (store: Store) session instant =
    store.ApplyControl(
        limits,
        session,
        "completion-goal",
        owner,
        SessionControl.Goal(0L, Some(definition "Finish checked output")),
        instant
    )
    |> ok
    |> ignore

    store.Goal session |> ok |> Option.get

let private temporary action =
    let root =
        Path.Combine(Path.GetTempPath(), "galatea-goals-" + Guid.NewGuid().ToString("N"))

    try
        action root
    finally
        if Directory.Exists root then
            Directory.Delete(root, true)

let private prepare (store: Store) root =
    store.ConfigureChecks(set [ "tests" ])

    store.AdmitMessage(
        limits,
        { requestId = "message"
          selector = "main"
          requestedWorkdir = None
          binding =
            { model = "test"
              dialect = "test"
              reasoningEffort = None
              workingDirectory = root
              tools = Set.empty
              readScope = [ root ]
              writeScope = [] }
          content = body "Work on this task." }
    )
    |> ok
    |> _.session

let private ready (store: Store) session =
    store.PendingInputs session
    |> ok
    |> List.filter (fun input -> input.kind = InputKind.Continuation)

let private checkCalls (store: Store) root names =
    let session = prepare store root
    let current = store.Session session |> ok |> Option.get
    let inputs = store.PendingInputs session |> ok

    let declarations =
        names
        |> List.distinct
        |> List.map (fun name ->
            { name = name
              description = name
              inputSchema = text "{}"
              contractKey = name })

    let request: TurnRequest =
        { session = session
          purpose = ModelPurpose.Respond
          binding = current.binding
          prefix = body "instructions"
          prefixDigest = "prefix"
          tools = declarations
          conversation = Transcript.appendInputs [] inputs
          envelopes = []
          inputs = inputs |> List.map _.id }

    let _, attempt = store.ClaimTurn(request, "model", Instant 1L) |> ok

    let response: TurnResponse =
        { items =
            names
            |> List.mapi (fun index name ->
                ModelItem.ToolCall
                    { name = name
                      providerCallId = string index
                      arguments = text """{"name":"tests"}""" })
          envelope = None
          visibleReasoning = None
          stopReason = StopReason.ToolUse
          usage = ModelUsage.unknown }

    let _, calls, _ =
        store.CommitTurn(limits, attempt.id, response, checkBinding, Instant 2L) |> ok

    session, calls

/// A committed completion decision and its running Runtime-owned check.
let private beginVerification (store: Store) root deadline =
    let session = prepare store root

    store.ApplyControl(
        limits,
        session,
        "grant",
        owner,
        SessionControl.Bind
            { BindingChange.empty with
                tools = Some(set [ "check" ]) },
        Instant 1L
    )
    |> ok
    |> ignore

    store.ApplyControl(
        limits,
        session,
        "goal",
        owner,
        SessionControl.Goal(
            0L,
            Some
                { definition "Finish" with
                    deadline = deadline }
        ),
        Instant 2L
    )
    |> ok
    |> ignore

    let inputs = store.PendingInputs session |> ok

    let request: TurnRequest =
        { session = session
          purpose = ModelPurpose.Respond
          binding = (store.Session session |> ok |> Option.get).binding
          prefix = body "instructions"
          prefixDigest = "prefix"
          tools = [ GoalTool.declaration ]
          conversation = Transcript.appendInputs [] inputs
          envelopes = []
          inputs = inputs |> List.map _.id }

    let _, model = store.ClaimTurn(request, "model", Instant 3L) |> ok

    let response: TurnResponse =
        { items =
            [ ModelItem.ToolCall
                  { name = "goal_decide"
                    providerCallId = "complete"
                    arguments = text """{"action":"complete","reason":"Finished."}""" } ]
          envelope = None
          visibleReasoning = None
          stopReason = StopReason.ToolUse
          usage = ModelUsage.unknown }

    let _, calls, _ =
        store.CommitTurn(
            limits,
            model.id,
            response,
            (fun _ _ -> Ok(GoalTool.fingerprint, ReplayPolicy.Repeatable, None)),
            Instant 4L
        )
        |> ok

    let _, decision = store.ClaimCall(limits, calls.Head.id, Instant 5L) |> ok

    store.CompleteCall(
        limits,
        decision.id,
        CallOutcome.Returned(ToolOutput.Content None),
        Instant 6L,
        goalBinding = checkBinding
    )
    |> ok
    |> ignore

    let goal = store.Goal session |> ok |> Option.get
    Expect.equal goal.state WorkState.Verifying "completion awaits checks"

    let _, check =
        store.ClaimCall(limits, List.exactlyOne goal.verificationCalls, Instant 7L)
        |> ok

    session, request, check

let private completeVerificationCheck (store: Store) (check: Attempt) verdict =
    store.CompleteCall(
        limits,
        check.id,
        CallOutcome.Returned(
            ToolOutput.Check
                { checkName = "tests"
                  verdict = verdict
                  details = body "Observed check result." }
        ),
        Instant 8L
    )
    |> ok
    |> ignore

let tests =
    testList
        "goals"
        [ testList
              "integration"
              [ testCase "goal updates reject stale revisions and preserve duplicate receipts"
                <| fun () ->
                    temporary (fun root ->
                        use store = Store.openDirectory root |> ok
                        let session = prepare store root

                        let change id revision value =
                            store.ApplyControl(
                                limits,
                                session,
                                id,
                                owner,
                                SessionControl.Goal(revision, value),
                                Instant 1L
                            )

                        let first = change "create" 0L (Some(definition "original")) |> ok
                        change "other" 1L (Some(definition "newer")) |> ok |> ignore
                        let before = store.PendingInputs session |> ok

                        Expect.isError
                            (change "stale" 1L (Some(definition "stale draft")))
                            "unseen concurrent edit is rejected"

                        Expect.equal
                            (store.PendingInputs session |> ok)
                            before
                            "conflict admits no input or continuation"

                        Expect.equal
                            (store.Goal session |> ok |> Option.get).definition.objective
                            (text "newer")
                            "newer definition survives"

                        let duplicate = change "create" 0L (Some(definition "original")) |> ok
                        Expect.equal duplicate.input first.input "redelivery keeps its receipt after revision changes"
                        Expect.isTrue duplicate.duplicate "revision guard runs after deduplication"

                        Expect.isError
                            (change "create" 1L (Some(definition "original")))
                            "precondition belongs to request identity"

                        Expect.isError (change "clear-stale" 1L None) "stale clear cannot cancel newer work"
                        change "clear" 2L None |> ok |> ignore

                        Expect.equal
                            (store.Goal session |> ok |> Option.get).revision
                            3L
                            "clearing invalidates old drafts"

                        Expect.isError
                            (change "after-clear" 2L (Some(definition "stale")))
                            "cleared goal cannot be revived by an old draft"

                        change "fresh" 3L (Some(definition "fresh")) |> ok |> ignore

                        store.ApplyControl(limits, session, "cancel", owner, SessionControl.Cancel, Instant 2L)
                        |> ok
                        |> ignore

                        Expect.isError
                            (change "after-cancel" 4L (Some(definition "stale")))
                            "cancelled goal cannot be revived by an old draft")
                testCase "cancelling a goal revision stops only its work and retains late outcomes"
                <| fun () ->
                    temporary (fun root ->
                        use store = Store.openDirectory root |> ok
                        let session = prepare store root
                        let binding = (store.Session session |> ok |> Option.get).binding

                        let tool identity =
                            store.Transact(fun transaction ->
                                let call =
                                    { id = CallId.derive [ identity ] |> ok
                                      session = session
                                      position = StoreRecords.nextPosition transaction
                                      parent = None
                                      target = CallTarget.Tool({ name = "work"; arguments = text "{}" }, None)
                                      binding = binding
                                      adapterFingerprint = "work"
                                      replayPolicy = ReplayPolicy.AtMostOnce
                                      exclusionKey = None }

                                StoreRecords.appendCall transaction call
                                call)
                            |> ok

                        let unrelated = tool "ordinary"

                        store.ApplyControl(
                            limits,
                            session,
                            "goal1",
                            owner,
                            SessionControl.Goal(0L, Some(definition "First objective")),
                            Instant 1L
                        )
                        |> ok
                        |> ignore

                        let queued = tool "queued"
                        let active = tool "running"
                        let _, effect = store.ClaimCall(limits, active.id, Instant 2L) |> ok
                        let inputs = store.PendingInputs session |> ok

                        let request: TurnRequest =
                            { session = session
                              purpose = ModelPurpose.Respond
                              binding = binding
                              prefix = body "instructions"
                              prefixDigest = "instructions"
                              tools = []
                              conversation = Transcript.appendInputs [] inputs
                              envelopes = []
                              inputs = inputs |> List.map _.id }

                        let model, attempt = store.ClaimTurn(request, "model", Instant 3L) |> ok

                        store.ApplyControl(
                            limits,
                            session,
                            "goal2",
                            owner,
                            SessionControl.Goal(1L, Some(definition "New objective")),
                            Instant 4L
                        )
                        |> ok
                        |> ignore

                        let newer = tool "new-goal"
                        let ready = store.PendingInputs session |> ok |> List.map _.id

                        store.Transact(fun transaction ->
                            StoreRecords.cancelCalls transaction limits session (Instant 5L) (Some 1L))
                        |> ok
                        |> ignore

                        Expect.isTrue (store.CallCancelled model.id |> ok) "old running model is signalled"

                        Expect.isFalse
                            (store.CallCancelled unrelated.id |> ok)
                            "ordinary earlier work remains authorized"

                        Expect.isFalse (store.CallCancelled newer.id |> ok) "new revision remains authorized"

                        Expect.equal
                            (store.PendingInputs session |> ok |> List.map _.id)
                            ready
                            "new guidance and continuation survive"

                        let response =
                            { items = [ ModelItem.Text(body "Late old reply") ]
                              envelope = None
                              visibleReasoning = None
                              stopReason = StopReason.Natural
                              usage =
                                { ModelUsage.unknown with
                                    inputTokens = Some 5L
                                    outputTokens = Some 6L } }

                        let completed, actions, replies =
                            store.CommitTurn(
                                limits,
                                attempt.id,
                                response,
                                (fun _ _ -> failtest "cancelled model admitted an action"),
                                Instant 6L
                            )
                            |> ok

                        Expect.isEmpty actions "a late old response cannot create task actions"
                        Expect.isEmpty replies "old goal text is not published"
                        Expect.equal completed.usage.outputTokens (Some 6L) "known usage is retained"

                        store.CompleteCall(
                            limits,
                            effect.id,
                            CallOutcome.Returned(ToolOutput.Content(Some(body "known effect"))),
                            Instant 7L
                        )
                        |> ok
                        |> ignore

                        let outcomes = store.Attempts() |> ok

                        Expect.isTrue
                            (outcomes
                             |> List.exists (fun item ->
                                 item.call = active.id
                                 && item.outcome = Some(
                                     CallOutcome.Returned(
                                         AttemptOutput.Tool(ToolOutput.Content(Some(body "known effect")))
                                     )
                                 )))
                            "known tool effect is not erased"

                        Expect.isTrue
                            (outcomes
                             |> List.exists (fun item ->
                                 item.call = queued.id
                                 && match item.outcome with
                                    | Some(CallOutcome.Refused _) -> true
                                    | _ -> false))
                            "unstarted work is conclusively refused"

                        Expect.equal
                            (store.EligibleCalls(session, Instant 8L) |> ok |> List.map _.id |> Set.ofList)
                            (set [ unrelated.id; newer.id ])
                            "only unaffected work remains eligible"

                        let pending = store.PendingInputs session |> ok

                        let next =
                            { request with
                                inputs = pending |> List.map _.id
                                conversation = Transcript.appendInputs [] pending }

                        let replacement, _ = store.ClaimTurn(next, "model", Instant 9L) |> ok

                        Expect.notEqual
                            replacement.id
                            model.id
                            "new goal continuation gives the replacement request a new identity")
                testCase "completion runs every required check on the current state before the goal ends"
                <| fun () ->
                    for verdict in [ CheckVerdict.Pass; CheckVerdict.Fail ] do
                        temporary (fun root ->
                            use store = Store.openDirectory root |> ok
                            let session = prepare store root

                            store.ApplyControl(
                                limits,
                                session,
                                "grant",
                                owner,
                                SessionControl.Bind
                                    { BindingChange.empty with
                                        tools = Some(set [ "check" ]) },
                                Instant 1L
                            )
                            |> ok
                            |> ignore

                            store.ApplyControl(
                                limits,
                                session,
                                "goal",
                                owner,
                                SessionControl.Goal(0L, Some(definition "Work")),
                                Instant 2L
                            )
                            |> ok
                            |> ignore

                            let reference =
                                store.RetainContent(4096L, "text/plain", None, Utf8.encode "check log") |> ok

                            let mutable checks = 0

                            let adapter =
                                { declaration =
                                    { name = "check"
                                      description = "test checker"
                                      contractKey = "check"
                                      inputSchema = text "{}" }
                                  isAvailable = fun _ -> true
                                  bind = checkBinding
                                  reconcile = None
                                  execute =
                                    fun _ _ _ ->
                                        checks <- checks + 1

                                        Task.FromResult(
                                            CallOutcome.Returned(
                                                ToolOutput.Check
                                                    { checkName = "tests"
                                                      verdict = verdict
                                                      details =
                                                        AgentContent.tryCreate
                                                            limits
                                                            [ ContentPart.Reference reference ]
                                                        |> ok }
                                            )
                                        ) }

                            let mutable turns = 0

                            let decide () =
                                Task.FromResult(
                                    CallOutcome.Returned
                                        { items =
                                            [ ModelItem.ToolCall
                                                  { name = "goal_decide"
                                                    providerCallId = "decision-" + string turns
                                                    arguments =
                                                      text """{"action":"complete","reason":"The work is done."}""" } ]
                                          envelope = None
                                          visibleReasoning = None
                                          stopReason = StopReason.ToolUse
                                          usage = ModelUsage.unknown }
                                )

                            let execution =
                                Execution(
                                    store,
                                    { context = ContextPolicy.defaults
                                      contentLimits = limits
                                      model =
                                        fun _ ->
                                            { adapter = "model"
                                              turn =
                                                fun _ _ _ ->
                                                    turns <- turns + 1
                                                    decide () }
                                      compactionModel = None
                                      tools = [ adapter ]
                                      toolPublication = ToolPublicationPolicy.empty
                                      prefix = fun _ -> body "instructions"
                                      presentation = fun _ -> None
                                      notify = ignore
                                      clock = fun () -> Instant 7L
                                      attemptTimeout = TimeSpan.FromSeconds 3.
                                      inlineResultBytes = 4096L
                                      resultWindow = TimeSpan.Zero
                                      limits = ExecutionLimits.defaults }
                                )

                            execution.RunUntilIdle(session, CancellationToken.None).GetAwaiter().GetResult()
                            let goal = store.Goal session |> ok |> Option.get
                            let latest = store.LatestChecks session |> ok |> List.exactlyOne

                            Expect.equal
                                goal.verificationCalls
                                (if verdict = CheckVerdict.Pass then [ latest.call ] else [])
                                "only accepted verification remains attached to the work; failed checks remain in history"

                            let conversation, _ = store.Conversation(session, limits) |> ok

                            Expect.isTrue
                                (Context.closed (
                                    Transcript.appendInputs conversation (store.PendingInputs session |> ok)
                                ))
                                "no unmatched native result"

                            Expect.isFalse
                                (conversation
                                 |> List.exists (function
                                     | TranscriptItem.ToolCall call -> call.name = "check"
                                     | _ -> false))
                                "Runtime checks have no fabricated native call"

                            Expect.isTrue
                                (store.CanReadContent(session, ExactContentRef.digest reference) |> ok)
                                "the Session can inspect its check log"

                            if verdict = CheckVerdict.Pass then
                                Expect.equal turns 1 "a verified completion needs no extra model turn"
                                Expect.equal checks 1 "Runtime ran the required check once"
                                Expect.equal goal.state WorkState.Completed "passing checks complete the goal"
                                Expect.isFalse (store.HasUsefulInput session |> ok) "completion leaves no work"
                            else
                                Expect.notEqual
                                    goal.state
                                    WorkState.Completed
                                    "a failed check never completes the goal"

                                Expect.isTrue
                                    (conversation
                                     |> List.exists (function
                                         | TranscriptItem.Input(_, content) ->
                                             (Content.preview content).Contains "Completion was not verified"
                                         | _ -> false))
                                    "the model learns which check failed"

                                Expect.equal
                                    turns
                                    ExecutionLimits.defaults.maxGoalContinuations
                                    "repeated unverified completions use the bounded continuation allowance"

                                Expect.isTrue
                                    (store.Controls session |> ok).paused
                                    "the exhausted allowance pauses work")
                testCase "a missing completion checker refuses the decision without admitting partial checks"
                <| fun () ->
                    temporary (fun root ->
                        use store = Store.openDirectory root |> ok
                        let session = prepare store root
                        store.ConfigureChecks(set [ "a"; "z" ])

                        store.ApplyControl(
                            limits,
                            session,
                            "grant",
                            owner,
                            SessionControl.Bind
                                { BindingChange.empty with
                                    tools = Some(set [ "check" ]) },
                            Instant 1L
                        )
                        |> ok
                        |> ignore

                        store.ApplyControl(
                            limits,
                            session,
                            "goal",
                            owner,
                            SessionControl.Goal(
                                0L,
                                Some
                                    { definition "Finish" with
                                        requiredChecks = set [ "a"; "z" ] }
                            ),
                            Instant 2L
                        )
                        |> ok
                        |> ignore
                        // The saved goal survives a restart with a reduced checker configuration.
                        store.ConfigureChecks(set [ "a" ])
                        let inputs = store.PendingInputs session |> ok

                        let request: TurnRequest =
                            { session = session
                              purpose = ModelPurpose.Respond
                              binding = (store.Session session |> ok |> Option.get).binding
                              prefix = body "instructions"
                              prefixDigest = "prefix"
                              tools = [ GoalTool.declaration ]
                              conversation = Transcript.appendInputs [] inputs
                              envelopes = []
                              inputs = inputs |> List.map _.id }

                        let _, parent = store.ClaimTurn(request, "model", Instant 3L) |> ok

                        let response: TurnResponse =
                            { items =
                                [ ModelItem.ToolCall
                                      { name = "goal_decide"
                                        providerCallId = "done"
                                        arguments = text """{"action":"complete","reason":"Finished."}""" } ]
                              envelope = None
                              visibleReasoning = None
                              stopReason = StopReason.ToolUse
                              usage = ModelUsage.unknown }

                        let _, calls, _ =
                            store.CommitTurn(
                                limits,
                                parent.id,
                                response,
                                (fun _ _ -> Ok(GoalTool.fingerprint, ReplayPolicy.Repeatable, None)),
                                Instant 4L
                            )
                            |> ok

                        let _, attempt = store.ClaimCall(limits, calls.Head.id, Instant 5L) |> ok
                        let before = store.Calls() |> ok |> List.map fst
                        let bound = ResizeArray<string>()

                        let bind id (request: ToolRequest) =
                            bound.Add(ExactText.value request.arguments)

                            if (ExactText.value request.arguments).Contains "\"z\"" then
                                Error "Unknown configured check: z."
                            else
                                checkBinding id request

                        let completed, receipt =
                            store.CompleteCall(
                                limits,
                                attempt.id,
                                CallOutcome.Returned(ToolOutput.Content None),
                                Instant 6L,
                                goalBinding = bind
                            )
                            |> ok

                        match completed.outcome with
                        | Some(CallOutcome.Refused problem) ->
                            Expect.stringContains
                                (Content.preview problem.detail)
                                "Unknown configured check: z"
                                "binding failure is returned to the model"
                        | outcome -> failtestf "Expected a refused decision, got %A" outcome

                        Expect.equal bound.Count 2 "the later binding fails after an earlier success"
                        Expect.equal (store.Calls() |> ok |> List.map fst) before "no partial check admission"
                        Expect.isSome receipt "the decision keeps its native result"
                        Expect.isTrue (store.HasUsefulInput session |> ok) "the model can correct the decision"
                        let goal = store.Goal session |> ok |> Option.get
                        Expect.equal goal.state WorkState.Active "failed admission cannot start verification"
                        Expect.equal goal.continuations 1 "the rejected decision consumes its allowance"
                        // The next ordinary model turn can still be claimed.
                        let history, envelopes = store.Conversation(session, limits) |> ok
                        let pending = store.PendingInputs session |> ok

                        store.ClaimTurn(
                            { request with
                                conversation = Transcript.appendInputs history pending
                                envelopes = envelopes
                                inputs = pending |> List.map _.id },
                            "model",
                            Instant 7L
                        )
                        |> ok
                        |> ignore)
                testCase "unread guidance invalidates verification before settlement and after restart"
                <| fun () ->
                    for restart in [ false; true ] do
                        for settleBeforeResult in [ false; true ] do
                            for verdict in [ CheckVerdict.Pass; CheckVerdict.Fail ] do
                                temporary (fun root ->
                                    let arrange (store: Store) =
                                        let session, request, check = beginVerification store root None

                                        let receipt =
                                            store.AdmitMessage(
                                                limits,
                                                { requestId = "new-guidance"
                                                  selector = "main"
                                                  requestedWorkdir = None
                                                  binding = request.binding
                                                  content = body "Fix the missing requirement before completing." }
                                            )
                                            |> ok

                                        Expect.equal
                                            (store.Goal session |> ok |> Option.get).phase
                                            WorkPhase.Active
                                            "guidance invalidates at admission, before any maintenance scan"

                                        if settleBeforeResult then
                                            store.SettleWorkVerifications(limits, Instant 8L) |> ok |> ignore

                                            Expect.equal
                                                (store.Goal session |> ok |> Option.get).state
                                                WorkState.Active
                                                "guidance invalidates even a running verification"

                                        completeVerificationCheck store check verdict
                                        session, request, receipt

                                    let finish (store: Store) (session, request, receipt: MessageReceipt) =
                                        store.SettleWorkVerifications(limits, Instant 9L) |> ok |> ignore
                                        let goal = store.Goal session |> ok |> Option.get

                                        Expect.equal
                                            goal.state
                                            WorkState.Active
                                            "stale checks cannot finish or fail the revised work"

                                        Expect.equal
                                            goal.continuations
                                            0
                                            "supersession does not spend the continuation allowance"

                                        Expect.isEmpty
                                            goal.verificationCalls
                                            "obsolete checks are not current verification"

                                        let pending = store.PendingInputs session |> ok

                                        Expect.isTrue
                                            (pending |> List.exists (fun input -> input.id = receipt.input))
                                            "guidance remains available to the next request"

                                        let history, envelopes = store.Conversation(session, limits) |> ok

                                        store.ClaimTurn(
                                            { request with
                                                conversation = Transcript.appendInputs history pending
                                                envelopes = envelopes
                                                inputs = pending |> List.map _.id },
                                            "model",
                                            Instant 10L
                                        )
                                        |> ok
                                        |> ignore

                                        Expect.equal
                                            (store.Goal session |> ok |> Option.get).state
                                            WorkState.Active
                                            "the next turn retains authorization to continue"

                                    if restart then
                                        let prepared =
                                            use store = Store.openDirectory root |> ok
                                            arrange store

                                        use reopened = Store.openDirectory root |> ok
                                        finish reopened prepared
                                    else
                                        use store = Store.openDirectory root |> ok
                                        finish store (arrange store))
                testCase "context-only input does not invalidate completed checks"
                <| fun () ->
                    temporary (fun root ->
                        use store = Store.openDirectory root |> ok
                        let session, request, check = beginVerification store root None

                        store.AdmitMessage(
                            limits,
                            { requestId = "context"
                              selector = "main"
                              requestedWorkdir = None
                              binding = request.binding
                              content = body "Additional reference data." },
                            contextOnly = "reference"
                        )
                        |> ok
                        |> ignore

                        completeVerificationCheck store check CheckVerdict.Pass
                        store.SettleWorkVerifications(limits, Instant 9L) |> ok |> ignore

                        Expect.equal
                            (store.Goal session |> ok |> Option.get).state
                            WorkState.Completed
                            "context without requested work does not supersede the decision")
                testCase "verification rechecks its deadline in the completion transaction"
                <| fun () ->
                    temporary (fun root ->
                        use store = Store.openDirectory root |> ok
                        let session, _, check = beginVerification store root (Some(Instant 9L))
                        completeVerificationCheck store check CheckVerdict.Pass
                        store.SettleWorkVerifications(limits, Instant 9L) |> ok |> ignore

                        Expect.equal
                            (store.Goal session |> ok |> Option.get).state
                            WorkState.Failed
                            "passing checks cannot complete an expired goal")
                testCase "a new model turn supersedes an unfinished verification"
                <| fun () ->
                    temporary (fun root ->
                        use store = Store.openDirectory root |> ok
                        let session, _, check = beginVerification store root None

                        store.Transact(fun transaction ->
                            StoreRecords.derivedInput
                                transaction
                                session
                                check.call
                                "followup"
                                InputKind.Continuation
                                (body "Resume work."))
                        |> ok
                        |> ignore

                        Expect.equal
                            (store.Goal session |> ok |> Option.get).state
                            WorkState.Verifying
                            "non-guidance input does not invalidate the candidate at admission"

                        let current = store.Session session |> ok |> Option.get
                        let inputs = store.PendingInputs session |> ok

                        store.ClaimTurn(
                            { session = session
                              purpose = ModelPurpose.Respond
                              binding = current.binding
                              prefix = body "instructions"
                              prefixDigest = "prefix"
                              tools = []
                              conversation =
                                Transcript.appendInputs (store.Conversation(session, limits) |> ok |> fst) inputs
                              envelopes = []
                              inputs = inputs |> List.map _.id },
                            "model",
                            Instant 10L
                        )
                        |> ok
                        |> ignore

                        Expect.equal
                            (store.Goal session |> ok |> Option.get).state
                            WorkState.Active
                            "new work makes the earlier verification obsolete")
                testCase "goal creation revision and redelivery commit one ready continuation"
                <| fun () ->
                    temporary (fun root ->
                        let session, source =
                            use store = Store.openDirectory root |> ok
                            let session = prepare store root

                            let first =
                                store.ApplyControl(
                                    limits,
                                    session,
                                    "goal1",
                                    owner,
                                    SessionControl.Goal(0L, Some(definition "Original task")),
                                    Instant 1L
                                )
                                |> ok

                            let repeated =
                                store.ApplyControl(
                                    limits,
                                    session,
                                    "goal1",
                                    owner,
                                    SessionControl.Goal(0L, Some(definition "Original task")),
                                    Instant 2L
                                )
                                |> ok

                            Expect.isTrue repeated.duplicate "redelivery acknowledged"
                            Expect.equal repeated.input first.input "same authorization"
                            Expect.equal (ready store session).Length 1 "one initial continuation"

                            store.RecordPresentation(
                                limits,
                                session,
                                store.PresentationEpoch session |> ok |> Option.get,
                                None
                            )
                            |> ok

                            Expect.isError
                                (store.ApplyControl(
                                    limits,
                                    session,
                                    "goal1",
                                    owner,
                                    SessionControl.Goal(0L, Some(definition "Changed meaning")),
                                    Instant 3L
                                ))
                                "request identity cannot change its goal"

                            let revised =
                                store.ApplyControl(
                                    limits,
                                    session,
                                    "goal2",
                                    owner,
                                    SessionControl.Goal(1L, Some(definition "Revised task")),
                                    Instant 4L
                                )
                                |> ok

                            let current = store.Goal session |> ok |> Option.get
                            Expect.equal current.revision 2L "revision advances once"
                            Expect.equal current.source revised.input "records its authorizing Input"
                            Expect.equal (ready store session).Length 1 "old continuation retired atomically"

                            store.RecordPresentation(
                                limits,
                                session,
                                store.PresentationEpoch session |> ok |> Option.get,
                                None
                            )
                            |> ok

                            let presented =
                                store.PendingInputs session
                                |> ok
                                |> List.filter (fun input -> input.kind = InputKind.Presentation)
                                |> List.map (fun input -> Content.preview input.content)
                                |> String.concat "\n"

                            Expect.stringContains
                                presented
                                "Revised task"
                                "presentation supplies the current direction"

                            Expect.isFalse
                                (presented.Contains("Original task", StringComparison.Ordinal))
                                "revision retires the old unconsumed presentation"

                            session, revised.input

                        use restored = Store.openDirectory root |> ok
                        let current = restored.Goal session |> ok |> Option.get
                        Expect.equal current.source source "authorization survives restart"
                        Expect.equal current.state WorkState.Active "restart preserves the goal"
                        Expect.equal (ready restored session).Length 1 "restart creates no duplicate continuation")
                testCase "actions from an in-flight turn retain their admitted goal revision"
                <| fun () ->
                    temporary (fun root ->
                        use store = Store.openDirectory root |> ok
                        let session = prepare store root

                        store.ApplyControl(
                            limits,
                            session,
                            "goal1",
                            owner,
                            SessionControl.Goal(0L, Some(definition "First task")),
                            Instant 1L
                        )
                        |> ok
                        |> ignore

                        let inputs = store.PendingInputs session |> ok

                        let declaration: ToolDeclaration =
                            { name = "check"
                              description = "check"
                              inputSchema = text "{}"
                              contractKey = "check-v1" }

                        let request: TurnRequest =
                            { session = session
                              purpose = ModelPurpose.Respond
                              binding = (store.Session session |> ok |> Option.get).binding
                              prefix = body "instructions"
                              prefixDigest = "prefix"
                              tools = [ declaration ]
                              conversation = Transcript.appendInputs [] inputs
                              envelopes = []
                              inputs = inputs |> List.map _.id }

                        let call, attempt = store.ClaimTurn(request, "model", Instant 2L) |> ok

                        store.ApplyControl(
                            limits,
                            session,
                            "goal2",
                            owner,
                            SessionControl.Goal(1L, Some(definition "Revised task")),
                            Instant 3L
                        )
                        |> ok
                        |> ignore

                        let response: TurnResponse =
                            { items =
                                [ ModelItem.ToolCall
                                      { name = "check"
                                        providerCallId = "check"
                                        arguments = text """{"name":"tests"}""" } ]
                              envelope = None
                              visibleReasoning = None
                              stopReason = StopReason.ToolUse
                              usage = ModelUsage.unknown }

                        let _, children, _ =
                            store.CommitTurn(
                                limits,
                                attempt.id,
                                response,
                                (fun _ _ -> Ok("check-v1", ReplayPolicy.Repeatable, None)),
                                Instant 4L
                            )
                            |> ok

                        for recorded in call :: children do
                            let revision =
                                store.Transact(fun transaction ->
                                    StoreRecords.scalar
                                        transaction
                                        "SELECT work_revision FROM calls WHERE id = @id;"
                                        [ "@id", box (CallId.toText recorded.id) ]
                                    |> unbox<int64>)
                                |> ok

                            Expect.equal revision 1L "old work is not relabelled as the new goal revision"

                        Expect.equal
                            (store.Goal session |> ok |> Option.get).revision
                            2L
                            "current direction is independent"

                        Expect.equal (ready store session).Length 1 "the new revision still has its continuation")
                testCase "unknown checks and unauthorized goal controls have no partial effects"
                <| fun () ->
                    temporary (fun root ->
                        use store = Store.openDirectory root |> ok
                        let session = prepare store root

                        let unknown =
                            { definition "Work" with
                                requiredChecks = set [ "unconfigured" ] }

                        Expect.isError
                            (store.ApplyControl(
                                limits,
                                session,
                                "invalid",
                                owner,
                                SessionControl.Goal(0L, Some unknown),
                                Instant 1L
                            ))
                            "missing check refused"

                        Expect.isError
                            (store.ApplyControl(
                                limits,
                                session,
                                "foreign",
                                InputSource.Session(SessionId.ofSelector "another" |> ok),
                                SessionControl.Goal(0L, Some(definition "Work")),
                                Instant 2L
                            ))
                            "source cannot grant a goal"

                        Expect.isNone (store.Goal session |> ok) "nothing persisted"
                        Expect.isEmpty (ready store session) "no orphan continuation"

                        store.ApplyControl(
                            limits,
                            session,
                            "invalid",
                            owner,
                            SessionControl.Goal(0L, Some(definition "Valid now")),
                            Instant 3L
                        )
                        |> ok
                        |> ignore

                        Expect.equal
                            (store.Goal session |> ok |> Option.get).revision
                            1L
                            "a refused request did not reserve the identity")
                testCase "clearing a goal leaves ordinary guidance and cancel cannot revive it"
                <| fun () ->
                    temporary (fun root ->
                        use store = Store.openDirectory root |> ok
                        let session = prepare store root

                        store.ApplyControl(
                            limits,
                            session,
                            "goal",
                            owner,
                            SessionControl.Goal(0L, Some(definition "Work")),
                            Instant 1L
                        )
                        |> ok
                        |> ignore

                        store.ApplyControl(limits, session, "clear", owner, SessionControl.Goal(1L, None), Instant 2L)
                        |> ok
                        |> ignore

                        Expect.equal
                            (store.Goal session |> ok |> Option.get).state
                            WorkState.Cancelled
                            "cleared pursuit is recorded"

                        Expect.isEmpty (ready store session) "queued automatic continuation retired"

                        Expect.isTrue
                            (store.PendingInputs session
                             |> ok
                             |> List.exists (fun input -> input.kind = InputKind.Message))
                            "ordinary guidance remains"

                        store.ApplyControl(
                            limits,
                            session,
                            "next",
                            owner,
                            SessionControl.Goal(2L, Some(definition "Another task")),
                            Instant 3L
                        )
                        |> ok
                        |> ignore

                        store.ApplyControl(limits, session, "cancel", owner, SessionControl.Cancel, Instant 4L)
                        |> ok
                        |> ignore

                        store.ApplyControl(limits, session, "resume", owner, SessionControl.Resume, Instant 5L)
                        |> ok
                        |> ignore

                        Expect.equal
                            (store.Goal session |> ok |> Option.get).state
                            WorkState.Cancelled
                            "resume does not recreate cancelled goals"

                        Expect.isEmpty (ready store session) "old goal stays stopped")
                testCase "failed refused and unknown checker executions supersede an earlier pass"
                <| fun () ->
                    for outcome in
                        [ CallOutcome.Failed(Problem.create (body "checker crashed"))
                          CallOutcome.Refused(Problem.create (body "authority removed"))
                          CallOutcome.Indeterminate(Problem.create (body "connection lost")) ] do
                        temporary (fun root ->
                            use store = Store.openDirectory root |> ok
                            let session, calls = checkCalls store root [ "check"; "check" ]
                            let _, first = store.ClaimCall(limits, calls[0].id, Instant 3L) |> ok

                            let report =
                                { checkName = "tests"
                                  verdict = CheckVerdict.Pass
                                  details = body "passed" }

                            store.CompleteCall(
                                limits,
                                first.id,
                                CallOutcome.Returned(ToolOutput.Check report),
                                Instant 4L
                            )
                            |> ok
                            |> ignore

                            let _, second = store.ClaimCall(limits, calls[1].id, Instant 5L) |> ok
                            store.CompleteCall(limits, second.id, outcome, Instant 6L) |> ok |> ignore

                            let latest = store.LatestChecks session |> ok |> List.exactlyOne

                            Expect.equal latest.call calls[1].id "latest execution owns the result"
                            Expect.equal latest.verdict CheckVerdict.Unknown "old pass cannot hide failed observation")
                testCase "restart and sourced resolution update check evidence through the same attempt boundary"
                <| fun () ->
                    temporary (fun root ->

                        let report =
                            { checkName = "tests"
                              verdict = CheckVerdict.Pass
                              details = body "Observed passing tests." }

                        let session, pending =
                            use store = Store.openDirectory root |> ok
                            let session, calls = checkCalls store root [ "check"; "check" ]
                            let _, first = store.ClaimCall(limits, calls[0].id, Instant 3L) |> ok

                            store.CompleteCall(
                                limits,
                                first.id,
                                CallOutcome.Returned(ToolOutput.Check report),
                                Instant 4L
                            )
                            |> ok
                            |> ignore

                            store.ClaimCall(limits, calls[1].id, Instant 5L) |> ok |> ignore
                            session, calls[1].id

                        use store = Store.openDirectory root |> ok
                        store.AbandonRunning(limits, Instant 6L) |> ok |> ignore

                        let interrupted = store.LatestChecks session |> ok |> List.exactlyOne

                        Expect.equal interrupted.call pending "interruption belongs to the latest checker"

                        Expect.equal
                            interrupted.verdict
                            CheckVerdict.Unknown
                            "interruption supersedes the previous passing check"

                        store.ConfigureChecks(set [ "tests" ])

                        store.Resolve(
                            limits,
                            pending,
                            "confirmed",
                            owner,
                            BlockedCallResolution.Returned(ToolOutput.Check report),
                            Instant 7L
                        )
                        |> ok
                        |> ignore

                        let resolved = store.LatestChecks session |> ok |> List.exactlyOne

                        Expect.equal resolved.verdict CheckVerdict.Pass "sourced receipt resolves the actual check"
                        Expect.isGreaterThan resolved.position interrupted.position "confirmation is new evidence")
                testCase "check receipts commit with their result and keep the latest verdict"
                <| fun () ->
                    temporary (fun root ->

                        let session, lastCall =
                            use store = Store.openDirectory root |> ok
                            let session, calls = checkCalls store root [ "check"; "check"; "echo"; "check" ]

                            let receipt verdict =
                                { checkName = "tests"
                                  verdict = verdict
                                  details = body "Observed result." }

                            for index, verdict in
                                [ 0, CheckVerdict.Pass; 1, CheckVerdict.Unknown; 2, CheckVerdict.Pass ] do
                                let _, attempt =
                                    store.ClaimCall(limits, calls[index].id, Instant(int64 (3 + index * 2))) |> ok

                                let output =
                                    if index = 2 then
                                        Expect.isError
                                            (store.CompleteCall(
                                                limits,
                                                attempt.id,
                                                CallOutcome.Returned(ToolOutput.Check(receipt verdict)),
                                                Instant(int64 (4 + index * 2))
                                            ))
                                            "ordinary tools cannot claim the check output contract"

                                        ToolOutput.Content(Some(CheckResults.content None (receipt verdict)))
                                    else
                                        ToolOutput.Check(receipt verdict)

                                store.CompleteCall(
                                    limits,
                                    attempt.id,
                                    CallOutcome.Returned output,
                                    Instant(int64 (4 + index * 2))
                                )
                                |> ok
                                |> ignore

                            let evidence = store.LatestChecks session |> ok
                            Expect.equal evidence.Length 1 "one latest verdict per requirement"

                            Expect.equal
                                evidence.Head.call
                                calls[1].id
                                "ordinary tool output cannot forge check evidence"

                            Expect.equal
                                evidence.Head.verdict
                                CheckVerdict.Unknown
                                "new uncertainty supersedes an old pass"

                            let _, unknown = store.ClaimCall(limits, calls[3].id, Instant 10L) |> ok

                            let undetermined =
                                { checkName = "tests"
                                  verdict = CheckVerdict.Unknown
                                  details = body "The result could not be established." }

                            store.CompleteCall(
                                limits,
                                unknown.id,
                                CallOutcome.Returned(ToolOutput.Check undetermined),
                                Instant 11L
                            )
                            |> ok
                            |> ignore

                            Expect.equal
                                (store.LatestChecks session |> ok |> List.exactlyOne).call
                                calls[3].id
                                "the newest receipt is the latest verdict"

                            session, calls[3].id

                        use restored = Store.openDirectory root |> ok

                        Expect.equal
                            (restored.LatestChecks session |> ok |> List.exactlyOne).call
                            lastCall
                            "check receipt survives restart")
                testCase "check evidence comes from the typed result rather than its display text"
                <| fun () ->
                    temporary (fun root ->
                        use store = Store.openDirectory root |> ok
                        let session, calls = checkCalls store root [ "check" ]
                        let _, attempt = store.ClaimCall(limits, calls.Head.id, Instant 3L) |> ok

                        let passing =
                            { checkName = "tests"
                              verdict = CheckVerdict.Pass
                              details = body "passed" }

                        let spoofed = CheckResults.content None passing

                        Expect.isError
                            (store.CompleteCall(
                                limits,
                                attempt.id,
                                CallOutcome.Returned(ToolOutput.Content(Some spoofed)),
                                Instant 4L
                            ))
                            "display text cannot become check evidence"

                        let observed =
                            { passing with
                                verdict = CheckVerdict.Fail
                                details = spoofed }

                        store.CompleteCall(
                            limits,
                            attempt.id,
                            CallOutcome.Returned(ToolOutput.Check observed),
                            Instant 5L
                        )
                        |> ok
                        |> ignore

                        Expect.equal
                            (store.LatestChecks session |> ok |> List.exactlyOne).verdict
                            CheckVerdict.Fail
                            "typed observation wins over a pass in the details")
                testCase "a mismatched check report rolls back both receipt and native result"
                <| fun () ->
                    temporary (fun root ->
                        use store = Store.openDirectory root |> ok
                        let session, calls = checkCalls store root [ "check" ]
                        let _, attempt = store.ClaimCall(limits, calls.Head.id, Instant 3L) |> ok

                        let report: CheckReport =
                            { checkName = "wrong"
                              verdict = CheckVerdict.Pass
                              details = body "Result" }

                        Expect.isError
                            (store.CompleteCall(
                                limits,
                                attempt.id,
                                CallOutcome.Returned(ToolOutput.Check report),
                                Instant 4L
                            ))
                            "mismatched evidence refused"

                        Expect.equal (store.CallState calls.Head.id |> ok) "running" "no partial execution receipt"
                        Expect.isEmpty (store.LatestChecks session |> ok) "no partial evidence"

                        Expect.isFalse
                            (store.PendingInputs session
                             |> ok
                             |> List.exists (fun input ->
                                 match input.kind with
                                 | InputKind.ToolResult _ -> true
                                 | _ -> false))
                            "no native result delivered"

                        store.CompleteCall(
                            limits,
                            attempt.id,
                            CallOutcome.Returned(ToolOutput.Check { report with checkName = "tests" }),
                            Instant 5L
                        )
                        |> ok
                        |> ignore

                        Expect.equal (store.LatestChecks session |> ok).Length 1 "valid verdict commits once") ] ]
