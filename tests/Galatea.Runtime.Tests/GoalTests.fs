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

let private owner =
    { principal = "owner"
      channel = "test"
      origin = InputOrigin.Principal }

let private definition objective =
    { objective = text objective
      requiredChecks = set [ "tests" ]
      deadline = None }

let private checkBinding =
    ToolAdapter.binding "check-v1" ReplayPolicy.Repeatable (fun _ _ -> Ok None)

let private completion version calls =
    { action = GoalAction.Complete(Map.ofList [ "tests", version ], calls)
      reason = text "The required check passed." }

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
          source = owner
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
                                     CallOutcome.Returned(AttemptOutput.Content(Some(body "known effect")))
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
                testCase "runtime checks share execution and evidence without inventing native tool messages"
                <| fun () ->
                    temporary (fun root ->
                        use store = Store.openDirectory root |> ok
                        let session = prepare store root

                        let binding =
                            { (store.Session session |> ok |> Option.get).binding with
                                tools = set [ "check" ] }

                        store.ApplyControl(
                            limits,
                            session,
                            "grant",
                            owner,
                            SessionControl.Bind
                                { BindingChange.empty with
                                    tools = Some binding.tools },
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

                        let parent, attempt = store.ClaimTurn(request, "model", Instant 3L) |> ok

                        let response =
                            { items = []
                              envelope = None
                              visibleReasoning = None
                              stopReason = StopReason.Natural
                              usage = ModelUsage.unknown }

                        store.CommitTurn(
                            limits,
                            attempt.id,
                            response,
                            (fun _ _ -> failtest "No native tools requested"),
                            Instant 4L
                        )
                        |> ok
                        |> ignore

                        let version = ContentDigest.compute (Utf8.encode "artifact")

                        let reference =
                            store.RetainContent(4096L, "text/plain", None, Utf8.encode "check log") |> ok

                        let report =
                            { requirement = "tests"
                              version = Some version
                              verdict = CheckVerdict.Pass
                              details = AgentContent.tryCreate limits [ ContentPart.Reference reference ] |> ok }

                        let adapter =
                            { declaration =
                                { name = "check"
                                  description = "test checker"
                                  contractKey = "check"
                                  inputSchema = text "{}" }
                              isAvailable = fun _ -> true
                              bind = ToolAdapter.binding "check-v1" ReplayPolicy.Repeatable (fun _ _ -> Ok None)
                              reconcile = None
                              execute = fun _ _ _ -> Task.FromResult(CallOutcome.Returned(ToolOutput.Check report)) }

                        let admitCheck () =
                            store.Transact(fun transaction ->
                                CheckWork.admit
                                    transaction
                                    session
                                    parent
                                    [ "fixture-internal-check"; AttemptId.toText attempt.id ]
                                    (set [ "tests" ])
                                    true
                                    adapter.bind)
                            |> ok
                            |> List.exactlyOne
                            |> fst

                        let check = admitCheck ()
                        Expect.equal (admitCheck ()).id check.id "same internal identity does not duplicate checks"

                        let _, checking = store.ClaimCall(limits, check.id, Instant 5L) |> ok

                        store.CompleteCall(
                            limits,
                            checking.id,
                            CallOutcome.Returned(ToolOutput.Check report),
                            Instant 6L
                        )
                        |> ok
                        |> ignore

                        Expect.isFalse
                            (store.HasUsefulInput session |> ok)
                            "internal check does not fabricate a message"

                        store.PrepareGoalWork(session, limits) |> ok |> ignore
                        let mutable turns = 0

                        let execution =
                            Execution(
                                store,
                                { context = ContextPolicy.defaults
                                  contentLimits = limits
                                  model =
                                    fun _ ->
                                        { adapter = "model"
                                          turn =
                                            fun _ request _ ->
                                                turns <- turns + 1

                                                Expect.equal
                                                    request.purpose
                                                    ModelPurpose.Respond
                                                    "main model selects completion"

                                                let decision =
                                                    System.Text.Json.JsonSerializer.Serialize
                                                        {| action = "complete"
                                                           reason = "The required check passed."
                                                           versions =
                                                            Map.ofList [ "tests", ContentDigest.toText version ]
                                                           evidence = [ CallId.toText check.id ] |}

                                                Task.FromResult(
                                                    CallOutcome.Returned
                                                        { items =
                                                            [ ModelItem.ToolCall
                                                                  { name = "goal_decide"
                                                                    providerCallId = "decision"
                                                                    arguments = text decision } ]
                                                          envelope = None
                                                          visibleReasoning = None
                                                          stopReason = StopReason.ToolUse
                                                          usage = ModelUsage.unknown }
                                                ) }
                                  compactionModel = None
                                  tools = [ adapter ]
                                  toolPublication = ToolPublicationPolicy.empty
                                  prefix = fun _ -> body "instructions"
                                  presentation = fun _ -> None
                                  reply = fun _ _ _ _ -> Task.FromResult(CallOutcome.Returned None)
                                  notify = ignore
                                  clock = fun () -> Instant 7L
                                  attemptTimeout = TimeSpan.FromSeconds 3.
                                  inlineResultBytes = 4096L
                                  resultWindow = TimeSpan.Zero
                                  limits = ExecutionLimits.defaults }
                            )

                        execution.RunUntilIdle(session, CancellationToken.None).GetAwaiter().GetResult()
                        Expect.equal turns 1 "no separate model assessment"

                        Expect.equal
                            (store.Goal session |> ok |> Option.get).state
                            GoalState.Completed
                            "native completion uses recorded checks"

                        let evidence =
                            store.GoalDecisionContext(session, adapter.bind) |> ok |> List.exactlyOne

                        Expect.equal evidence.call check.id "internal check has an ordinary durable receipt"

                        Expect.isFalse
                            (store.HasUsefulInput session |> ok)
                            "policy consumes the result without an extra normal turn"

                        Expect.isTrue
                            (store.CanReadContent(session, ExactContentRef.digest reference) |> ok)
                            "the Session can inspect its own internal check log"

                        let conversation, _ = store.Conversation(session, limits) |> ok

                        Expect.isTrue
                            (Context.closed (Transcript.appendInputs conversation (store.PendingInputs session |> ok)))
                            "no unmatched native result"

                        Expect.isFalse
                            (conversation
                             |> List.exists (function
                                 | TranscriptItem.ToolCall call -> call.name = "check"
                                 | _ -> false))
                            "internal check has no fabricated native call")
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
                        Expect.equal current.state GoalState.Active "restart preserves the goal"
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
                                        "SELECT goal_revision FROM calls WHERE id = @id;"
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
                                { owner with principal = "another" },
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
                            GoalState.Cancelled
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
                            GoalState.Cancelled
                            "resume does not recreate cancelled goals"

                        Expect.isEmpty (ready store session) "old goal stays stopped")
                testCase "native completion requires visible current evidence for the exact reported version"
                <| fun () ->
                    for case in
                        [ "matching"
                          "wrong-version"
                          "superseded"
                          "unseen"
                          "changed-adapter"
                          "old-version"
                          "old-version-superseded"
                          "old-version-unknown"
                          "old-version-changed-after-request" ] do
                        temporary (fun root ->
                            use store = Store.openDirectory root |> ok
                            let outsideDisplay = case.StartsWith "old-version"

                            let names =
                                if outsideDisplay then
                                    List.replicate 131 "check"
                                elif case = "superseded" || case = "unseen" then
                                    [ "check"; "check" ]
                                else
                                    [ "check" ]

                            let session, checks = checkCalls store root names
                            let version = ContentDigest.compute (Utf8.encode "original artifact")
                            let changedVersion = ContentDigest.compute (Utf8.encode "revised artifact")

                            let report version verdict =
                                { requirement = "tests"
                                  version = version
                                  verdict = verdict
                                  details = body "recorded check" }

                            let settleVersion (check: Call) version verdict =
                                let _, attempt = store.ClaimCall(limits, check.id, Instant 3L) |> ok

                                store.CompleteCall(
                                    limits,
                                    attempt.id,
                                    CallOutcome.Returned(ToolOutput.Check(report version verdict)),
                                    Instant 4L
                                )
                                |> ok
                                |> ignore

                            let settle check verdict =
                                settleVersion check (Some version) verdict

                            settle checks.Head CheckVerdict.Pass

                            if case = "superseded" then
                                settle checks[1] CheckVerdict.Fail

                            if outsideDisplay then
                                for index in 1..129 do
                                    let otherVersion = ContentDigest.compute (Utf8.encode (string index))
                                    settleVersion checks[index] (Some otherVersion) CheckVerdict.Pass

                                let displayed = store.GoalDecisionContext(session, checkBinding) |> ok

                                Expect.isFalse
                                    (displayed |> List.exists (fun item -> item.call = checks.Head.id))
                                    "the cited version is outside the bounded status list"

                                match case with
                                | "old-version-superseded" -> settle checks[130] CheckVerdict.Fail
                                | "old-version-unknown" -> settleVersion checks[130] None CheckVerdict.Unknown
                                | "old-version-changed-after-request" -> ()
                                | _ -> settleVersion checks[130] (Some changedVersion) CheckVerdict.Pass

                            let authorization =
                                store.ApplyControl(
                                    limits,
                                    session,
                                    "goal",
                                    owner,
                                    SessionControl.Goal(0L, Some(definition "Finish the report")),
                                    Instant 5L
                                )
                                |> ok

                            let history, envelopes = store.Conversation(session, limits) |> ok
                            let inputs = store.PendingInputs session |> ok

                            let request: TurnRequest =
                                { session = session
                                  purpose = ModelPurpose.Respond
                                  binding = (store.Session session |> ok |> Option.get).binding
                                  prefix = body "instructions"
                                  prefixDigest = "prefix"
                                  tools = [ GoalTool.declaration ]
                                  conversation = Transcript.appendInputs history inputs
                                  envelopes = envelopes
                                  inputs = inputs |> List.map _.id }

                            let selected = if case = "unseen" then checks[1].id else checks.Head.id

                            let decision =
                                System.Text.Json.JsonSerializer.Serialize
                                    {| action = "complete"
                                       reason = "The artifact is checked."
                                       versions =
                                        Map.ofList
                                            [ "tests",
                                              ContentDigest.toText (
                                                  if case = "wrong-version" then changedVersion else version
                                              ) ]
                                       evidence = [ CallId.toText selected ] |}

                            let bind _ (tool: ToolRequest) =
                                if tool.name = "goal_decide" then
                                    Ok(GoalTool.fingerprint, ReplayPolicy.Repeatable, None)
                                elif tool.name = "check" then
                                    Ok(
                                        (if case = "changed-adapter" then "check-v2" else "check-v1"),
                                        ReplayPolicy.Repeatable,
                                        None
                                    )
                                else
                                    Error "Unknown tool"

                            let _, model = store.ClaimTurn(request, "model", Instant 6L) |> ok

                            let response: TurnResponse =
                                { items =
                                    [ ModelItem.ToolCall
                                          { name = "goal_decide"
                                            providerCallId = "decision"
                                            arguments = text decision } ]
                                  envelope = None
                                  visibleReasoning = None
                                  stopReason = StopReason.ToolUse
                                  usage = ModelUsage.unknown }

                            let _, calls, _ =
                                store.CommitTurn(limits, model.id, response, bind, Instant 7L) |> ok

                            if case = "unseen" then
                                settle checks[1] CheckVerdict.Pass

                            if case = "old-version-changed-after-request" then
                                settle checks[130] CheckVerdict.Fail

                            let _, attempt =
                                store.ClaimCall(limits, (List.exactlyOne calls).id, Instant 8L) |> ok

                            let completed, _ =
                                store.CompleteCall(
                                    limits,
                                    attempt.id,
                                    CallOutcome.Returned(ToolOutput.Content None),
                                    Instant 9L,
                                    goalBinding = bind
                                )
                                |> ok

                            let goal = store.Goal session |> ok |> Option.get
                            Expect.equal goal.source authorization.input "decision preserves authorizing source"

                            if case = "matching" || case = "old-version" then
                                Expect.equal goal.state GoalState.Completed "exact visible evidence permits completion"
                                Expect.equal goal.evidence [ selected ] "completion records the cited checker"
                                Expect.equal goal.lastDecision (Some attempt.id) "records the native decision Attempt"
                            else
                                match completed.outcome with
                                | Some(CallOutcome.Refused _) -> ()
                                | outcome -> failtestf "%s: invalid evidence was accepted: %A" case outcome

                                Expect.equal goal.state GoalState.Active "invalid evidence cannot complete the goal"
                                Expect.isNone goal.lastDecision "a refusal is not a decision")
                testCase "failed refused and unknown checker executions supersede an earlier pass"
                <| fun () ->
                    for outcome in
                        [ CallOutcome.Failed(Problem.create (body "checker crashed"))
                          CallOutcome.Refused(Problem.create (body "authority removed"))
                          CallOutcome.Indeterminate(Problem.create (body "connection lost")) ] do
                        temporary (fun root ->
                            use store = Store.openDirectory root |> ok
                            let session, calls = checkCalls store root [ "check"; "check" ]
                            let version = ContentDigest.compute (Utf8.encode "artifact")
                            let _, first = store.ClaimCall(limits, calls[0].id, Instant 3L) |> ok

                            let report =
                                { requirement = "tests"
                                  version = Some version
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

                            let evidence = store.GoalDecisionContext(session, checkBinding) |> ok
                            let latest = evidence |> List.maxBy _.position

                            Expect.equal latest.call calls[1].id "latest execution owns the evidence"

                            Expect.equal latest.verdict CheckVerdict.Unknown "old pass cannot hide failed observation"

                            Expect.isNone latest.version "no version is invented"

                            Expect.isTrue
                                (evidence
                                 |> List.exists (fun item ->
                                     item.call = calls[0].id && item.verdict = CheckVerdict.Pass))
                                "the earlier pass remains available for completion validation"

                            let goal = goalForChecks store session (Instant 7L)

                            Expect.isError
                                (Goals.validateDecision goal evidence Set.empty (completion version [ calls[0].id ]))
                                "the newer versionless unknown prevents completion with the earlier pass")
                testCase "restart and sourced resolution update check evidence through the same attempt boundary"
                <| fun () ->
                    temporary (fun root ->
                        let version = ContentDigest.compute (Utf8.encode "artifact")

                        let report =
                            { requirement = "tests"
                              version = Some version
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

                        let interrupted =
                            store.GoalDecisionContext(session, checkBinding) |> ok |> List.maxBy _.position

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

                        let resolved =
                            store.GoalDecisionContext(session, checkBinding) |> ok |> List.exactlyOne

                        Expect.equal resolved.verdict CheckVerdict.Pass "sourced receipt resolves the actual check"
                        Expect.isGreaterThan resolved.position interrupted.position "confirmation is new evidence")
                testCase "check receipts commit with their result and keep the latest verdict for exact input"
                <| fun () ->
                    temporary (fun root ->
                        let version = ContentDigest.compute (Utf8.encode "artifact")

                        let session, lastCall =
                            use store = Store.openDirectory root |> ok
                            let session, calls = checkCalls store root [ "check"; "check"; "echo"; "check" ]
                            let goal = goalForChecks store session (Instant 3L)

                            let receipt verdict =
                                { requirement = "tests"
                                  version = Some version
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

                                if index = 0 then
                                    let evidence = store.GoalDecisionContext(session, checkBinding) |> ok

                                    Expect.isOk
                                        (Goals.validateDecision
                                            goal
                                            evidence
                                            Set.empty
                                            (completion version [ calls[0].id ]))
                                        "the passing check applies to its exact version"

                                    let changedVersion = ContentDigest.compute (Utf8.encode "new artifact")

                                    Expect.isError
                                        (Goals.validateDecision
                                            goal
                                            evidence
                                            Set.empty
                                            (completion changedVersion [ calls[0].id ]))
                                        "a passing check cannot complete a different artifact version"

                            let evidence = store.GoalDecisionContext(session, checkBinding) |> ok
                            Expect.equal evidence.Length 1 "one latest verdict per requirement and input version"

                            Expect.equal
                                evidence.Head.call
                                calls[1].id
                                "ordinary tool output cannot forge check evidence"

                            Expect.equal
                                evidence.Head.verdict
                                CheckVerdict.Unknown
                                "new uncertainty supersedes an old pass"

                            Expect.isEmpty
                                (store.GoalDecisionContext(
                                    session,
                                    ToolAdapter.binding "changed-contract" ReplayPolicy.Repeatable (fun _ _ -> Ok None)
                                 )
                                 |> ok)
                                "changed adapters cannot reuse evidence"

                            Expect.isError
                                (Goals.validateDecision goal evidence Set.empty (completion version [ calls[1].id ]))
                                "the latest unknown cannot satisfy the required check"

                            let _, unknown = store.ClaimCall(limits, calls[3].id, Instant 10L) |> ok

                            let noVersion =
                                { requirement = "tests"
                                  version = None
                                  verdict = CheckVerdict.Unknown
                                  details = body "Input version could not be established." }

                            store.CompleteCall(
                                limits,
                                unknown.id,
                                CallOutcome.Returned(ToolOutput.Check noVersion),
                                Instant 11L
                            )
                            |> ok
                            |> ignore

                            Expect.isNone
                                (store.GoalDecisionContext(session, checkBinding) |> ok |> List.maxBy _.position)
                                    .version
                                "unknown can record that no version was established"

                            session, calls[3].id

                        use restored = Store.openDirectory root |> ok

                        Expect.equal
                            (restored.GoalDecisionContext(session, checkBinding)
                             |> ok
                             |> List.maxBy _.position)
                                .call
                            lastCall
                            "check receipt survives restart")
                testCase "check evidence comes from the typed result rather than its display text"
                <| fun () ->
                    temporary (fun root ->
                        use store = Store.openDirectory root |> ok
                        let session, calls = checkCalls store root [ "check" ]
                        let _, attempt = store.ClaimCall(limits, calls.Head.id, Instant 3L) |> ok
                        let version = ContentDigest.compute (Utf8.encode "artifact")

                        let passing =
                            { requirement = "tests"
                              version = Some version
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

                        let evidence = store.GoalDecisionContext(session, checkBinding) |> ok

                        Expect.equal
                            evidence.Head.verdict
                            CheckVerdict.Fail
                            "typed observation wins over a pass in the details"

                        Expect.equal evidence.Head.version (Some version) "the observed version remains attached")
                testCase "a mismatched check report rolls back both receipt and native result"
                <| fun () ->
                    temporary (fun root ->
                        use store = Store.openDirectory root |> ok
                        let session, calls = checkCalls store root [ "check" ]
                        let _, attempt = store.ClaimCall(limits, calls.Head.id, Instant 3L) |> ok
                        let version = ContentDigest.compute (Utf8.encode "artifact")

                        let report: CheckReport =
                            { requirement = "wrong"
                              version = Some version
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
                        Expect.isEmpty (store.GoalDecisionContext(session, checkBinding) |> ok) "no partial evidence"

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
                            CallOutcome.Returned(ToolOutput.Check { report with requirement = "tests" }),
                            Instant 5L
                        )
                        |> ok
                        |> ignore

                        Expect.equal
                            (store.GoalDecisionContext(session, checkBinding) |> ok).Length
                            1
                            "valid verdict commits once") ] ]
