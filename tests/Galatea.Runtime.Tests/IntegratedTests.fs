module Galatea.Runtime.IntegratedTests

open System
open System.IO
open System.Text.Json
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

let private body value = Content.text limits value |> ok
let private exact value = ExactText.tryCreate 65536L value |> ok

let private now () =
    Instant(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())

let private owner = InputSource.User

let private declaration name =
    { name = name
      description = name
      inputSchema = exact "{}"
      contractKey = name }

let private response items =
    { items = items
      envelope = None
      visibleReasoning = None
      stopReason =
        if
            items
            |> List.exists (function
                | ModelItem.ToolCall _ -> true
                | _ -> false)
        then
            StopReason.ToolUse
        else
            StopReason.Natural
      usage =
        { ModelUsage.unknown with
            inputTokens = Some 10L
            outputTokens = Some 10L } }

let private native name id =
    ModelItem.ToolCall
        { name = name
          providerCallId = id
          arguments = exact "{}" }

let private request (store: Store) session =
    match store.PresentationEpoch session |> ok with
    | Some epoch -> store.RecordPresentation(limits, session, epoch) |> ok
    | None -> ()

    let history, envelopes = store.Conversation(session, limits) |> ok
    let pending = store.PendingInputs session |> ok

    { session = session
      purpose = ModelPurpose.Respond
      binding = (store.Session session |> ok |> Option.get).binding
      prefix = body "instructions"
      prefixDigest = "instructions"
      tools =
        [ declaration "scan"
          declaration "delegate"
          declaration "write"
          declaration "merge" ]
      conversation = Transcript.appendInputs history pending
      envelopes = envelopes
      inputs = pending |> List.map _.id }

let private commit (store: Store) session items =
    let _, observation = store.BeginModelStep(request store session, now ()) |> ok

    store.CommitTurn(limits, observation.id, response items, (fun _ _ -> Ok(CallResources.execution None)), now ())
    |> ok
    |> (fun (_, calls, _) -> calls)

let private settings model tools =
    { context = ContextPolicy.defaults
      contentLimits = limits
      model = fun _ -> model

      tools = tools
      prefix = fun _ -> body "instructions"

      notify = ignore
      clock = now
      operationTimeout = TimeSpan.FromSeconds 10.
      inlineResultBytes = 4096L

      limits = ExecutionLimits.defaults }

let tests =
    testList
        "integrated task"
        [ testList
              "e2e"
              [ testCase
                    "parallel artifacts and retained input survive interrupted compaction before verified completion"
                <| fun () ->
                    let root =
                        Path.Combine(Path.GetTempPath(), "galatea-integrated-" + Guid.NewGuid().ToString("N"))

                    try
                        let parent, children, reference, compactCall, interruptedObservation =
                            use store = Store.openDirectory root |> ok

                            let receipt =
                                store.AdmitMessage(
                                    limits,
                                    { requestId = "start"
                                      selector = "main"
                                      requestedWorkdir = None
                                      binding =
                                        { model = "test"
                                          dialect = "test"
                                          reasoningEffort = None
                                          workingDirectory = root
                                          tools = set [ "scan"; "delegate"; "write"; "merge"; "check" ]
                                          readScope = [ root ]
                                          writeScope = [ root ] }
                                      content =
                                        body
                                            "Combine independent artifacts with the retained input and verify the total." }
                                )
                                |> ok

                            store.ApplyControl(
                                limits,
                                receipt.session,
                                "goal",
                                owner,
                                SessionControl.Goal(
                                    0L,
                                    Some { objective = exact "Produce total.txt with the verified total." }
                                ),
                                now ()
                            )
                            |> ok
                            |> ignore

                            let scan = commit store receipt.session [ native "scan" "scan" ] |> List.exactlyOne
                            let _, observation = store.StartTool(scan.id, now ()) |> ok
                            let bytes = Utf8.encode (String.replicate 20000 "0\n" + "12\n")

                            let reference =
                                store.RetainContent(
                                    limits.maxReferencedBytes,
                                    "text/plain",
                                    Some(exact "Large input; read the retained bytes."),
                                    bytes
                                )
                                |> ok

                            store.CompleteTool(
                                limits,
                                observation.id,
                                CallOutcome.Returned(
                                    ToolOutput.Content(
                                        Some(AgentContent.tryCreate limits [ ContentPart.Reference reference ] |> ok)
                                    )
                                ),
                                now ()
                            )
                            |> ok
                            |> ignore

                            let calls =
                                commit store receipt.session [ native "delegate" "left"; native "delegate" "right" ]

                            let children =
                                calls
                                |> List.mapi (fun index call ->
                                    let _, observation = store.StartTool(call.id, now ()) |> ok

                                    let child =
                                        store.StartChild(
                                            limits,
                                            call.id,
                                            { definition = { objective = exact (string ((index + 1) * 10)) }
                                              inputs = body "Write your integer to a private artifact."
                                              binding =
                                                { call.binding with
                                                    tools = set [ "write" ] }
                                              goal = false }
                                        )
                                        |> ok

                                    store.CompleteTool(
                                        limits,
                                        observation.id,
                                        CallOutcome.Returned(ToolOutput.Content(Some(body "Child is pending."))),
                                        now ()
                                    )
                                    |> ok
                                    |> ignore

                                    child)

                            let barrier =
                                TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                            let gate = obj ()
                            let mutable started = 0

                            let writer =
                                { declaration = declaration "write"
                                  isAvailable = fun session -> ToolAdapter.writable session.binding
                                  resources = (fun _ _ -> Ok(CallResources.execution None))

                                  execute =
                                    fun context _ cancellation ->
                                        task {
                                            lock gate (fun () ->
                                                started <- started + 1

                                                if started = 2 then
                                                    barrier.TrySetResult() |> ignore)

                                            do! barrier.Task.WaitAsync(cancellation)
                                            let child = store.Session context.session |> ok |> Option.get

                                            let value =
                                                child.assignment.Value.grant.definition.objective |> ExactText.value

                                            File.WriteAllText(
                                                Path.Combine(root, SessionId.toText child.id + ".txt"),
                                                value
                                            )

                                            return
                                                CallOutcome.Returned(ToolOutput.Content(Some(body "Artifact written.")))
                                        } }

                            let childModel =
                                { turn =
                                    fun context req _ ->
                                        Expect.equal
                                            req.purpose
                                            ModelPurpose.Respond
                                            "ordinary children need no goal policy"

                                        let exists =
                                            File.Exists(Path.Combine(root, SessionId.toText context.session + ".txt"))

                                        Task.FromResult(
                                            CallOutcome.Returned(
                                                response (
                                                    if exists then
                                                        [ ModelItem.Text(body "Artifact ready.") ]
                                                    else
                                                        [ native "write" "write" ]
                                                )
                                            )
                                        ) }

                            let execution = Execution(store, settings childModel [ writer ])
                            use timeout = new CancellationTokenSource(TimeSpan.FromSeconds 10.)

                            let mutable active = true

                            while active do
                                for child in children do
                                    execution.Step(child, timeout.Token).GetAwaiter().GetResult() |> ignore

                                active <-
                                    children
                                    |> List.exists (fun child ->
                                        let state = store.SessionState child |> ok

                                        state = "runnable"
                                        || state = "running"
                                        || (store.ActiveCalls(session = child)
                                            |> ok
                                            |> List.exists (fun (_, state) ->
                                                state = CallState.Admitted || state = CallState.Running)))

                                if active then
                                    Task.Delay(5, timeout.Token).GetAwaiter().GetResult()

                            Expect.equal started 2 "both artifact writes overlap and execute once"

                            store.AdvanceChildren(limits, now ()) |> ok |> ignore

                            let current = request store receipt.session

                            let compact =
                                store.CompactionRequest(
                                    current,
                                    current.conversation.Length - current.inputs.Length,
                                    128000L,
                                    4096L,
                                    limits
                                )
                                |> ok
                                |> Option.get

                            let call, observation = store.BeginCompaction(compact, now ()) |> ok
                            // Simulate process loss after the durable claim, without committing a summary.
                            receipt.session, children, reference, call.id, observation.id

                        use store = Store.openDirectory root |> ok
                        let totalPath = Path.Combine(root, "total.txt")

                        let merge =
                            { declaration = declaration "merge"
                              isAvailable = fun session -> ToolAdapter.writable session.binding
                              resources = (fun _ _ -> Ok(CallResources.execution None))

                              execute =
                                fun context _ _ ->
                                    Expect.equal context.session parent "only the parent integrates"

                                    Expect.isTrue
                                        (store.CanReadContent(parent, ExactContentRef.digest reference) |> ok)
                                        "retained source is still authorized"

                                    let source = store.ReadContent(reference, 0L, 50000, 65536) |> ok |> Utf8.decode

                                    let original =
                                        source.Split('\n', StringSplitOptions.RemoveEmptyEntries) |> Array.sumBy int

                                    let parts =
                                        children
                                        |> List.sumBy (fun child ->
                                            File.ReadAllText(Path.Combine(root, SessionId.toText child + ".txt"))
                                            |> int)

                                    File.WriteAllText(totalPath, string (original + parts))

                                    Task.FromResult(
                                        CallOutcome.Returned(
                                            ToolOutput.Content(Some(body "Combined artifact written."))
                                        )
                                    ) }

                        let check =
                            { declaration = declaration "check"
                              isAvailable = fun _ -> true
                              resources = (fun _ _ -> Ok(CallResources.execution None))

                              execute =
                                fun _ _ _ ->
                                    let verdict = if File.ReadAllText totalPath = "42" then "pass" else "fail"

                                    Task.FromResult(
                                        CallOutcome.Returned(
                                            ToolOutput.Content(Some(body ("{\"verdict\":\"" + verdict + "\"}")))
                                        )
                                    ) }

                        let mutable summaries = 0

                        let model =
                            { turn =
                                fun _ req _ ->
                                    let items =
                                        match req.purpose with
                                        | ModelPurpose.Compact _ ->
                                            summaries <- summaries + 1

                                            [ ModelItem.Text(
                                                  body
                                                      "The scan retained the original numeric input. Two children wrote independent artifacts; combine them and run the total check."
                                              ) ]
                                        | ModelPurpose.Respond ->
                                            Expect.isGreaterThan
                                                summaries
                                                0
                                                "explicitly resumed compaction finishes before task work"

                                            if not (File.Exists totalPath) then
                                                [ native "merge" "merge" ]
                                            elif
                                                not (
                                                    req.conversation
                                                    |> List.exists (function
                                                        | TranscriptItem.ToolResult(_, result) ->
                                                            Content.preview result = "{\"verdict\":\"pass\"}"
                                                        | _ -> false)
                                                )
                                            then
                                                [ ModelItem.ToolCall
                                                      { name = "check"
                                                        providerCallId = "check-total"
                                                        arguments = exact "{\"name\":\"total\"}" } ]
                                            else
                                                // The model inspects the ordinary check result before deciding.
                                                [ ModelItem.ToolCall
                                                      { name = "goal_decide"
                                                        providerCallId = "complete"
                                                        arguments =
                                                          exact
                                                              """{"action":"complete","reason":"The final artifact is ready."}""" } ]

                                    Task.FromResult(CallOutcome.Returned(response items)) }

                        let execution = Execution(store, settings model [ merge; check ])
                        execution.Recover()

                        Expect.isTrue
                            (store.Controls parent |> ok).paused
                            "interrupted compaction requires explicit resume"

                        store.ApplyControl(
                            limits,
                            parent,
                            "resume-after-restart",
                            InputSource.User,
                            SessionControl.Resume,
                            now ()
                        )
                        |> ok
                        |> ignore

                        store.ApplyControl(
                            limits,
                            parent,
                            "compact-after-restart",
                            InputSource.User,
                            SessionControl.Compact,
                            now ()
                        )
                        |> ok
                        |> ignore

                        use timeout = new CancellationTokenSource(TimeSpan.FromSeconds 10.)
                        execution.RunUntilIdle(parent, timeout.Token).GetAwaiter().GetResult()

                        Expect.equal
                            (File.ReadAllText totalPath)
                            "42"
                            "real artifacts include the retained input and both child results"

                        Expect.equal
                            (store.Goal parent |> ok |> Option.get).state
                            GoalState.Completed
                            "only checked work succeeds"

                        Expect.equal summaries 1 "one successful summary after interruption"

                        let observations =
                            store.Observations()
                            |> ok
                            |> List.filter (fun observation -> observation.id = compactCall)

                        Expect.equal observations.Length 1 "the interrupted summary request is never replayed"

                        Expect.equal
                            observations.Head.id
                            interruptedObservation
                            "the abandoned CallObservation remains evidence"

                        for child in children do
                            Expect.equal (store.SessionState child |> ok) "idle" "children are not restarted"

                        Expect.isEmpty (store.PendingChildren parent |> ok) "reports are delivered once"
                        execution.Recover()
                        execution.RunUntilIdle(parent, timeout.Token).GetAwaiter().GetResult()
                        Expect.equal summaries 1 "repeated recovery cannot duplicate completed work"
                    finally
                        if Directory.Exists root then
                            Directory.Delete(root, true) ] ]
