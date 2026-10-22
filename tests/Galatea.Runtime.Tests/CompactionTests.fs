module Galatea.Runtime.CompactionTests

open System
open System.IO
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.Core
open Galatea.Runtime

let private ok =
    function
    | Ok value -> value
    | Error error -> failtestf "%A" error

let private limits =
    { maxParts = 16
      maxInlineUtf8Bytes = 65_536L
      maxReferencedBytes = 1_048_576L
      maxPreviewUtf8Bytes = 1024L }

let private body text = Content.text limits text |> ok

let private source =
    { principal = "owner"
      channel = "test"
      origin = InputOrigin.Principal }

let private now () =
    Instant(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())

let private binding root =
    { model = "test"
      dialect = "test"
      reasoningEffort = None
      workingDirectory = root
      tools = Set.empty
      readScope = []
      writeScope = [] }

let private response text =
    { items = [ ModelItem.Text(body text) ]
      envelope = None
      visibleReasoning = None
      stopReason = StopReason.Natural
      usage =
        { ModelUsage.unknown with
            inputTokens = Some 10L
            outputTokens = Some 10L } }

let private temporary action =
    let root =
        Path.Combine(Path.GetTempPath(), "galatea-compaction-" + Guid.NewGuid().ToString("N"))

    try
        action root
    finally
        if Directory.Exists root then
            Directory.Delete(root, true)

let private admit (store: Store) root selector id text =
    store.AdmitMessage(
        limits,
        { requestId = id
          selector = selector
          source = source
          binding = binding root
          requestedWorkdir = None
          content = body text }
    )
    |> ok

let private request (store: Store) root session =
    let history, envelopes = store.Conversation(session, limits) |> ok
    let inputs = store.PendingInputs session |> ok

    { session = session
      purpose = ModelPurpose.Respond
      binding = binding root
      prefix = body "instructions"
      prefixDigest = "prefix"
      tools = []
      conversation = Transcript.appendInputs history inputs
      envelopes = envelopes
      inputs = inputs |> List.map _.id }

let private seedHistory nativeContent (store: Store) root =
    let mutable session = None

    for number in 1..3 do
        let receipt =
            admit store root "main" (string number) (String.replicate 4000 (string number))

        session <- Some receipt.session

        let turn = request store root receipt.session
        let _, attempt = store.ClaimTurn(turn, "model", now ()) |> ok

        let result = response (String.replicate 1000 (string number))

        let result =
            match nativeContent with
            | Some native ->
                { result with
                    envelope =
                        Some
                            { startIndex = turn.conversation.Length
                              itemCount = 1
                              outputTokens = result.usage.outputTokens
                              dialect = turn.binding.dialect
                              model = turn.binding.model
                              prefixDigest = turn.prefixDigest
                              predecessorsRemoved = false
                              content = ExactText.tryCreate limits.maxInlineUtf8Bytes (native number) |> ok } }
            | None -> result

        store.CommitTurn(limits, attempt.id, result, (fun _ _ -> Error "no tools"), now ())
        |> ok
        |> ignore

    session.Value

let private seedWithEnvelopes store root =
    seedHistory (Some(fun number -> "native-" + string number)) store root

let private seed store root = seedHistory None store root

let private compact (store: Store) root session =
    let request = request store root session

    store.CompactionRequest(request, request.conversation.Length - request.inputs.Length, 128_000L, 1, limits)
    |> ok
    |> Option.get

let private settings model =
    { context =
        { ContextPolicy.defaults with
            windowTokens = 20_000L
            thresholdTokens = 10_000L
            keepRecentTurns = 1 }
      contentLimits = limits
      model = fun _ -> model
      compactionModel = None
      tools = []
      toolPublication = ToolPublicationPolicy.empty
      prefix = fun _ -> body "instructions"
      presentation = fun _ -> None
      notify = ignore
      clock = now
      attemptTimeout = TimeSpan.FromSeconds 3.
      inlineResultBytes = 16_384L
      resultWindow = TimeSpan.Zero
      limits =
        { ExecutionLimits.defaults with
            maxOutputTokens = 128L } }

let tests =
    testList
        "compaction"
        [ testList
              "integration"
              [ testCase "context-limit stop preserves partial work and forces compaction before continuing"
                <| fun () ->
                    temporary (fun root ->
                        use store = Store.openDirectory root |> ok
                        let mutable turns = 0
                        let mutable compacted = false

                        let model =
                            { adapter = "model"
                              turn =
                                fun _ request _ ->
                                    match request.purpose with
                                    | ModelPurpose.Compact _ ->
                                        compacted <- true
                                        Task.FromResult(CallOutcome.Returned(response "Earlier work."))
                                    | ModelPurpose.Respond ->
                                        turns <- turns + 1

                                        let answer =
                                            match turns with
                                            | 1 -> response (String.replicate 3000 "a")
                                            | 2 ->
                                                { response "Partial result before context filled." with
                                                    visibleReasoning = None
                                                    stopReason = StopReason.ContextLimit }
                                            | _ ->
                                                Expect.isTrue
                                                    compacted
                                                    "context stop forces compaction despite a low local estimate"

                                                Expect.isTrue
                                                    (request.conversation
                                                     |> List.exists (function
                                                         | TranscriptItem.AssistantText body ->
                                                             (Content.preview body).Contains("Partial result")
                                                         | _ -> false))
                                                    "the exact recent partial response survives"

                                                response "Finished."

                                        Task.FromResult(CallOutcome.Returned answer) }

                        let execution =
                            Execution(
                                store,
                                { settings model with
                                    context = ContextPolicy.defaults }
                            )

                        let first = admit store root "main" "first" (String.replicate 4000 "b")
                        execution.RunUntilIdle(first.session, CancellationToken.None).GetAwaiter().GetResult()
                        admit store root "main" "second" "continue" |> ignore
                        execution.RunUntilIdle(first.session, CancellationToken.None).GetAwaiter().GetResult()
                        Expect.equal turns 3 "one partial turn and one continuation"
                        Expect.isTrue compacted "summary ran"

                        Expect.isFalse
                            (store.Controls first.session |> ok).compactRequested
                            "compaction request was fulfilled")
                testCase "summary and exact retained tail retain rebased envelopes after reopening"
                <| fun () ->
                    temporary (fun root ->
                        let session, expected =
                            use store = Store.openDirectory root |> ok
                            let session = seedWithEnvelopes store root
                            let compact = compact store root session
                            Expect.isEmpty compact.tools "summary cannot invoke tools"
                            Expect.isEmpty compact.envelopes "portable compaction drops envelopes"

                            let cut =
                                match compact.purpose with
                                | ModelPurpose.Compact cut -> cut
                                | _ -> failtest "purpose"

                            let retained = cut.retained
                            let retainedEnvelopes = cut.retainedEnvelopes
                            Expect.equal retainedEnvelopes.Length 1 "only the newest response span survives"
                            Expect.equal retainedEnvelopes.Head.startIndex 2 "summary and retained user precede it"

                            Expect.equal retainedEnvelopes.Head.predecessorsRemoved true "replay records the cut"

                            Expect.equal
                                (ExactText.value retainedEnvelopes.Head.content)
                                "native-3"
                                "exact native metadata"

                            Expect.equal retained.Length 2 "one recent user and assistant turn retained exactly"
                            let _, attempt = store.ClaimCompaction(compact, "model", now ()) |> ok

                            store.CompleteCompaction(
                                limits,
                                4096L,
                                attempt.id,
                                CallOutcome.Returned(response "Task and decisions."),
                                now ()
                            )
                            |> ok
                            |> ignore

                            let history, envelopes = store.Conversation(session, limits) |> ok
                            Expect.equal (List.tail history) retained "retained tail is unchanged"
                            Expect.equal envelopes retainedEnvelopes "safe spans are committed with the checkpoint"
                            Expect.equal history.Length 3 "one summary replaces older turns"
                            session, (history, envelopes)

                        use reopened = Store.openDirectory root |> ok

                        Expect.equal
                            (reopened.Conversation(session, limits) |> ok)
                            expected
                            "reopen uses committed summary")
                testCase "compaction excludes native spans crossing its cut and unanchored reasoning"
                <| fun () ->
                    temporary (fun root ->
                        use store = Store.openDirectory root |> ok
                        let session = seedWithEnvelopes store root
                        let original = request store root session
                        let envelope = original.envelopes |> List.last

                        let malformed =
                            [ { envelope with
                                  startIndex = 3
                                  itemCount = 2 }
                              { envelope with
                                  startIndex = 6
                                  itemCount = 1 }
                              { envelope with itemCount = 0 }
                              { envelope with
                                  itemCount = Int32.MaxValue } ]

                        let compact =
                            store.CompactionRequest(
                                { original with
                                    envelopes = original.envelopes @ malformed },
                                original.conversation.Length,
                                128_000L,
                                1,
                                limits
                            )
                            |> ok
                            |> Option.get

                        match compact.purpose with
                        | ModelPurpose.Compact cut ->
                            Expect.equal cut.itemCount 4 "cut remains between complete turns"

                            Expect.equal cut.retainedEnvelopes.Length 1 "only the anchored span survives"
                        | _ -> failtest "expected compaction")
                testCase "native envelopes and compaction cuts require complete fields and round-trip exactly"
                <| fun () ->
                    temporary (fun root ->
                        use store = Store.openDirectory root |> ok
                        let session = seedWithEnvelopes store root
                        let envelope = request store root session |> _.envelopes |> List.last

                        let removeField name value =
                            let json =
                                System.Text.Json.Nodes.JsonNode.Parse(Serialization.encode value) |> nonNull

                            json.AsObject().Remove(name) |> ignore
                            json.ToJsonString() |> Utf8.encode

                        let cut =
                            match (compact store root session).purpose with
                            | ModelPurpose.Compact cut -> cut
                            | _ -> failtest "expected compaction"

                        for provenance in [ false; true ] do
                            let original =
                                { envelope with
                                    predecessorsRemoved = provenance }

                            Expect.equal
                                (Serialization.encode original |> Serialization.decode<NativeEnvelope>)
                                original
                                "new envelope provenance must survive persistence"

                        for retained in
                            [ []
                              [ { envelope with
                                    predecessorsRemoved = true } ] ] do
                            let original =
                                { cut with
                                    retainedEnvelopes = retained }

                            Expect.equal
                                (Serialization.encode original |> Serialization.decode<CompactionCut>)
                                original
                                "empty and nonempty retained envelope checkpoints must survive persistence"

                        for field in [ "predecessorsRemoved"; "outputTokens" ] do
                            Expect.throws
                                (fun () ->
                                    removeField field envelope |> Serialization.decode<NativeEnvelope> |> ignore)
                                "every envelope field is required"

                        for field in [ "retainedEnvelopes"; "sourceModel" ] do
                            Expect.throws
                                (fun () -> removeField field cut |> Serialization.decode<CompactionCut> |> ignore)
                                "the compaction checkpoint and estimation model are required")
                testCase "invalid summaries retry the same Call then write an explicit fallback without tool actions"
                <| fun () ->
                    temporary (fun root ->
                        use store = Store.openDirectory root |> ok
                        let session = seedWithEnvelopes store root
                        let compact = compact store root session
                        let call, first = store.ClaimCompaction(compact, "model", now ()) |> ok
                        let mutable attempt = first

                        for number in 1..3 do
                            let invalid =
                                { response "" with
                                    items = [ ModelItem.Invalid "broken item" ] }

                            store.CompleteCompaction(limits, 4096L, attempt.id, CallOutcome.Returned invalid, now ())
                            |> ok
                            |> ignore

                            if number < 3 then
                                attempt <- store.ClaimCall(limits, call.id, now ()) |> ok |> snd

                        Expect.equal (store.CallState call.id |> ok) "settled" "bounded fallback settles the same Call"
                        let history, envelopes = store.Conversation(session, limits) |> ok
                        Expect.equal envelopes.Length 1 "fallback keeps the safe retained native span"

                        Expect.equal
                            (ExactText.value envelopes.Head.content)
                            "native-3"
                            "fallback preserves exact metadata"

                        match history.Head with
                        | TranscriptItem.Input(_, content) ->
                            Expect.stringContains
                                (Content.preview content)
                                "Model summary unavailable"
                                "fallback is explicit"
                        | _ -> failtest "expected summary Input"

                        Expect.equal
                            (store.Attempts()
                             |> ok
                             |> List.filter (fun item -> item.call = call.id)
                             |> List.length)
                            3
                            "attempt cap")
                testCase "compaction can close a pending native tool round without losing new guidance"
                <| fun () ->
                    temporary (fun root ->
                        use store = Store.openDirectory root |> ok
                        let receipt = admit store root "main" "first" (String.replicate 4000 "x")

                        let tool =
                            { providerCallId = "work-1"
                              name = "work"
                              arguments = ExactText.tryCreate 4096L "{}" |> ok }

                        let declaration =
                            { name = "work"
                              description = "work"
                              inputSchema = ExactText.tryCreate 4096L "{}" |> ok
                              contractKey = "work" }

                        let request =
                            { request store root receipt.session with
                                tools = [ declaration ] }

                        let _, attempt = store.ClaimTurn(request, "model", now ()) |> ok

                        let returned =
                            { response "" with
                                items = [ ModelItem.ToolCall tool ] }

                        let _, children, _ =
                            store.CommitTurn(
                                limits,
                                attempt.id,
                                returned,
                                (fun _ _ -> Ok("tool", ReplayPolicy.Repeatable, None)),
                                now ()
                            )
                            |> ok

                        let _, running = store.ClaimCall(limits, children.Head.id, now ()) |> ok

                        store.CompleteCall(
                            limits,
                            running.id,
                            CallOutcome.Returned(ToolOutput.Content(Some(body (String.replicate 4000 "result")))),
                            now ()
                        )
                        |> ok
                        |> ignore

                        let guidance = admit store root "main" "guidance" "keep the new requirement"
                        let compact = compact store root receipt.session

                        Expect.isTrue
                            (Context.closed compact.conversation)
                            "the summary request contains complete native pairs"

                        Expect.equal compact.inputs.Length 1 "only the covered native result is consumed by compaction"
                        let _, attempt = store.ClaimCompaction(compact, "model", now ()) |> ok

                        store.CompleteCompaction(
                            limits,
                            4096L,
                            attempt.id,
                            CallOutcome.Returned(response "The completed tool result."),
                            now ()
                        )
                        |> ok
                        |> ignore

                        let pending = store.PendingInputs receipt.session |> ok

                        Expect.equal
                            (pending |> List.map _.id)
                            [ guidance.input ]
                            "steering remains unconsumed and exact")
                testCase "interrupted compaction resumes its recorded request on the same Call"
                <| fun () ->
                    temporary (fun root ->
                        let session, call, frozen =
                            use store = Store.openDirectory root |> ok
                            let session = seed store root
                            let frozen = compact store root session
                            let call, _ = store.ClaimCompaction(frozen, "model", now ()) |> ok
                            session, call, frozen

                        use reopened = Store.openDirectory root |> ok
                        reopened.AbandonRunning(limits, now ()) |> ok |> ignore
                        reopened.ReopenRepeatable(call.id, "model") |> ok |> ignore
                        let _, attempt = reopened.ClaimCall(limits, call.id, now ()) |> ok

                        Expect.equal
                            attempt.request
                            (Some frozen)
                            "recovery does not reconstruct or change the compaction request"

                        Expect.equal attempt.number 2L "restart creates an Attempt, not a Call"

                        reopened.CompleteCompaction(
                            limits,
                            4096L,
                            attempt.id,
                            CallOutcome.Returned(response "Recovered summary."),
                            now ()
                        )
                        |> ok
                        |> ignore

                        Expect.equal
                            (reopened.Conversation(session, limits) |> ok |> fst |> List.length)
                            3
                            "summary plus retained turn")
                testCase "cancelled compaction commits usage but no summary or fallback"
                <| fun () ->
                    temporary (fun root ->
                        use store = Store.openDirectory root |> ok
                        let session = seed store root
                        let before = store.Conversation(session, limits) |> ok

                        let _, attempt =
                            store.ClaimCompaction(compact store root session, "model", now ()) |> ok

                        store.ApplyControl(limits, session, "cancel", source, SessionControl.Cancel, now ())
                        |> ok
                        |> ignore

                        store.CompleteCompaction(
                            limits,
                            4096L,
                            attempt.id,
                            CallOutcome.Returned(response "must not install"),
                            now ()
                        )
                        |> ok
                        |> ignore

                        Expect.equal (store.Conversation(session, limits) |> ok) before "cancel cannot change context"
                        Expect.equal (store.BudgetUsage session |> ok) 80L "all four provider usages remain charged") ]
          testList
              "e2e"
              [ testCase "automatic compaction continues the task and consumes each new input once"
                <| fun () ->
                    temporary (fun root ->
                        use store = Store.openDirectory root |> ok
                        let mutable compacted = 0
                        let mutable turns = 0

                        let model =
                            { adapter = "model"
                              turn =
                                fun _ request _ ->
                                    match request.purpose with
                                    | ModelPurpose.Compact _ ->
                                        compacted <- compacted + 1
                                        Task.FromResult(CallOutcome.Returned(response "Earlier task context."))
                                    | ModelPurpose.Respond ->
                                        turns <- turns + 1
                                        Task.FromResult(CallOutcome.Returned(response (String.replicate 3000 "a"))) }

                        let execution = Execution(store, settings model)

                        for number in 1..3 do
                            let receipt =
                                admit store root "main" (string number) (String.replicate 4000 (string number))

                            execution.RunUntilIdle(receipt.session, CancellationToken.None).GetAwaiter().GetResult()
                            Expect.isEmpty (store.PendingInputs receipt.session |> ok) "new input consumed"

                        Expect.equal turns 3 "one ordinary turn for each message"
                        Expect.isGreaterThan compacted 0 "context threshold invokes durable compaction")
                testCase "provider rejection shrinks context before retrying the unconsumed input"
                <| fun () ->
                    temporary (fun root ->
                        use store = Store.openDirectory root |> ok
                        let mutable turns = 0
                        let mutable compacted = false

                        let model =
                            { adapter = "model"
                              turn =
                                fun _ request _ ->
                                    match request.purpose with
                                    | ModelPurpose.Compact _ ->
                                        compacted <- true
                                        Task.FromResult(CallOutcome.Returned(response "Earlier work."))
                                    | ModelPurpose.Respond ->
                                        turns <- turns + 1

                                        if turns = 2 then
                                            Task.FromResult(
                                                CallOutcome.Refused(Problem.tooLarge (body "context too long"))
                                            )
                                        else
                                            if turns = 3 then
                                                Expect.isTrue compacted "a rejected request cannot be resent unchanged"

                                            Task.FromResult(CallOutcome.Returned(response (String.replicate 3000 "a"))) }

                        let configuration =
                            { settings model with
                                context = ContextPolicy.defaults }

                        let execution = Execution(store, configuration)
                        let first = admit store root "main" "first" (String.replicate 4000 "b")
                        execution.RunUntilIdle(first.session, CancellationToken.None).GetAwaiter().GetResult()
                        admit store root "main" "second" "continue" |> ignore
                        execution.RunUntilIdle(first.session, CancellationToken.None).GetAwaiter().GetResult()
                        Expect.equal turns 3 "rejection plus one smaller retry"

                        let ordinary =
                            store.Attempts()
                            |> ok
                            |> List.filter (fun attempt ->
                                attempt.request
                                |> Option.exists (fun request -> request.purpose = ModelPurpose.Respond))

                        Expect.equal
                            (ordinary |> List.map _.call |> List.distinct |> List.length)
                            2
                            "retry retains its logical Call identity"

                        Expect.isEmpty (store.PendingInputs first.session |> ok) "input eventually consumed")
                testCase "compaction uses its selected model without rebinding ordinary turns"
                <| fun () ->
                    temporary (fun root ->
                        use store = Store.openDirectory root |> ok
                        let session = seedHistory (Some(fun _ -> String.replicate 30000 "n")) store root
                        admit store root "main" "next" "continue" |> ignore
                        let mutable compacted = false
                        let mutable answered = false

                        let ordinary =
                            { adapter = "ordinary"
                              turn =
                                fun _ request _ ->
                                    Expect.equal
                                        request.purpose
                                        ModelPurpose.Respond
                                        "ordinary adapter only receives task turns"

                                    Expect.equal request.binding.model "test" "Session binding stays intact"
                                    answered <- true
                                    Task.FromResult(CallOutcome.Returned(response "done")) }

                        let summarizer =
                            { adapter = "summarizer"
                              turn =
                                fun _ request _ ->
                                    Expect.equal
                                        request.binding.model
                                        "summary-model"
                                        "selected model is recorded in the request"

                                    Expect.equal
                                        request.binding.reasoningEffort
                                        (Some "low")
                                        "summary effort is saved with its request"

                                    Expect.isEmpty request.tools "summary has no actions"
                                    compacted <- true
                                    Task.FromResult(CallOutcome.Returned(response "Earlier work completed.")) }

                        let execution =
                            Execution(
                                store,
                                { settings ordinary with
                                    compactionModel =
                                        Some
                                            { model = "summary-model"
                                              reasoningEffort = Some "low"
                                              windowTokens = 30000L
                                              adapter = summarizer } }
                            )

                        execution.RunUntilIdle(session, CancellationToken.None).GetAwaiter().GetResult()
                        Expect.isTrue compacted "summary adapter was used"
                        Expect.isTrue answered "ordinary work resumed"

                        Expect.equal
                            (store.Session session |> ok |> Option.get).binding.model
                            "test"
                            "compaction never changes the Session model"

                        let summaryCall =
                            store.Calls()
                            |> ok
                            |> List.map fst
                            |> List.find (fun call -> call.adapterFingerprint = "summarizer")

                        Expect.equal summaryCall.binding.model "summary-model" "recovery retains the selected model"

                        match (store.LatestRequest summaryCall.id |> ok |> Option.get).purpose with
                        | ModelPurpose.Compact cut ->
                            Expect.equal
                                cut.sourceModel
                                "test"
                                "shrink checks retain the ordinary model across persistence"
                        | _ -> failtest "expected a compaction request")
                testCase "oversized message is refused durably without pausing later guidance"
                <| fun () ->
                    temporary (fun root ->
                        use store = Store.openDirectory root |> ok
                        let large = admit store root "main" "large" (String.replicate 40000 "x")
                        let small = admit store root "main" "small" "continue with this instead"
                        let requests = ResizeArray<TurnRequest>()
                        let notices = ResizeArray<Input>()

                        let model =
                            { adapter = "model"
                              turn =
                                fun _ request _ ->
                                    requests.Add request
                                    Task.FromResult(CallOutcome.Returned(response "done")) }

                        let execution =
                            Execution(
                                store,
                                { settings model with
                                    notify =
                                        function
                                        | RuntimeEvent.Control input ->
                                            let record =
                                                store.ConversationRecord(input.session, InputId.toText input.id)
                                                |> ok
                                                |> Option.get

                                            Expect.equal
                                                record.payload
                                                (ConversationPayload.Input input)
                                                "notice commits before publication"

                                            notices.Add input
                                        | _ -> () }
                            )

                        execution.RunUntilIdle(large.session, CancellationToken.None).GetAwaiter().GetResult()

                        Expect.isFalse
                            (store.Controls large.session |> ok).paused
                            "one invalid message does not pause the conversation"

                        Expect.equal requests.Count 1 "only the fitting message reaches the model"
                        Expect.equal requests[0].inputs [ small.input ] "oversized input was not silently truncated"

                        let notice = notices |> Seq.exactlyOne
                        Expect.equal notice.session large.session "refusal retains its owning Session"
                        Expect.equal notice.kind InputKind.Control "refusal is administrative history"

                        Expect.stringContains
                            (Content.preview notice.content)
                            (InputId.toText large.input)
                            "refusal names the rejected input"

                        Expect.stringContains
                            (Content.preview notice.content)
                            "refused"
                            "source receives a durable refusal"

                        Expect.isEmpty
                            (store.Calls()
                             |> ok
                             |> List.filter (fun (call, _) ->
                                 match call.target with
                                 | CallTarget.Reply _ -> true
                                 | _ -> false))
                            "refusal does not create delivery work"

                        Expect.isNone
                            (store.RefuseContextInput(limits, large.input) |> ok)
                            "refusal cannot duplicate delivery"

                        Expect.isEmpty (store.PendingInputs large.session |> ok) "no refused input blocks future turns")
                testCase "a batch that exceeds context is consumed across turns without refusing fitting messages"
                <| fun () ->
                    temporary (fun root ->
                        use store = Store.openDirectory root |> ok
                        let first = admit store root "main" "first" (String.replicate 11000 "a")
                        let second = admit store root "main" "second" (String.replicate 11000 "b")
                        let handled = ResizeArray<InputId>()

                        let model =
                            { adapter = "model"
                              turn =
                                fun _ request _ ->
                                    match request.purpose with
                                    | ModelPurpose.Compact _ ->
                                        Task.FromResult(CallOutcome.Returned(response "Earlier message was handled."))
                                    | ModelPurpose.Respond ->
                                        handled.AddRange request.inputs
                                        Task.FromResult(CallOutcome.Returned(response "done")) }

                        let execution = Execution(store, settings model)
                        execution.RunUntilIdle(first.session, CancellationToken.None).GetAwaiter().GetResult()

                        Expect.equal
                            (List.ofSeq handled)
                            [ first.input; second.input ]
                            "messages remain ordered and each is consumed once"

                        Expect.isFalse
                            (store.Controls first.session |> ok).paused
                            "batching fits the configured window"

                        Expect.isEmpty (store.PendingInputs first.session |> ok) "no messages were abandoned")
                testCase "instruction read failure pauses only its Session"
                <| fun () ->
                    temporary (fun root ->
                        use store = Store.openDirectory root |> ok
                        let bad = admit store root "bad" "bad" "hello"
                        let good = admit store root "good" "good" "hello"
                        let notices = ResizeArray<Input>()

                        let model =
                            { adapter = "model"
                              turn = fun _ _ _ -> Task.FromResult(CallOutcome.Returned(response "ok")) }

                        let configuration =
                            { settings model with
                                notify =
                                    function
                                    | RuntimeEvent.Control input ->
                                        let retained =
                                            store.ConversationRecord(input.session, InputId.toText input.id)
                                            |> ok
                                            |> Option.get

                                        Expect.equal
                                            retained.payload
                                            (ConversationPayload.Input input)
                                            "the notice commits before publication"

                                        notices.Add input
                                    | RuntimeEvent.Problem _ ->
                                        failtest "a retained context notice must not also become a transient problem"
                                    | _ -> ()
                                prefix =
                                    fun session ->
                                        if session.id = bad.session then
                                            invalidOp "instruction read failed"
                                        else
                                            body "instructions" }

                        let execution = Execution(store, configuration)
                        execution.RunUntilIdle(bad.session, CancellationToken.None).GetAwaiter().GetResult()
                        execution.RunUntilIdle(good.session, CancellationToken.None).GetAwaiter().GetResult()
                        Expect.isTrue (store.Controls bad.session |> ok).paused "bad Session pauses durably"
                        let notice = notices |> Seq.exactlyOne
                        Expect.equal notice.session bad.session "the notice belongs to the failing Session"

                        Expect.stringContains
                            (Content.preview notice.content)
                            "instruction read failed"
                            "the actual failure is retained"

                        Expect.isEmpty (store.PendingInputs good.session |> ok) "other Session remains usable") ] ]
