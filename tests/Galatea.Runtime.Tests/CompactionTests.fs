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

let private source = InputSource.User

let private now () =
    Instant(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())

let private binding root =
    { model = "test"
      dialect = "test"
      reasoningEffort = None
      workingDirectory = root
      tools = Set.empty }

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
      imageDetailPolicy = ImageDetailPolicy.PerImage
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
        let _, observation = store.BeginModelStep(turn, now ()) |> ok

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

        store.CommitTurn(limits, observation.id, result, (fun _ _ -> Error "no tools"), now ())
        |> ok
        |> ignore

    session.Value

let private seedWithEnvelopes store root =
    seedHistory (Some(fun number -> "native-" + string number)) store root

let private seed store root = seedHistory None store root

let private compact (store: Store) root session =
    let request = request store root session

    store.CompactionRequest(request, request.conversation.Length - request.inputs.Length, 128_000L, 4096L, limits)
    |> ok
    |> Option.get

let private settings model =
    { context =
        { ContextPolicy.defaults with
            windowTokens = 20_000L
            thresholdTokens = 10_000L }
      contentLimits = limits
      model = fun _ -> model

      tools = []
      prefix = fun _ -> body "instructions"

      notify = ignore
      clock = now
      operationTimeout = TimeSpan.FromSeconds 3.
      inlineResultBytes = 16_384L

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
                            { imageDetailPolicy = ImageDetailPolicy.PerImage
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
                                                         | TranscriptItem.Input(_, body) ->
                                                             (Content.preview body).Contains("Earlier work.")
                                                         | _ -> false))
                                                    "the selected summary enters the continued request"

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

                            let prior, native = store.Conversation(session, limits) |> ok
                            let retained = prior |> List.skip cut.itemCount

                            let retainedEnvelopes =
                                SessionContext.retainedEnvelopes cut.itemCount prior.Length native

                            Expect.isEmpty retainedEnvelopes "completed prefix has no surviving native spans"
                            Expect.isEmpty retained "latest complete exchange defines the cut"
                            let _, observation = store.BeginCompaction(compact, now ()) |> ok

                            store.CompleteCompaction(
                                limits,
                                4096L,
                                observation.id,
                                CallOutcome.Returned(response "Task and decisions."),
                                now ()
                            )
                            |> ok
                            |> ignore

                            let history, envelopes = store.Conversation(session, limits) |> ok
                            Expect.equal (List.tail history) retained "retained tail is unchanged"
                            Expect.equal envelopes retainedEnvelopes "safe spans are committed with the checkpoint"
                            Expect.equal history.Length 1 "one summary replaces the eligible prefix"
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
                                original.conversation.Length - 2,
                                128_000L,
                                4096L,
                                limits
                            )
                            |> ok
                            |> Option.get

                        match compact.purpose with
                        | ModelPurpose.Compact cut ->
                            Expect.equal cut.itemCount 4 "cut remains between complete turns"

                            Expect.isEmpty
                                (SessionContext.retainedEnvelopes
                                    cut.itemCount
                                    (original.conversation.Length - 2)
                                    malformed)
                                "no span outside the retained history survives"
                        | _ -> failtest "expected compaction")
                testCase "oversized compaction output preserves context and records a bounded failure"
                <| fun () ->
                    temporary (fun root ->
                        use store = Store.openDirectory root |> ok
                        let session = seed store root
                        let before = store.Conversation(session, limits) |> ok
                        let _, observation = store.BeginCompaction(compact store root session, now ()) |> ok

                        let output =
                            { response "unused" with
                                items = List.replicate 2 (ModelItem.Text(body (String.replicate 40000 "x"))) }

                        let completed =
                            store.CompleteCompaction(
                                limits,
                                4096L,
                                observation.id,
                                CallOutcome.Returned output,
                                now ()
                            )
                            |> ok

                        Expect.equal
                            (store.Conversation(session, limits) |> ok)
                            before
                            "context references are not replaced"

                        Expect.isTrue
                            (store.Controls session |> ok).paused
                            "compaction failure requires explicit resume"

                        Expect.equal completed.usage output.usage "rejected payload still records usage"

                        match completed.outcome with
                        | Some(CallOutcome.Failed problem) ->
                            Expect.equal problem.kind ProblemKind.ContentLimit "oversize is explicit"
                        | other -> failtestf "Expected bounded output failure: %A" other

                        Expect.isLessThan
                            (Serialization.encode completed).Length
                            10000
                            "raw oversized response is not retained")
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

                        Expect.equal
                            (Serialization.encode cut |> Serialization.decode<CompactionCut>)
                            cut
                            "the boundary and estimation model survive persistence without copied context"

                        for field in [ "predecessorsRemoved"; "outputTokens" ] do
                            Expect.throws
                                (fun () ->
                                    removeField field envelope |> Serialization.decode<NativeEnvelope> |> ignore)
                                "every envelope field is required"

                        for field in [ "itemCount"; "remainingTokens"; "windowTokens" ] do
                            Expect.throws
                                (fun () -> removeField field cut |> Serialization.decode<CompactionCut> |> ignore)
                                "the compaction checkpoint and estimation model are required")
                testCase "summary context replacement is atomic with its history record"
                <| fun () ->
                    temporary (fun root ->
                        use store = Store.openDirectory root |> ok
                        let session = seedWithEnvelopes store root
                        let before = store.Conversation(session, limits) |> ok
                        let requested = compact store root session
                        let _, observation = store.BeginCompaction(requested, now ()) |> ok

                        let change sql =
                            store.Transact(fun tx -> StoreRecords.execute tx sql []) |> ok |> ignore

                        change
                            "CREATE TEMP TRIGGER refuse_summary BEFORE INSERT ON session_context WHEN NEW.input_id IN (SELECT id FROM entries WHERE kind = 'summary') BEGIN SELECT RAISE(ABORT, 'summary context failed'); END;"

                        let complete () =
                            store.CompleteCompaction(
                                limits,
                                4096L,
                                observation.id,
                                CallOutcome.Returned(response "Summary."),
                                now ()
                            )

                        Expect.throwsT<StoreFailure>
                            (fun () -> complete () |> ignore)
                            "summary insertion failure aborts replacement"

                        Expect.equal
                            (store.Conversation(session, limits) |> ok)
                            before
                            "prior context and native envelopes remain intact"

                        Expect.isNone
                            (store.Observations() |> ok |> List.last).outcome
                            "summary response is not falsely committed"

                        change "DROP TRIGGER refuse_summary;"
                        complete () |> ok |> ignore

                        Expect.equal
                            (store.Conversation(session, limits) |> ok |> fst |> List.length)
                            1
                            "one summary replaces the covered history")
                testCase "invalid summaries preserve context and suspend without an automatic retry"
                <| fun () ->
                    for invalid in
                        [ CallOutcome.Returned
                              { response "" with
                                  items = [ ModelItem.Invalid "broken item" ] }
                          CallOutcome.Returned(response (String.replicate 4097 "x"))
                          CallOutcome.Failed(Problem.create (body "provider failed"))
                          CallOutcome.Refused(Problem.create (body "try again")) ] do
                        temporary (fun root ->
                            use store = Store.openDirectory root |> ok
                            let session = seedWithEnvelopes store root
                            let before = store.Conversation(session, limits) |> ok
                            let compact = compact store root session
                            let call, observation = store.BeginCompaction(compact, now ()) |> ok

                            store.CompleteCompaction(limits, 4096L, observation.id, invalid, now ())
                            |> ok
                            |> ignore

                            Expect.equal
                                (store.Conversation(session, limits) |> ok)
                                before
                                "original transcript and native envelopes survive"

                            Expect.equal
                                (store.CallState call.id |> ok)
                                CallState.Settled
                                "failed summary cannot retry itself"

                            Expect.isTrue (store.Controls session |> ok).paused "failure requires explicit resume"

                            Expect.isFalse
                                (store.Controls session |> ok).compactRequested
                                "no automatic retry request remains"

                            Expect.equal
                                (store.Observations()
                                 |> ok
                                 |> List.filter (fun item -> item.id = call.id)
                                 |> List.length)
                                1
                                "one provider request"

                            Expect.isTrue
                                (store.PendingInputs session
                                 |> ok
                                 |> List.exists (fun input ->
                                     input.kind = InputKind.Notice
                                     && (Content.preview input.content).Contains "Previous context remains selected"))
                                "failure is retained")
                testCase "compaction preserves unconsumed native results and their calls outside its cut"
                <| fun () ->
                    temporary (fun root ->
                        use store = Store.openDirectory root |> ok
                        seed store root |> ignore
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

                        let _, observation = store.BeginModelStep(request, now ()) |> ok

                        let returned =
                            { response "" with
                                items = [ ModelItem.ToolCall tool ]
                                envelope =
                                    Some
                                        { startIndex = request.conversation.Length
                                          itemCount = 1
                                          outputTokens = Some 10L
                                          dialect = request.binding.dialect
                                          model = request.binding.model
                                          prefixDigest = request.prefixDigest
                                          predecessorsRemoved = false
                                          content = ExactText.tryCreate 4096L "native-tool-response" |> ok } }

                        let _, children, _ =
                            store.CommitTurn(
                                limits,
                                observation.id,
                                returned,
                                (fun _ _ -> Ok(CallResources.execution None)),
                                now ()
                            )
                            |> ok

                        let _, running = store.StartTool(children.Head.id, now ()) |> ok

                        store.CompleteTool(
                            limits,
                            running.id,
                            CallOutcome.Returned(Some(body (String.replicate 4000 "result"))),
                            now ()
                        )
                        |> ok
                        |> ignore

                        let guidance = admit store root "main" "guidance" "keep the new requirement"
                        let compact = compact store root receipt.session

                        Expect.isTrue
                            (Context.closed compact.conversation)
                            "the summary request contains complete native pairs"

                        Expect.isEmpty compact.inputs "summary consumes no pending observations"

                        Expect.isFalse
                            (compact.conversation
                             |> List.exists (function
                                 | TranscriptItem.ToolResult _ -> true
                                 | _ -> false))
                            "unseen results cannot be summarized"

                        let pendingBefore = store.PendingInputs receipt.session |> ok
                        let _, observation = store.BeginCompaction(compact, now ()) |> ok

                        store.CompleteCompaction(
                            limits,
                            4096L,
                            observation.id,
                            CallOutcome.Returned(response "The completed tool result."),
                            now ()
                        )
                        |> ok
                        |> ignore

                        let pending = store.PendingInputs receipt.session |> ok

                        Expect.equal
                            (pending |> List.map _.id)
                            (pendingBefore |> List.map _.id)
                            "tool result and steering remain unconsumed and exact"

                        Expect.isTrue
                            (pending |> List.exists (fun input -> input.id = guidance.entry))
                            "guidance survives"

                        let selected, native = store.Conversation(receipt.session, limits) |> ok
                        Expect.equal selected.Length 3 "summary, pending round input and tool request remain selected"
                        Expect.equal native.Length 1 "the native tool response remains available"
                        Expect.equal native.Head.startIndex 2 "the native span moves with its retained tool request"
                        Expect.isTrue native.Head.predecessorsRemoved "native replay sees the removed predecessor"
                        store.CleanHistory(0L, 1024) |> ok |> ignore

                        Expect.equal
                            (store.Conversation(receipt.session, limits) |> ok)
                            (selected, native)
                            "retention pins the exact active sources"

                        (store :> IDisposable).Dispose()
                        use reopened = Store.openDirectory root |> ok

                        Expect.equal
                            (reopened.Conversation(receipt.session, limits) |> ok)
                            (selected, native)
                            "rebased references survive restart")
                testCase "a smaller summary that cannot fit with pending guidance preserves the old context"
                <| fun () ->
                    temporary (fun root ->
                        use store = Store.openDirectory root |> ok

                        store.Configure
                            { ExecutionLimits.defaults with
                                maxOutputTokens = 128L }

                        let session = seed store root
                        let before = store.Conversation(session, limits) |> ok
                        let guidance = admit store root "main" "huge-guidance" (String.replicate 20000 "x")
                        let ordinary = request store root session

                        let compact =
                            store.CompactionRequest(ordinary, fst before |> List.length, 20000L, 4096L, limits)
                            |> ok
                            |> Option.get

                        let _, observation = store.BeginCompaction(compact, now ()) |> ok

                        store.CompleteCompaction(
                            limits,
                            4096L,
                            observation.id,
                            CallOutcome.Returned(response "Earlier work."),
                            now ()
                        )
                        |> ok
                        |> ignore

                        Expect.equal
                            (store.Conversation(session, limits) |> ok)
                            before
                            "failed fit cannot select the smaller summary"

                        Expect.isTrue (store.Controls session |> ok).paused "hard fit failure suspends the Session"

                        Expect.isTrue
                            (store.PendingInputs session
                             |> ok
                             |> List.exists (fun input -> input.id = guidance.entry))
                            "guidance remains exact and pending")
                testCase "interrupted compaction preserves context and only starts fresh after explicit resume"
                <| fun () ->
                    temporary (fun root ->
                        let session, call, before =
                            use store = Store.openDirectory root |> ok
                            let session = seed store root
                            let before = store.Conversation(session, limits) |> ok

                            let call, _ = store.BeginCompaction(compact store root session, now ()) |> ok

                            session, call, before

                        use reopened = Store.openDirectory root |> ok
                        let mutable summaries = 0

                        let model =
                            { imageDetailPolicy = ImageDetailPolicy.PerImage
                              turn =
                                fun _ request _ ->
                                    match request.purpose with
                                    | ModelPurpose.Compact _ -> summaries <- summaries + 1
                                    | _ -> ()

                                    Task.FromResult(CallOutcome.Returned(response "Recovered summary.")) }

                        let execution = Execution(reopened, settings model)
                        execution.Recover()
                        admit reopened root "main" "after-restart" "continue" |> ignore
                        execution.RunUntilIdle(session, CancellationToken.None).GetAwaiter().GetResult()
                        Expect.equal summaries 0 "recovery and new guidance do not resume interrupted compaction"

                        Expect.equal
                            (reopened.Conversation(session, limits) |> ok)
                            before
                            "old context remains selected"

                        Expect.isTrue (reopened.Controls session |> ok).paused "restart suspension is explicit"

                        Expect.equal
                            (reopened.CallState call.id |> ok)
                            CallState.Settled
                            "interrupted request cannot replay"

                        reopened.ApplyControl(limits, session, "resume", source, SessionControl.Resume, now ())
                        |> ok
                        |> ignore

                        execution.RunUntilIdle(session, CancellationToken.None).GetAwaiter().GetResult()
                        Expect.equal summaries 1 "explicit resume authorizes a fresh summary"

                        Expect.equal
                            (reopened.Observations()
                             |> ok
                             |> List.filter (fun observation -> observation.id = call.id)
                             |> List.length)
                            1
                            "old operation is never retried")
                testCase "cancelled compaction commits usage but no summary or fallback"
                <| fun () ->
                    temporary (fun root ->
                        use store = Store.openDirectory root |> ok
                        let session = seed store root
                        let before = store.Conversation(session, limits) |> ok

                        let _, observation = store.BeginCompaction(compact store root session, now ()) |> ok

                        store.ApplyControl(limits, session, "cancel", source, SessionControl.Cancel, now ())
                        |> ok
                        |> ignore

                        store.CompleteCompaction(
                            limits,
                            4096L,
                            observation.id,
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
                            { imageDetailPolicy = ImageDetailPolicy.PerImage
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
                testCase "provider rejection shrinks context before a fresh request with unconsumed input"
                <| fun () ->
                    temporary (fun root ->
                        use store = Store.openDirectory root |> ok
                        let mutable turns = 0
                        let mutable compacted = false

                        let model =
                            { imageDetailPolicy = ImageDetailPolicy.PerImage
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
                                                CallOutcome.Refused(
                                                    Problem.provider
                                                        (ProviderError.create ProviderErrorKind.ContextLimit)
                                                        ExecutionEvidence.NotStarted
                                                        (body "context too long")
                                                )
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
                            store.Observations()
                            |> ok
                            |> List.filter (fun observation ->
                                observation.request
                                |> Option.exists (fun request -> request.purpose = ModelPurpose.Respond))

                        Expect.equal
                            (ordinary |> List.map _.id |> List.distinct |> List.length)
                            3
                            "the replacement request gets a fresh identity"

                        Expect.isEmpty (store.PendingInputs first.session |> ok) "input eventually consumed")
                testCase "compaction and task requests share the Session model and settings"
                <| fun () ->
                    temporary (fun root ->
                        use store = Store.openDirectory root |> ok
                        let session = seed store root
                        admit store root "main" "next" "continue" |> ignore
                        let requests = ResizeArray<TurnRequest>()
                        let calls = ResizeArray<CallId>()

                        let model =
                            { imageDetailPolicy = ImageDetailPolicy.PerImage
                              turn =
                                fun context request _ ->
                                    Expect.equal
                                        context.binding
                                        request.binding
                                        "execution uses the selected Session settings"

                                    Expect.equal request.binding.model "test" "summary uses the task model"
                                    requests.Add request
                                    calls.Add context.callId

                                    match request.purpose with
                                    | ModelPurpose.Compact _ ->
                                        Expect.isEmpty request.tools "summary cannot invoke tools"

                                        Expect.stringContains
                                            (Content.preview request.prefix)
                                            "4096 UTF-8 bytes"
                                            "summary receives its byte bound"

                                        Task.FromResult(CallOutcome.Returned(response "Earlier work completed."))
                                    | ModelPurpose.Respond -> Task.FromResult(CallOutcome.Returned(response "done")) }

                        let execution = Execution(store, settings model)
                        execution.RunUntilIdle(session, CancellationToken.None).GetAwaiter().GetResult()
                        Expect.equal requests.Count 2 "one summary then one task request"

                        Expect.notEqual
                            calls[0]
                            calls[1]
                            "compaction and task requests have distinct invocation identities"

                        Expect.equal requests[1].purpose ModelPurpose.Respond "task resumes after valid summary")
                testCase "oversized accepted message suspends without discarding it or later guidance"
                <| fun () ->
                    temporary (fun root ->
                        use store = Store.openDirectory root |> ok
                        let large = admit store root "main" "large" (String.replicate 40000 "x")
                        let small = admit store root "main" "small" "continue with this instead"
                        let requests = ResizeArray<TurnRequest>()
                        let notices = ResizeArray<Input>()

                        let model =
                            { imageDetailPolicy = ImageDetailPolicy.PerImage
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
                                        | RuntimeEvent.Notice input -> notices.Add input
                                        | _ -> () }
                            )

                        execution.RunUntilIdle(large.session, CancellationToken.None).GetAwaiter().GetResult()
                        Expect.isTrue (store.Controls large.session |> ok).paused "explicit action is required"
                        Expect.isEmpty requests "later guidance cannot silently replace accepted input"
                        let notice = notices |> Seq.exactlyOne

                        Expect.stringContains
                            (Content.preview notice.content)
                            (EntryId.toText large.entry)
                            "notice identifies the blocking input"

                        let pending = store.PendingInputs large.session |> ok

                        for id in [ large.entry; small.entry ] do
                            Expect.isTrue
                                (pending |> List.exists (fun input -> input.id = id))
                                "accepted message stays pending"

                        execution.RunUntilIdle(large.session, CancellationToken.None).GetAwaiter().GetResult()
                        Expect.equal notices.Count 1 "suspended work does not repeatedly observation the same request")
                testCase "a batch that exceeds context is consumed across turns without refusing fitting messages"
                <| fun () ->
                    temporary (fun root ->
                        use store = Store.openDirectory root |> ok
                        let first = admit store root "main" "first" (String.replicate 11000 "a")
                        let second = admit store root "main" "second" (String.replicate 11000 "b")
                        let handled = ResizeArray<EntryId>()

                        let model =
                            { imageDetailPolicy = ImageDetailPolicy.PerImage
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
                            [ first.entry; second.entry ]
                            "messages remain ordered and each is consumed once"

                        Expect.isFalse
                            (store.Controls first.session |> ok).paused
                            "batching fits the configured window"

                        Expect.isEmpty (store.PendingInputs first.session |> ok) "no messages were abandoned")
                testCase "manual compaction without an eligible prefix reports unchanged and keeps input usable"
                <| fun () ->
                    temporary (fun root ->
                        use store = Store.openDirectory root |> ok
                        let message = admit store root "main" "first" "hello"

                        store.ApplyControl(limits, message.session, "compact", source, SessionControl.Compact, now ())
                        |> ok
                        |> ignore

                        let requests = ResizeArray<TurnRequest>()

                        let model =
                            { imageDetailPolicy = ImageDetailPolicy.PerImage
                              turn =
                                fun _ request _ ->
                                    requests.Add request
                                    Task.FromResult(CallOutcome.Returned(response "done")) }

                        let execution = Execution(store, settings model)
                        execution.RunUntilIdle(message.session, CancellationToken.None).GetAwaiter().GetResult()
                        Expect.equal requests.Count 1 "no summary request is needed"
                        Expect.equal requests[0].purpose ModelPurpose.Respond "ordinary input proceeds"

                        Expect.isFalse
                            (store.Controls message.session |> ok).paused
                            "unchanged context is not a failure"

                        Expect.isFalse
                            (store.Controls message.session |> ok).compactRequested
                            "manual request is acknowledged")
                testCase "instruction read failure pauses only its Session"
                <| fun () ->
                    temporary (fun root ->
                        use store = Store.openDirectory root |> ok
                        let bad = admit store root "bad" "bad" "hello"
                        let good = admit store root "good" "good" "hello"
                        let notices = ResizeArray<Input>()

                        let model =
                            { imageDetailPolicy = ImageDetailPolicy.PerImage
                              turn = fun _ _ _ -> Task.FromResult(CallOutcome.Returned(response "ok")) }

                        let configuration =
                            { settings model with
                                notify =
                                    function
                                    | RuntimeEvent.Notice input ->
                                        let retained =
                                            store.ConversationRecord(EntryId.toText input.id, session = input.session)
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
