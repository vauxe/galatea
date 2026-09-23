module Galatea.Runtime.ContractTests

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

let private body text = Content.text limits text |> ok
let private exact text = ExactText.tryCreate 65536L text |> ok

let private now () =
    Instant(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())

let private owner =
    { principal = "owner"
      channel = "test"
      origin = InputOrigin.Principal }

let private response items =
    { items = items
      envelope = None
      stopReason = StopReason.Natural
      usage =
        { ModelUsage.unknown with
            inputTokens = Some 1L
            outputTokens = Some 1L } }

let private model action =
    { adapter = "fixture"
      turn = fun _ request _ -> Task.FromResult(CallOutcome.Returned(action request)) }

let private native name =
    ModelItem.ToolCall
        { providerCallId = name
          name = name
          arguments = exact (if name = "check" then "{\"name\":\"artifact\"}" else "{}") }

let private settings adapter tools =
    { context =
        { ContextPolicy.defaults with
            keepRecentTurns = 0 }
      contentLimits = limits
      model = fun _ -> adapter
      compactionModel = None
      tools = tools
      prefix = fun _ -> body "Stable instruction."
      presentation = fun _ -> None
      reply = fun _ _ _ _ -> Task.FromResult(CallOutcome.Returned None)
      notify = ignore
      clock = now
      attemptTimeout = TimeSpan.FromSeconds 5.
      inlineResultBytes = 16384L
      resultWindow = TimeSpan.Zero
      limits = ExecutionLimits.defaults }

let private tool name execute =
    { declaration =
        { name = name
          description = name
          inputSchema = exact "{}"
          contractKey = name }
      isAvailable = fun _ -> true
      bind = ToolAdapter.binding name ReplayPolicy.Repeatable (fun _ _ -> Ok None)
      reconcile = None
      execute = execute }

let private admit (store: Store) root id names =
    store.AdmitMessage(
        limits,
        { requestId = id
          selector = "main"
          source = owner
          requestedWorkdir = None
          binding =
            { model = "fixture"
              dialect = "test"
              reasoningEffort = None
              workingDirectory = root
              tools = Set.ofList names
              readScope = []
              writeScope = [] }
          content = body "Continue the task." }
    )
    |> ok

let private control (store: Store) session id value =
    store.ApplyControl(limits, session, id, owner, value, now ()) |> ok |> ignore

let private run store configuration session =
    use timeout = new CancellationTokenSource(TimeSpan.FromSeconds 10.)
    Execution(store, configuration).RunUntilIdle(session, timeout.Token).GetAwaiter().GetResult()

let private temporary action =
    let root =
        Path.Combine(Path.GetTempPath(), "galatea-contract-" + Guid.NewGuid().ToString("N"))

    try
        use store = Store.openDirectory root |> ok
        action root store
    finally
        if Directory.Exists root then
            Directory.Delete(root, true)

let private text (request: TurnRequest) =
    request.conversation
    |> List.choose (function
        | TranscriptItem.UserInput(_, value) -> Some(Content.preview value)
        | _ -> None)
    |> String.concat "\n"

let tests =
    testList
        "execution contracts"
        [ testList
              "e2e"
              [ testCase "large tool results use references through the loop even when retention fails"
                <| fun () ->
                    for name in [ "large"; "check" ] do
                        for unavailable in [ false; true ] do
                            temporary (fun root store ->
                                store.ConfigureChecks(set [ "artifact" ])
                                let receipt = admit store root "first" [ name ]

                                if unavailable then
                                    File.WriteAllText(Path.Combine(root, "content"), "cannot create directory")

                                let returned = String.replicate 40000 "x"
                                let mutable executed = 0
                                let mutable turns = 0
                                let references = ResizeArray<ExactContentRef>()

                                let adapter =
                                    model (fun request ->
                                        turns <- turns + 1

                                        for item in request.conversation do
                                            match item with
                                            | TranscriptItem.ToolResult(_, value)
                                            | TranscriptItem.UserInput({ origin = InputOrigin.Call _ }, value) ->
                                                AgentContent.references value |> List.iter references.Add

                                                Expect.isLessThan
                                                    (int64 (Content.preview value).Length)
                                                    16384L
                                                    "bounded model result"
                                            | _ -> ()

                                        response (if turns = 1 then [ native name ] else []))

                                let action =
                                    tool name (fun _ _ _ ->
                                        executed <- executed + 1

                                        let value =
                                            if name = "check" then
                                                CheckResults.content
                                                    limits
                                                    { requirement = "artifact"
                                                      version =
                                                        Some(ContentDigest.compute Int64.MaxValue [| 1uy |] |> ok)
                                                      verdict = CheckVerdict.Pass
                                                      details = body returned }
                                            else
                                                body returned

                                        Task.FromResult(CallOutcome.Returned(Some value)))

                                run store (settings adapter [ action ]) receipt.session
                                Expect.equal executed 1 "retention failure never repeats the action"
                                Expect.isNonEmpty references "the model actually receives a reference"
                                let reference = references[0]
                                Expect.equal (ExactContentRef.byteLength reference) 40000L "exact size"

                                Expect.equal
                                    (ExactContentRef.digest reference)
                                    (ContentDigest.compute Int64.MaxValue (Utf8.encode returned) |> ok)
                                    "exact identity"

                                if unavailable then
                                    Expect.isError
                                        (store.ReadContent(reference, 0L, 40000, 65536))
                                        "unavailable is explicit"
                                else
                                    Expect.equal
                                        (store.ReadContent(reference, 0L, 40000, 65536) |> ok |> Utf8.decode)
                                        returned
                                        "readable bytes"

                                let attempt =
                                    store.Attempts()
                                    |> ok
                                    |> List.find (fun attempt ->
                                        match attempt.outcome with
                                        | Some(CallOutcome.Returned(AttemptOutput.Content(Some value))) ->
                                            not (AgentContent.references value).IsEmpty
                                        | _ -> false)

                                Expect.isSome attempt.outcome "returned outcome committed with reference"

                                if name = "check" then
                                    match attempt.outcome with
                                    | Some(CallOutcome.Returned(AttemptOutput.Content(Some value))) ->
                                        Expect.equal
                                            (CheckResults.decode limits value).verdict
                                            CheckVerdict.Pass
                                            "receipt survives retention"
                                    | _ -> failtest "check outcome missing")
                testCase "a binding change during composition is applied before the next dispatch"
                <| fun () ->
                    temporary (fun root store ->
                        let receipt = admit store root "first" []
                        let dispatched = ResizeArray<string>()

                        let adapter =
                            model (fun request ->
                                dispatched.Add request.binding.model
                                response [])

                        let mutable changed = false

                        let prefix (_: Session) =
                            if not changed then
                                changed <- true

                                control
                                    store
                                    receipt.session
                                    "bind"
                                    (SessionControl.Bind
                                        { BindingChange.empty with
                                            model = Some "new-model" })

                            body "Stable instruction."

                        run
                            store
                            { settings adapter [] with
                                prefix = prefix }
                            receipt.session

                        Expect.equal (List.ofSeq dispatched) [ "new-model" ] "stale request never reaches an adapter"

                        Expect.equal
                            (store.Calls()
                             |> ok
                             |> List.filter (fun (call, _) -> call.target = CallTarget.Model)
                             |> List.length)
                            1
                            "stale claim rolls back")
                testCase "notes prepared from an old binding cannot claim the current presentation epoch"
                <| fun () ->
                    temporary (fun root store ->
                        let receipt = admit store root "first" []
                        let oldBinding = (store.Session receipt.session |> ok |> Option.get).binding

                        control
                            store
                            receipt.session
                            "switch"
                            (SessionControl.Bind
                                { BindingChange.empty with
                                    model = Some "model-b" })

                        let epoch = store.PresentationEpoch receipt.session |> ok |> Option.get

                        Expect.isError
                            (store.RecordPresentation(
                                limits,
                                receipt.session,
                                epoch,
                                Some(body "Old scope notes."),
                                expectedBinding = oldBinding
                            ))
                            "a new epoch cannot stamp content prepared under an old scope"

                        let mutable received = ""

                        let configuration =
                            { settings
                                  (model (fun request ->
                                      received <- text request
                                      response []))
                                  [] with
                                presentation = fun session -> Some(body ("Notes for " + session.binding.model)) }

                        run store configuration receipt.session
                        Expect.stringContains received "Notes for model-b" "current notes are rebuilt"
                        Expect.isFalse (received.Contains "Old scope notes") "stale notes never enter history")
                testCase "returning to a prior binding records a new notes presentation"
                <| fun () ->
                    temporary (fun root store ->
                        let receipt = admit store root "first" []
                        let requests = ResizeArray<TurnRequest>()

                        let configuration =
                            { settings
                                  (model (fun request ->
                                      requests.Add request
                                      response []))
                                  [] with
                                presentation = fun _ -> Some(body "Current notes.") }

                        run store configuration receipt.session

                        for id, selected in [ "to-b", "model-b"; "to-a", "fixture" ] do
                            control
                                store
                                receipt.session
                                id
                                (SessionControl.Bind
                                    { BindingChange.empty with
                                        model = Some selected })

                            admit store root ("message-" + id) [] |> ignore
                            run store configuration receipt.session

                        Expect.equal
                            (requests |> Seq.map _.binding.model |> Seq.toList)
                            [ "fixture"; "model-b"; "fixture" ]
                            "each selected binding dispatches"

                        Expect.isFalse (store.Controls receipt.session |> ok).paused "no identity collision"

                        let presentations =
                            store.Conversation(receipt.session, limits)
                            |> ok
                            |> fst
                            |> List.filter (function
                                | TranscriptItem.UserInput({ channel = "context" }, value) ->
                                    Content.preview value = "Current notes."
                                | _ -> false)

                        Expect.equal presentations.Length 3 "each refresh remains in history"

                        let consumed = requests |> Seq.collect _.inputs |> Seq.toList
                        Expect.equal (List.distinct consumed |> List.length) consumed.Length "distinct occurrences"

                        (store :> IDisposable).Dispose()
                        use reopened = Store.openDirectory root |> ok
                        admit reopened root "after-restart" [] |> ignore
                        run reopened configuration receipt.session
                        Expect.equal requests.Count 4 "current presentation survives reopening without collision")
                testCase "model changes between response retries preserve Call identity and recovery"
                <| fun () ->
                    temporary (fun root store ->
                        let receipt = admit store root "first" []
                        let dispatched = ResizeArray<string>()
                        let contexts = ResizeArray<string>()
                        let mutable rebound = false

                        let family (binding: SessionBinding) =
                            { adapter = "fixture:" + binding.model
                              turn =
                                fun context request _ ->
                                    dispatched.Add request.binding.model
                                    contexts.Add context.binding.model

                                    if dispatched.Count < 3 then
                                        Task.FromResult(
                                            CallOutcome.RetryAt(now (), Problem.create (body "Retry later."))
                                        )
                                    else
                                        Task.FromResult(CallOutcome.Returned(response [])) }

                        let notify =
                            function
                            | RuntimeEvent.CallChanged(call, Some _, CallState.Admitted) when
                                call.target = CallTarget.Model && not rebound
                                ->
                                rebound <- true

                                control
                                    store
                                    receipt.session
                                    "switch"
                                    (SessionControl.Bind
                                        { BindingChange.empty with
                                            model = Some "model-b" })
                            | RuntimeEvent.CallChanged(call, Some _, CallState.Admitted) when
                                call.target = CallTarget.Model && dispatched.Count = 2
                                ->
                                control store receipt.session "pause" SessionControl.Pause
                            | _ -> ()

                        let configuration =
                            { settings (model (fun _ -> response [])) [] with
                                model = family
                                notify = notify }

                        run store configuration receipt.session
                        Expect.equal dispatched.Count 2 "pause leaves the second retry durable"
                        (store :> IDisposable).Dispose()
                        use reopened = Store.openDirectory root |> ok
                        let execution = Execution(reopened, configuration)
                        execution.Recover()
                        control reopened receipt.session "resume" SessionControl.Resume
                        use timeout = new CancellationTokenSource(TimeSpan.FromSeconds 10.)
                        execution.RunUntilIdle(receipt.session, timeout.Token).GetAwaiter().GetResult()

                        Expect.equal
                            (Seq.toList dispatched)
                            [ "fixture"; "model-b"; "model-b" ]
                            "retry uses current model"

                        Expect.equal
                            (Seq.toList contexts)
                            (Seq.toList dispatched)
                            "AttemptContext agrees with its request"

                        let calls =
                            reopened.Calls()
                            |> ok
                            |> List.filter (fun (call, _) -> call.target = CallTarget.Model)

                        Expect.equal calls.Length 1 "retries keep the Call"
                        Expect.equal (calls |> List.head |> snd) "settled" "no false fingerprint block"
                        Expect.equal (reopened.Attempts() |> ok |> List.length) 3 "all attempts retained")
                testCase "compaction retries refresh the Session binding while preserving a configured model"
                <| fun () ->
                    for pinned in [ false; true ] do
                        temporary (fun root store ->
                            let receipt = admit store root "first" []
                            let compactions = ResizeArray<TurnRequest>()
                            let mutable rebound = false

                            let family (binding: SessionBinding) =
                                { adapter = "fixture:" + binding.model
                                  turn =
                                    fun context request _ ->
                                        Expect.equal
                                            context.binding
                                            request.binding
                                            "context uses this attempt binding"

                                        match request.purpose with
                                        | ModelPurpose.Compact _ ->
                                            compactions.Add request

                                            if compactions.Count < 3 then
                                                Task.FromResult(
                                                    CallOutcome.RetryAt(now (), Problem.create (body "Retry later."))
                                                )
                                            else
                                                Task.FromResult(
                                                    CallOutcome.Returned(response [ ModelItem.Text(body "Summary.") ])
                                                )
                                        | _ ->
                                            Task.FromResult(
                                                CallOutcome.Returned(
                                                    response [ ModelItem.Text(body (String.replicate 2000 "text ")) ]
                                                )
                                            ) }

                            let notify =
                                function
                                | RuntimeEvent.CallChanged(call, Some _, CallState.Admitted) when
                                    call.target = CallTarget.Model && compactions.Count > 0 && not rebound
                                    ->
                                    rebound <- true

                                    control
                                        store
                                        receipt.session
                                        "switch"
                                        (SessionControl.Bind
                                            { BindingChange.empty with
                                                model = Some "model-b" })
                                | _ -> ()

                            let configuration =
                                { settings (model (fun _ -> response [])) [] with
                                    model = family
                                    notify = notify
                                    compactionModel =
                                        if pinned then
                                            Some
                                                { model = "compact-model"
                                                  reasoningEffort = None
                                                  windowTokens = ContextPolicy.defaults.windowTokens
                                                  adapter =
                                                    family
                                                        { (store.Session receipt.session |> ok |> Option.get).binding with
                                                            model = "compact-model" } }
                                        else
                                            None }

                            run store configuration receipt.session
                            control store receipt.session "compact" SessionControl.Compact
                            admit store root "next" [] |> ignore
                            run store configuration receipt.session

                            Expect.equal
                                (compactions |> Seq.map _.binding.model |> Seq.toList)
                                (if pinned then
                                     [ "compact-model"; "compact-model"; "compact-model" ]
                                 else
                                     [ "fixture"; "model-b"; "model-b" ])
                                "retry follows current binding or explicit compaction selection"

                            Expect.equal
                                (compactions |> Seq.map _.purpose |> Seq.distinct |> Seq.length)
                                1
                                "cut preserved")
                testCase "assessment retries use the current model without changing evidence"
                <| fun () ->
                    temporary (fun root store ->
                        let receipt = admit store root "first" []

                        control
                            store
                            receipt.session
                            "goal"
                            (SessionControl.Goal(
                                Some
                                    { objective = exact "Need user guidance"
                                      requirements = Set.empty
                                      deadline = None }
                            ))

                        let requests = ResizeArray<TurnRequest>()
                        let mutable rebound = false

                        let family (binding: SessionBinding) =
                            { adapter = "fixture:" + binding.model
                              turn =
                                fun context request _ ->
                                    Expect.equal context.binding request.binding "context uses this attempt binding"

                                    match request.purpose with
                                    | ModelPurpose.Assess _ ->
                                        requests.Add request

                                        if requests.Count < 3 then
                                            Task.FromResult(
                                                CallOutcome.RetryAt(now (), Problem.create (body "Retry later."))
                                            )
                                        else
                                            Task.FromResult(
                                                CallOutcome.Returned(
                                                    response
                                                        [ ModelItem.Text(
                                                              body
                                                                  """{"action":"wait","reason":"Need input","next":"User input","progress":[],"relevant":[]}"""
                                                          ) ]
                                                )
                                            )
                                    | _ ->
                                        Task.FromResult(
                                            CallOutcome.Returned(response [ ModelItem.Text(body "Please clarify.") ])
                                        ) }

                        let notify =
                            function
                            | RuntimeEvent.CallChanged(call, Some _, CallState.Admitted) when
                                call.target = CallTarget.Model && requests.Count > 0 && not rebound
                                ->
                                rebound <- true

                                control
                                    store
                                    receipt.session
                                    "switch"
                                    (SessionControl.Bind
                                        { BindingChange.empty with
                                            model = Some "model-b" })
                            | _ -> ()

                        run
                            store
                            { settings (model (fun _ -> response [])) [] with
                                model = family
                                notify = notify }
                            receipt.session

                        Expect.equal
                            (requests |> Seq.map _.binding.model |> Seq.toList)
                            [ "fixture"; "model-b"; "model-b" ]
                            "current model"

                        Expect.equal
                            (requests |> Seq.map _.purpose |> Seq.distinct |> Seq.length)
                            1
                            "same assessment evidence"

                        Expect.equal
                            (store.Goal receipt.session |> ok |> Option.get).state
                            GoalState.Waiting
                            "decision commits")
                testCase "goal revision and compaction rebuild exact goal inputs without changing prefix"
                <| fun () ->
                    temporary (fun root store ->
                        let receipt = admit store root "first" []
                        let requests = ResizeArray<TurnRequest>()

                        let adapter =
                            model (fun request ->
                                match request.purpose with
                                | ModelPurpose.Respond ->
                                    requests.Add request
                                    response [ ModelItem.Text(body (String.replicate 2000 "wait ")) ]
                                | ModelPurpose.Compact _ -> response [ ModelItem.Text(body "Earlier discussion.") ]
                                | ModelPurpose.Assess _ ->
                                    response
                                        [ ModelItem.Text(
                                              body
                                                  """{"action":"wait","reason":"Need input","next":"User input","progress":[],"relevant":[]}"""
                                          ) ])

                        let due = DateTimeOffset.UtcNow.AddHours(1.).ToUnixTimeMilliseconds()

                        let set id objective =
                            control
                                store
                                receipt.session
                                id
                                (SessionControl.Goal(
                                    Some
                                        { objective = exact objective
                                          requirements = Set.empty
                                          deadline = Some(Instant due) }
                                ))

                        let mutable admitted = false

                        let prefix (_: Session) =
                            if not admitted then
                                admitted <- true
                                set "goal-a" "Objective A"

                            body "Stable instruction."

                        let configuration =
                            { settings adapter [] with
                                prefix = prefix }

                        run store configuration receipt.session

                        Expect.stringContains
                            (text requests[0])
                            "Objective A"
                            "goal admitted during composition is presented before dispatch"

                        set "goal-b" "Objective B"
                        run store configuration receipt.session
                        let goal = store.Goal receipt.session |> ok |> Option.get
                        control store receipt.session "compact" SessionControl.Compact
                        admit store root "after" [] |> ignore
                        run store configuration receipt.session

                        Expect.isGreaterThanOrEqual
                            requests.Count
                            3
                            "requests before and after revision and compaction"

                        Expect.equal
                            (requests |> Seq.map _.prefixDigest |> Seq.distinct |> Seq.length)
                            1
                            "goal changes do not invalidate prefix"

                        let last = requests[requests.Count - 1]
                        Expect.stringContains (text last) "Objective B" "current objective rebuilt"
                        Expect.stringContains (text last) (InputId.toText goal.source) "authorization source rebuilt"

                        Expect.stringContains
                            (text last)
                            (DateTimeOffset.FromUnixTimeMilliseconds(due).ToString("O"))
                            "exact deadline rebuilt"

                        Expect.isFalse ((Content.preview last.prefix).Contains "Objective") "goal stays outside prefix")
                testCase "failed compaction reconstructs a still-pending timer from the store"
                <| fun () ->
                    temporary (fun root store ->
                        let receipt = admit store root "first" [ "timer" ]
                        let mutable timerId = ""
                        let mutable turns = 0
                        let mutable compacted = false
                        let mutable resumed = ""

                        let adapter =
                            { adapter = "fixture"
                              turn =
                                fun _ request _ ->
                                    match request.purpose with
                                    | ModelPurpose.Compact _ ->
                                        compacted <- true

                                        Task.FromResult(
                                            CallOutcome.Refused(Problem.tooLarge (body "summary unavailable"))
                                        )
                                    | _ ->
                                        turns <- turns + 1

                                        if compacted then
                                            resumed <- text request

                                        Task.FromResult(
                                            CallOutcome.Returned(
                                                response (
                                                    if turns = 1 then
                                                        [ ModelItem.Text(body (String.replicate 1000 "earlier "))
                                                          native "timer" ]
                                                    elif compacted then
                                                        []
                                                    else
                                                        [ ModelItem.Text(body "Waiting for the timer.") ]
                                                )
                                            )
                                        ) }

                        let timer =
                            tool "timer" (fun context _ _ ->
                                timerId <- CallId.toText context.callId

                                store.ScheduleTimer(
                                    limits,
                                    context.callId,
                                    Instant(DateTimeOffset.UtcNow.AddHours(1.).ToUnixTimeMilliseconds()),
                                    body "still owed"
                                )
                                |> ok

                                Task.FromResult(CallOutcome.Returned(Some(body ("Timer pending: " + timerId)))))

                        let configuration = settings adapter [ timer ]
                        run store configuration receipt.session
                        admit store root "second" [ "timer" ] |> ignore
                        run store configuration receipt.session
                        control store receipt.session "compact" SessionControl.Compact
                        run store configuration receipt.session
                        Expect.isTrue compacted "real scheduler performed compaction"
                        (store :> IDisposable).Dispose()
                        use reopened = Store.openDirectory root |> ok
                        admit reopened root "after" [ "timer" ] |> ignore
                        run reopened configuration receipt.session
                        Expect.stringContains resumed timerId "the resumed model receives the pending handle"

                        Expect.isTrue
                            (reopened.DeferredResults receipt.session
                             |> ok
                             |> List.exists (fun item -> item.call = timerId))
                            "delivery remains owed") ] ]
