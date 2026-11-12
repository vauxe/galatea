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
    task {
        let root =
            Path.Combine(Path.GetTempPath(), "galatea-compaction-" + Guid.NewGuid().ToString("N"))

        try
            return! action root
        finally
            if Directory.Exists root then
                Directory.Delete(root, true)
    }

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

    { facts =
        { session = session
          purpose = ModelPurpose.Respond
          imageDetailPolicy = ImageDetailPolicy.PerImage
          binding = binding root
          prefix = body "instructions"
          prefixDigest = "prefix"
          tools = []
          inputs = inputs |> List.map _.id }
      conversation = Transcript.appendInputs history inputs
      envelopes = envelopes }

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

let private seedToolHistory messages (store: Store) root =
    let declaration =
        { name = "work"
          description = "work"
          inputSchema = ExactText.tryCreate 4096L "{}" |> ok
          contractKey = "work" }

    let mutable session = None

    for index, message in List.indexed messages do
        let receipt = admit store root "tool-history" (string index) message
        session <- Some receipt.session

        let turn =
            (let requestFactsSource = request store root receipt.session

             { requestFactsSource with
                 facts =
                     { requestFactsSource.facts with
                         tools = [ declaration ] } })

        let _, observation = store.BeginModelStep(turn, now ()) |> ok

        let output =
            { response "" with
                items =
                    [ ModelItem.ToolCall
                          { providerCallId = string index
                            name = "work"
                            arguments = declaration.inputSchema } ]
                envelope =
                    Some
                        { startIndex = turn.conversation.Length
                          itemCount = 1
                          outputTokens = Some 10L
                          dialect = turn.binding.dialect
                          model = turn.binding.model
                          prefixDigest = turn.prefixDigest
                          predecessorsRemoved = false
                          content = ExactText.tryCreate 4096L "native-call" |> ok } }

        let _, children, _ =
            store.CommitTurn(limits, observation.id, output, (fun _ _ -> Ok(CallResources.execution None)), now ())
            |> ok

        let _, running = store.StartTool(children.Head.id, now ()) |> ok

        store.CompleteTool(limits, running.id, CallOutcome.Returned(Some(body (String.replicate 10000 "r"))), now ())
        |> ok
        |> ignore

        let turn = request store root receipt.session
        let _, observation = store.BeginModelStep(turn, now ()) |> ok

        store.CommitTurn(limits, observation.id, response "Result observed.", (fun _ _ -> Error "no tools"), now ())
        |> ok
        |> ignore

    session.Value

let private compact (store: Store) root session =
    let request = request store root session

    store.CompactionRequest(request, request.conversation.Length - request.inputs.Length, 128_000L, 96_000L, limits)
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
              [ testCaseTask "context-limit stop preserves partial work and forces compaction before continuing"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root ->
                                task {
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
                                                                         (Content.preview body)
                                                                             .Contains("Earlier work.")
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
                                    do! execution.RunUntilIdle(first.session, CancellationToken.None)
                                    admit store root "main" "second" "continue" |> ignore
                                    do! execution.RunUntilIdle(first.session, CancellationToken.None)
                                    Expect.equal turns 3 "one partial turn and one continuation"
                                    Expect.isTrue compacted "summary ran"

                                    return
                                        Expect.isFalse
                                            (store.Controls first.session |> ok).compactRequested
                                            "compaction request was fulfilled"
                                })

                    }
                testCaseTask "a bounded prefix preserves user originals and rebased native tail after reopening"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root ->
                                task {
                                    let session, expected =
                                        use store = Store.openDirectory root |> ok
                                        let session = seedWithEnvelopes store root
                                        let ordinary = request store root session

                                        let compact =
                                            store.CompactionRequest(
                                                ordinary,
                                                ordinary.conversation.Length - 2,
                                                128_000L,
                                                96_000L,
                                                limits
                                            )
                                            |> ok
                                            |> Option.get

                                        Expect.isEmpty compact.tools "summary cannot invoke tools"
                                        Expect.isEmpty compact.envelopes "portable compaction drops envelopes"

                                        let cut =
                                            match compact.purpose with
                                            | ModelPurpose.Compact cut -> cut
                                            | _ -> failtest "purpose"

                                        let prior, native = store.Conversation(session, limits) |> ok
                                        let tail = prior |> List.skip cut.itemCount

                                        let retained = [ prior[2] ] @ tail

                                        let retainedEnvelopes =
                                            SessionContext.retainedEnvelopes cut.itemCount prior.Length 2 native

                                        Expect.equal retainedEnvelopes.Length 1 "the recent native response survives"
                                        Expect.equal tail.Length 2 "the latest complete exchange remains exact"
                                        let _, observation = store.BeginCompaction(compact, now ()) |> ok

                                        store.CompleteCompaction(
                                            limits,
                                            observation.id,
                                            CallOutcome.Returned(response "Task and decisions."),
                                            now ()
                                        )
                                        |> ok
                                        |> ignore

                                        let history, envelopes = store.Conversation(session, limits) |> ok
                                        Expect.equal (List.tail history) retained "retained tail is unchanged"

                                        Expect.equal
                                            envelopes
                                            retainedEnvelopes
                                            "safe spans are committed with the checkpoint"

                                        Expect.equal
                                            history.Length
                                            (1 + retained.Length)
                                            "summary precedes originals and the retained exchange"

                                        let next = request store root session

                                        let result =
                                            (store.ModelDiagnostics(session, Some observation.id) |> ok)
                                                .compaction.Value.result.Value

                                        Expect.equal
                                            (result.GetProperty("estimated_input_tokens_after").GetInt64())
                                            (Context.estimate next)
                                            "a bounded cutoff includes the complete retained native tail in its estimate"

                                        let nextPlan =
                                            store.CompactionRequest(
                                                next,
                                                next.conversation.Length,
                                                128_000L,
                                                96_000L,
                                                limits
                                            )
                                            |> ok
                                            |> Option.get

                                        match nextPlan.purpose with
                                        | ModelPurpose.Compact nextCut ->
                                            Expect.equal
                                                nextCut.itemCount
                                                history.Length
                                                "retained cutoff is rebased with the context"
                                        | _ -> failtest "expected compaction"

                                        session, (history, envelopes)

                                    use reopened = Store.openDirectory root |> ok

                                    return
                                        Expect.equal
                                            (reopened.Conversation(session, limits) |> ok)
                                            expected
                                            "reopen uses committed summary"
                                })

                    }
                testCaseTask "compaction excludes native spans crossing its cut and unanchored reasoning"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root ->
                                task {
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
                                            96_000L,
                                            limits
                                        )
                                        |> ok
                                        |> Option.get

                                    match compact.purpose with
                                    | ModelPurpose.Compact cut ->
                                        Expect.equal cut.itemCount 4 "cut remains between complete turns"

                                        return
                                            Expect.isEmpty
                                                (SessionContext.retainedEnvelopes
                                                    cut.itemCount
                                                    (original.conversation.Length - 2)
                                                    3
                                                    malformed)
                                                "no span outside the retained history survives"
                                    | _ -> return failtest "expected compaction"
                                })

                    }
                testCaseTask "user originals survive large tool results repeated compaction cleanup and restart"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root ->
                                task {
                                    let messages =
                                        [ "Keep the original public API."
                                          "Correction: change only the internal implementation."
                                          "Continue with that constraint." ]

                                    let session, selected, savedDiagnostics =
                                        use store = Store.openDirectory root |> ok
                                        let session = seedToolHistory messages store root
                                        let before, native = store.Conversation(session, limits) |> ok
                                        let planned = compact store root session

                                        let cut =
                                            match planned.purpose with
                                            | ModelPurpose.Compact value -> value
                                            | _ -> failtest "expected compaction"

                                        Expect.equal
                                            cut.itemCount
                                            before.Length
                                            "the latest complete boundary is selected"

                                        let _, observation = store.BeginCompaction(planned, Instant 100L) |> ok
                                        let pending = store.ModelDiagnostics(session, Some observation.id) |> ok

                                        Expect.isNone
                                            pending.compaction.Value.result
                                            "an unfinished call has no success result"

                                        Expect.isNone pending.elapsed_ms "an unfinished call has no duration"

                                        store.CompleteCompaction(
                                            limits,
                                            observation.id,
                                            CallOutcome.Returned(response "Work so far."),
                                            Instant 125L
                                        )
                                        |> ok
                                        |> ignore

                                        let continued = request store root session

                                        let originals =
                                            before
                                            |> List.filter (function
                                                | TranscriptItem.Input(InputSource.User, _) -> true
                                                | _ -> false)

                                        Expect.equal
                                            continued.conversation
                                            (continued.conversation.Head
                                             :: (originals @ (before |> List.skip cut.itemCount)))
                                            "originals precede the exact recent tail"

                                        Expect.equal
                                            continued.envelopes
                                            (SessionContext.retainedEnvelopes
                                                cut.itemCount
                                                before.Length
                                                (1 + originals.Length)
                                                native)
                                            "native calls move with their complete exchanges"

                                        Expect.isTrue
                                            (Context.closed continued.conversation)
                                            "native pairing remains valid"

                                        let diagnostics = store.ModelDiagnostics(session, Some observation.id) |> ok
                                        let result = diagnostics.compaction.Value.result.Value

                                        Expect.equal
                                            (result.GetProperty("status").GetString())
                                            "installed"
                                            "installation is recorded"

                                        Expect.equal
                                            (result.GetProperty("estimated_input_tokens_after").GetInt64())
                                            (Context.estimate continued)
                                            "the saved projection matches the installed request"

                                        Expect.equal
                                            diagnostics.elapsed_ms
                                            (Some 25L)
                                            "duration reuses invocation timestamps"

                                        Expect.equal
                                            (diagnostics.compaction.Value.result.Value
                                                .GetProperty("retained_user_count")
                                                .GetInt32())
                                            originals.Length
                                            "retained original count is inspectable"

                                        Expect.isNone
                                            (store.CompactionRequest(
                                                continued,
                                                continued.conversation.Length,
                                                128_000L,
                                                96_000L,
                                                limits
                                             )
                                             |> ok)
                                            "unchanged summarized history cannot trigger another compaction"

                                        admit store root "tool-history" "after-compaction" "Keep going." |> ignore
                                        let turn = request store root session
                                        let _, nextTurn = store.BeginModelStep(turn, now ()) |> ok

                                        store.CommitTurn(
                                            limits,
                                            nextTurn.id,
                                            response (String.replicate 10000 "a"),
                                            (fun _ _ -> Error "no tools"),
                                            now ()
                                        )
                                        |> ok
                                        |> ignore

                                        let next = compact store root session
                                        let _, nextObservation = store.BeginCompaction(next, now ()) |> ok

                                        store.CompleteCompaction(
                                            limits,
                                            nextObservation.id,
                                            CallOutcome.Returned(response "Updated handoff."),
                                            now ()
                                        )
                                        |> ok
                                        |> ignore

                                        let selected = store.Conversation(session, limits) |> ok

                                        let users =
                                            fst selected
                                            |> List.choose (function
                                                | TranscriptItem.Input(InputSource.User, content) ->
                                                    Some(Content.preview content)
                                                | _ -> None)

                                        Expect.equal
                                            users
                                            (messages @ [ "Keep going." ])
                                            "repeated compaction retains original user order without duplicates"

                                        store.CleanHistory(0L, 1024) |> ok |> ignore

                                        session,
                                        selected,
                                        (store.ModelDiagnostics(session, Some nextObservation.id) |> ok)

                                    use reopened = Store.openDirectory root |> ok

                                    Expect.equal
                                        (reopened.Conversation(session, limits) |> ok)
                                        selected
                                        "cleanup and restart preserve selected original records"

                                    let call = CallId.tryParse savedDiagnostics.call_id |> ok
                                    let diagnostics = reopened.ModelDiagnostics(session, Some call) |> ok

                                    Expect.equal
                                        (diagnostics.compaction.Value.result.Value
                                            .GetProperty("retained_user_count")
                                            .GetInt32())
                                        (savedDiagnostics.compaction.Value.result.Value
                                            .GetProperty("retained_user_count")
                                            .GetInt32())
                                        "retention diagnostics survive restart"

                                    return
                                        Expect.equal
                                            (diagnostics.compaction.Value.result.Value.GetRawText())
                                            (savedDiagnostics.compaction.Value.result.Value.GetRawText())
                                            "completion diagnostics survive restart"
                                })

                    }
                testCaseTask "actual summary size controls whole-message retention below the trigger"
                <| fun () ->
                    task {
                        for summary, retainedCount in
                            [ String.replicate 512 "s", 2
                              String.replicate 5000 "s", 1
                              String.replicate 9000 "s", 0
                              String.replicate 2000 "界", 0
                              String.replicate 1250 "😀", 1 ] do
                            do!
                                temporary (fun root ->
                                    task {
                                        use store = Store.openDirectory root |> ok
                                        let session = seedWithEnvelopes store root
                                        let ordinary = request store root session
                                        let history, _ = store.Conversation(session, limits) |> ok

                                        let planned =
                                            store.CompactionRequest(
                                                ordinary,
                                                history.Length,
                                                128_000L,
                                                11_000L,
                                                limits
                                            )
                                            |> ok
                                            |> Option.get

                                        Expect.isFalse
                                            ((Content.preview planned.prefix).Contains("UTF-8 bytes"))
                                            "handoff instructions do not impose a separate summary length"

                                        let _, observation = store.BeginCompaction(planned, now ()) |> ok

                                        store.CompleteCompaction(
                                            limits,
                                            observation.id,
                                            CallOutcome.Returned(response summary),
                                            now ()
                                        )
                                        |> ok
                                        |> ignore

                                        let continued = request store root session

                                        let originals =
                                            [ 0; 2; 4 ]
                                            |> List.skip (3 - retainedCount)
                                            |> List.map (fun index -> history[index])

                                        Expect.equal
                                            (List.tail continued.conversation)
                                            originals
                                            "actual space retains the newest complete originals without copying"

                                        Expect.isLessThanOrEqual
                                            (Context.estimate continued)
                                            11_000L
                                            "the replacement is below the trigger"

                                        Expect.isLessThan
                                            (Context.estimate continued)
                                            (Context.estimate ordinary)
                                            "the request shrinks"

                                        let result =
                                            (store.ModelDiagnostics(session, Some observation.id) |> ok)
                                                .compaction.Value.result.Value

                                        Expect.equal
                                            (result.GetProperty("status").GetString())
                                            "installed"
                                            "summary accepted"

                                        Expect.equal
                                            (result.GetProperty("estimated_input_tokens_after").GetInt64())
                                            (Context.estimate continued)
                                            "diagnostics measure the actual selection"

                                        return
                                            Expect.equal
                                                (result.GetProperty("retained_user_count").GetInt32())
                                                retainedCount
                                                "only installed originals are counted"
                                    })

                    }
                testCaseTask "user originals have no independent twenty-thousand unit ceiling"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root ->
                                task {
                                    use store = Store.openDirectory root |> ok
                                    let messages = [ "Old constraint."; String.replicate 24000 "u" ]
                                    let session = seedToolHistory messages store root
                                    let planned = compact store root session
                                    let _, observation = store.BeginCompaction(planned, now ()) |> ok

                                    store.CompleteCompaction(
                                        limits,
                                        observation.id,
                                        CallOutcome.Returned(response "Current constraints."),
                                        now ()
                                    )
                                    |> ok
                                    |> ignore

                                    let users =
                                        (request store root session).conversation
                                        |> List.choose (function
                                            | TranscriptItem.Input(InputSource.User, value) ->
                                                Some(Content.preview value)
                                            | _ -> None)

                                    return
                                        Expect.equal
                                            users
                                            messages
                                            "complete large user input fits the actual request budget"
                                })

                    }
                testCaseTask "oversized newer user text does not retain older corrections alone"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root ->
                                task {
                                    use store = Store.openDirectory root |> ok

                                    let session =
                                        seedToolHistory [ "Old constraint."; String.replicate 24000 "u" ] store root

                                    let ordinary = request store root session

                                    let planned =
                                        store.CompactionRequest(
                                            ordinary,
                                            ordinary.conversation.Length,
                                            128_000L,
                                            16_000L,
                                            limits
                                        )
                                        |> ok
                                        |> Option.get

                                    let _, observation = store.BeginCompaction(planned, now ()) |> ok

                                    store.CompleteCompaction(
                                        limits,
                                        observation.id,
                                        CallOutcome.Returned(response "The current constraints."),
                                        now ()
                                    )
                                    |> ok
                                    |> ignore

                                    let continued = request store root session

                                    return
                                        Expect.isFalse
                                            (continued.conversation
                                             |> List.exists (function
                                                 | TranscriptItem.Input(InputSource.User, _) -> true
                                                 | _ -> false))
                                            "retention stops at the newest message that cannot fit"
                                })

                    }
                testCaseTask "mandatory context and pending guidance consume the replacement budget"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root ->
                                task {
                                    use store = Store.openDirectory root |> ok

                                    store.Configure
                                        { ExecutionLimits.defaults with
                                            maxOutputTokens = 128L }

                                    let session = seed store root
                                    let guidance = admit store root "main" "pending" (String.replicate 1000 "g")

                                    let ordinary =
                                        (let requestFactsSource = request store root session

                                         { requestFactsSource with
                                             facts =
                                                 { requestFactsSource.facts with
                                                     prefix = body (String.replicate 16000 "i") } })

                                    let historyLength = ordinary.conversation.Length - ordinary.inputs.Length

                                    let planned =
                                        store.CompactionRequest(ordinary, historyLength, 20_000L, 19_000L, limits)
                                        |> ok
                                        |> Option.get

                                    Expect.isEmpty planned.inputs "the summary cannot consume new guidance"
                                    let _, observation = store.BeginCompaction(planned, now ()) |> ok

                                    store.CompleteCompaction(
                                        limits,
                                        observation.id,
                                        CallOutcome.Returned(response "Earlier work."),
                                        now ()
                                    )
                                    |> ok
                                    |> ignore

                                    Expect.isTrue
                                        (store.PendingInputs session
                                         |> ok
                                         |> List.exists (fun input -> input.id = guidance.entry))
                                        "guidance remains exact and pending"

                                    let continued =
                                        (let requestFactsSource = request store root session

                                         { requestFactsSource with
                                             facts =
                                                 { requestFactsSource.facts with
                                                     prefix = ordinary.prefix } })

                                    Expect.isLessThanOrEqual
                                        (Context.estimate continued)
                                        19_000L
                                        "instructions and pending guidance count toward the trigger target"

                                    let history, _ = store.Conversation(session, limits) |> ok

                                    return
                                        Expect.equal
                                            history.Length
                                            1
                                            "required content leaves no room for original copies"
                                })

                    }
                testCaseTask "a fitting summary above the retention target does not restore optional originals"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root ->
                                task {
                                    use store = Store.openDirectory root |> ok
                                    let session = seed store root
                                    let ordinary = request store root session

                                    let planned =
                                        store.CompactionRequest(
                                            ordinary,
                                            ordinary.conversation.Length,
                                            128_000L,
                                            5000L,
                                            limits
                                        )
                                        |> ok
                                        |> Option.get

                                    let _, observation = store.BeginCompaction(planned, now ()) |> ok

                                    store.CompleteCompaction(
                                        limits,
                                        observation.id,
                                        CallOutcome.Returned(response (String.replicate 6000 "s")),
                                        now ()
                                    )
                                    |> ok
                                    |> ignore

                                    let continued = request store root session
                                    Expect.equal continued.conversation.Length 1 "only the summary is selected"

                                    Expect.isLessThan
                                        (Context.estimate continued)
                                        (Context.estimate ordinary)
                                        "the request shrinks"

                                    Expect.isFalse
                                        (store.Controls session |> ok).paused
                                        "a soft threshold does not block a fitting summary"

                                    let result =
                                        (store.ModelDiagnostics(session, Some observation.id) |> ok)
                                            .compaction.Value.result.Value

                                    Expect.equal
                                        (result.GetProperty("status").GetString())
                                        "installed"
                                        "installation is recorded"

                                    return
                                        Expect.equal
                                            (result.GetProperty("retained_user_count").GetInt32())
                                            0
                                            "no originals refill the request"
                                })

                    }
                testCaseTask "oversized summary instructions refuse compaction without a store failure"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root ->
                                task {
                                    use store = Store.openDirectory root |> ok
                                    let session = seed store root
                                    let ordinary = request store root session
                                    let before = store.Conversation(session, limits) |> ok
                                    let observations = store.Observations() |> ok

                                    Expect.isError
                                        (store.CompactionRequest(
                                            ordinary,
                                            ordinary.conversation.Length,
                                            128_000L,
                                            96_000L,
                                            { limits with
                                                maxInlineUtf8Bytes = 512L }
                                        ))
                                        "bounded prompt construction returns an explicit refusal"

                                    Expect.equal
                                        (store.Conversation(session, limits) |> ok)
                                        before
                                        "the selected context remains intact"

                                    return
                                        Expect.equal
                                            (store.Observations() |> ok)
                                            observations
                                            "no summary call was admitted"
                                })

                    }
                testCaseTask "summary header and multibyte text must fit the content limit together"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root ->
                                task {
                                    use store = Store.openDirectory root |> ok
                                    let session = seed store root
                                    let before = store.Conversation(session, limits) |> ok
                                    let planned = compact store root session
                                    let _, observation = store.BeginCompaction(planned, now ()) |> ok

                                    store.CompleteCompaction(
                                        limits,
                                        observation.id,
                                        CallOutcome.Returned(response (String.replicate 21845 "界")),
                                        now ()
                                    )
                                    |> ok
                                    |> ignore

                                    Expect.equal
                                        (store.Conversation(session, limits) |> ok)
                                        before
                                        "valid 65535-byte response plus header cannot replace context"

                                    return
                                        Expect.isTrue
                                            (store.Controls session |> ok).paused
                                            "content overflow is a recoverable compaction failure"
                                })

                    }
                testCaseTask "oversized compaction output preserves context and records a bounded failure"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root ->
                                task {
                                    use store = Store.openDirectory root |> ok
                                    let session = seed store root
                                    let before = store.Conversation(session, limits) |> ok

                                    let _, observation =
                                        store.BeginCompaction(compact store root session, now ()) |> ok

                                    let output =
                                        { response "unused" with
                                            items =
                                                List.replicate 2 (ModelItem.Text(body (String.replicate 40000 "x"))) }

                                    let completed =
                                        store.CompleteCompaction(
                                            limits,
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

                                    return
                                        Expect.isLessThan
                                            (Serialization.encode completed).Length
                                            10000
                                            "raw oversized response is not retained"
                                })

                    }
                testCaseTask "native envelopes and compaction cuts require complete fields and round-trip exactly"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root ->
                                task {
                                    use store = Store.openDirectory root |> ok
                                    let session = seedWithEnvelopes store root
                                    let envelope = request store root session |> _.envelopes |> List.last

                                    let removeField name value =
                                        let json =
                                            System.Text.Json.Nodes.JsonNode.Parse(Serialization.encode value)
                                            |> nonNull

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
                                                removeField field envelope
                                                |> Serialization.decode<NativeEnvelope>
                                                |> ignore)
                                            "every envelope field is required"

                                    for field in
                                        [ "itemCount"
                                          "originalTokens"
                                          "requiredTokens"
                                          "maxInputTokens"
                                          "targetTokens" ] do
                                        Expect.throws
                                            (fun () ->
                                                removeField field cut |> Serialization.decode<CompactionCut> |> ignore)
                                            "the compaction checkpoint and estimation model are required"

                                    return ()
                                })

                    }
                testCaseTask "summary context replacement is atomic with its history record"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root ->
                                task {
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

                                    return
                                        Expect.equal
                                            (store.Conversation(session, limits) |> ok |> fst |> List.length)
                                            4
                                            "one summary and all fitting originals replace the covered prefix"
                                })

                    }
                testCaseTask "invalid summaries preserve context and suspend without an automatic retry"
                <| fun () ->
                    task {
                        for invalid in
                            [ CallOutcome.Returned
                                  { response "" with
                                      items = [ ModelItem.Invalid "broken item" ] }
                              CallOutcome.Returned(response (String.replicate 20000 "x"))
                              CallOutcome.Failed(Problem.create (body "provider failed"))
                              CallOutcome.Refused(Problem.create (body "try again")) ] do
                            do!
                                temporary (fun root ->
                                    task {
                                        use store = Store.openDirectory root |> ok
                                        let session = seedWithEnvelopes store root
                                        let before = store.Conversation(session, limits) |> ok
                                        let compact = compact store root session
                                        let call, observation = store.BeginCompaction(compact, now ()) |> ok

                                        store.CompleteCompaction(limits, observation.id, invalid, now ())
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

                                        Expect.isTrue
                                            (store.Controls session |> ok).paused
                                            "failure requires explicit resume"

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
                                                 && (Content.preview input.content).Contains
                                                     "Previous context remains selected"))
                                            "failure is retained"

                                        let diagnostics = store.ModelDiagnostics(session, Some call.id) |> ok
                                        let result = diagnostics.compaction.Value.result.Value

                                        Expect.equal
                                            (result.GetProperty("status").GetString())
                                            "failed"
                                            "failed replacements are identifiable"

                                        Expect.isFalse
                                            (String.IsNullOrWhiteSpace(result.GetProperty("failure").GetString()))
                                            "validation failure has a reason"

                                        return
                                            Expect.equal
                                                (result.GetProperty("estimated_input_tokens_after").ValueKind)
                                                System.Text.Json.JsonValueKind.Null
                                                "failure never claims a smaller installed request"
                                    })

                    }
                testCaseTask "compaction preserves unconsumed native results and their calls outside its cut"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root ->
                                task {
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
                                        (let requestFactsSource = request store root receipt.session

                                         { requestFactsSource with
                                             facts =
                                                 { requestFactsSource.facts with
                                                     tools = [ declaration ] } })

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

                                    Expect.equal
                                        selected.Length
                                        6
                                        "summary, retained user originals and pending tool round remain selected"

                                    Expect.equal native.Length 1 "the native tool response remains available"

                                    Expect.equal
                                        native.Head.startIndex
                                        5
                                        "the native span moves with its retained tool request"

                                    Expect.isTrue
                                        native.Head.predecessorsRemoved
                                        "native replay sees the removed predecessor"

                                    store.CleanHistory(0L, 1024) |> ok |> ignore

                                    Expect.equal
                                        (store.Conversation(receipt.session, limits) |> ok)
                                        (selected, native)
                                        "retention pins the exact active sources"

                                    (store :> IDisposable).Dispose()
                                    use reopened = Store.openDirectory root |> ok

                                    return
                                        Expect.equal
                                            (reopened.Conversation(receipt.session, limits) |> ok)
                                            (selected, native)
                                            "rebased references survive restart"
                                })

                    }
                testCaseTask "oversized mandatory guidance refuses compaction before model execution"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root ->
                                task {
                                    use store = Store.openDirectory root |> ok

                                    store.Configure
                                        { ExecutionLimits.defaults with
                                            maxOutputTokens = 128L }

                                    let session = seed store root
                                    let before = store.Conversation(session, limits) |> ok
                                    let guidance = admit store root "main" "huge-guidance" (String.replicate 20000 "x")
                                    let ordinary = request store root session
                                    let observations = store.Observations() |> ok

                                    Expect.isError
                                        (store.CompactionRequest(
                                            ordinary,
                                            fst before |> List.length,
                                            20000L,
                                            19_872L,
                                            limits
                                        ))
                                        "no summary request can make the mandatory guidance fit"

                                    Expect.equal
                                        (store.Conversation(session, limits) |> ok)
                                        before
                                        "context is unchanged"

                                    Expect.equal (store.Observations() |> ok) observations "no model call was admitted"

                                    return
                                        Expect.isTrue
                                            (store.PendingInputs session
                                             |> ok
                                             |> List.exists (fun input -> input.id = guidance.entry))
                                            "guidance remains exact and pending"
                                })

                    }
                testCaseTask "interrupted compaction preserves context and only starts fresh after explicit resume"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root ->
                                task {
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
                                    do! execution.RunUntilIdle(session, CancellationToken.None)

                                    Expect.equal
                                        summaries
                                        0
                                        "recovery and new guidance do not resume interrupted compaction"

                                    Expect.equal
                                        (reopened.Conversation(session, limits) |> ok)
                                        before
                                        "old context remains selected"

                                    Expect.isTrue
                                        (reopened.Controls session |> ok).paused
                                        "restart suspension is explicit"

                                    Expect.equal
                                        (reopened.CallState call.id |> ok)
                                        CallState.Settled
                                        "interrupted request cannot replay"

                                    reopened.ApplyControl(
                                        limits,
                                        session,
                                        "resume",
                                        source,
                                        SessionControl.Resume,
                                        now ()
                                    )
                                    |> ok
                                    |> ignore

                                    do! execution.RunUntilIdle(session, CancellationToken.None)
                                    Expect.equal summaries 1 "explicit resume authorizes a fresh summary"

                                    return
                                        Expect.equal
                                            (reopened.Observations()
                                             |> ok
                                             |> List.filter (fun observation -> observation.id = call.id)
                                             |> List.length)
                                            1
                                            "old operation is never retried"
                                })

                    }
                testCaseTask "cancelled compaction commits usage but no summary or fallback"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root ->
                                task {
                                    use store = Store.openDirectory root |> ok
                                    let session = seed store root
                                    let before = store.Conversation(session, limits) |> ok

                                    let _, observation =
                                        store.BeginCompaction(compact store root session, now ()) |> ok

                                    store.ApplyControl(
                                        limits,
                                        session,
                                        "cancel",
                                        source,
                                        SessionControl.Cancel,
                                        now ()
                                    )
                                    |> ok
                                    |> ignore

                                    store.CompleteCompaction(
                                        limits,
                                        observation.id,
                                        CallOutcome.Returned(response "must not install"),
                                        now ()
                                    )
                                    |> ok
                                    |> ignore

                                    Expect.equal
                                        (store.Conversation(session, limits) |> ok)
                                        before
                                        "cancel cannot change context"

                                    Expect.equal
                                        (store.BudgetUsage session |> ok)
                                        80L
                                        "all four provider usages remain charged"

                                    let diagnostics = store.ModelDiagnostics(session, Some observation.id) |> ok
                                    let result = diagnostics.compaction.Value.result.Value

                                    Expect.equal
                                        (result.GetProperty("status").GetString())
                                        "cancelled"
                                        "cancellation is distinct from validation failure"

                                    return
                                        Expect.equal
                                            (result.GetProperty("estimated_input_tokens_after").ValueKind)
                                            System.Text.Json.JsonValueKind.Null
                                            "cancelled output has no installed estimate"
                                })

                    } ]
          testList
              "e2e"
              [ testCaseTask "automatic compaction continues the task and consumes each new input once"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root ->
                                task {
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

                                                    Task.FromResult(
                                                        CallOutcome.Returned(response "Earlier task context.")
                                                    )
                                                | ModelPurpose.Respond ->
                                                    turns <- turns + 1

                                                    Task.FromResult(
                                                        CallOutcome.Returned(response (String.replicate 3000 "a"))
                                                    ) }

                                    let execution = Execution(store, settings model)

                                    for number in 1..3 do
                                        let receipt =
                                            admit
                                                store
                                                root
                                                "main"
                                                (string number)
                                                (String.replicate 4000 (string number))

                                        do! execution.RunUntilIdle(receipt.session, CancellationToken.None)
                                        Expect.isEmpty (store.PendingInputs receipt.session |> ok) "new input consumed"

                                    Expect.equal turns 3 "one ordinary turn for each message"

                                    return
                                        Expect.isGreaterThan compacted 0 "context threshold invokes durable compaction"
                                })

                    }
                testCaseTask "provider rejection shrinks context before a fresh request with unconsumed input"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root ->
                                task {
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
                                                                    (ProviderError.create
                                                                        ProviderErrorKind.ContextLimit)
                                                                    ExecutionEvidence.NotStarted
                                                                    (body "context too long")
                                                            )
                                                        )
                                                    else
                                                        if turns = 3 then
                                                            Expect.isTrue
                                                                compacted
                                                                "a rejected request cannot be resent unchanged"

                                                        Task.FromResult(
                                                            CallOutcome.Returned(response (String.replicate 3000 "a"))
                                                        ) }

                                    let configuration =
                                        { settings model with
                                            context = ContextPolicy.defaults }

                                    let execution = Execution(store, configuration)
                                    let first = admit store root "main" "first" (String.replicate 4000 "b")
                                    do! execution.RunUntilIdle(first.session, CancellationToken.None)
                                    admit store root "main" "second" "continue" |> ignore
                                    do! execution.RunUntilIdle(first.session, CancellationToken.None)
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

                                    return
                                        Expect.isEmpty
                                            (store.PendingInputs first.session |> ok)
                                            "input eventually consumed"
                                })

                    }
                testCaseTask "compaction and task requests share the Session model and settings"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root ->
                                task {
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

                                                    Task.FromResult(
                                                        CallOutcome.Returned(response "Earlier work completed.")
                                                    )
                                                | ModelPurpose.Respond ->
                                                    Task.FromResult(CallOutcome.Returned(response "done")) }

                                    let execution = Execution(store, settings model)
                                    do! execution.RunUntilIdle(session, CancellationToken.None)
                                    Expect.equal requests.Count 2 "one summary then one task request"

                                    Expect.notEqual
                                        calls[0]
                                        calls[1]
                                        "compaction and task requests have distinct invocation identities"

                                    return
                                        Expect.equal
                                            requests[1].purpose
                                            ModelPurpose.Respond
                                            "task resumes after valid summary"
                                })

                    }
                testCaseTask "oversized accepted message suspends without discarding it or later guidance"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root ->
                                task {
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

                                    do! execution.RunUntilIdle(large.session, CancellationToken.None)

                                    Expect.isTrue
                                        (store.Controls large.session |> ok).paused
                                        "explicit action is required"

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

                                    do! execution.RunUntilIdle(large.session, CancellationToken.None)

                                    return
                                        Expect.equal
                                            notices.Count
                                            1
                                            "suspended work does not repeatedly observation the same request"
                                })

                    }
                testCaseTask "a batch that exceeds context is consumed across turns without refusing fitting messages"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root ->
                                task {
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
                                                    Task.FromResult(
                                                        CallOutcome.Returned(response "Earlier message was handled.")
                                                    )
                                                | ModelPurpose.Respond ->
                                                    handled.AddRange request.inputs
                                                    Task.FromResult(CallOutcome.Returned(response "done")) }

                                    let execution = Execution(store, settings model)
                                    do! execution.RunUntilIdle(first.session, CancellationToken.None)

                                    Expect.equal
                                        (List.ofSeq handled)
                                        [ first.entry; second.entry ]
                                        "messages remain ordered and each is consumed once"

                                    Expect.isFalse
                                        (store.Controls first.session |> ok).paused
                                        "batching fits the configured window"

                                    return
                                        Expect.isEmpty
                                            (store.PendingInputs first.session |> ok)
                                            "no messages were abandoned"
                                })

                    }
                testCaseTask "manual compaction without an eligible prefix reports unchanged and keeps input usable"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root ->
                                task {
                                    use store = Store.openDirectory root |> ok
                                    let message = admit store root "main" "first" "hello"

                                    store.ApplyControl(
                                        limits,
                                        message.session,
                                        "compact",
                                        source,
                                        SessionControl.Compact,
                                        now ()
                                    )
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
                                    do! execution.RunUntilIdle(message.session, CancellationToken.None)
                                    Expect.equal requests.Count 1 "no summary request is needed"
                                    Expect.equal requests[0].purpose ModelPurpose.Respond "ordinary input proceeds"

                                    Expect.isFalse
                                        (store.Controls message.session |> ok).paused
                                        "unchanged context is not a failure"

                                    return
                                        Expect.isFalse
                                            (store.Controls message.session |> ok).compactRequested
                                            "manual request is acknowledged"
                                })

                    }
                testCaseTask "instruction read failure pauses only its Session"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root ->
                                task {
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
                                                        store.ConversationRecord(
                                                            EntryId.toText input.id,
                                                            session = input.session
                                                        )
                                                        |> ok
                                                        |> Option.get

                                                    Expect.equal
                                                        retained.payload
                                                        (ConversationPayload.Input input)
                                                        "the notice commits before publication"

                                                    notices.Add input
                                                | RuntimeEvent.Problem _ ->
                                                    failtest
                                                        "a retained context notice must not also become a transient problem"
                                                | _ -> ()
                                            prefix =
                                                fun session ->
                                                    if session.id = bad.session then
                                                        invalidOp "instruction read failed"
                                                    else
                                                        body "instructions" }

                                    let execution = Execution(store, configuration)
                                    do! execution.RunUntilIdle(bad.session, CancellationToken.None)
                                    do! execution.RunUntilIdle(good.session, CancellationToken.None)

                                    Expect.isTrue
                                        (store.Controls bad.session |> ok).paused
                                        "bad Session pauses durably"

                                    let notice = notices |> Seq.exactlyOne
                                    Expect.equal notice.session bad.session "the notice belongs to the failing Session"

                                    Expect.stringContains
                                        (Content.preview notice.content)
                                        "instruction read failed"
                                        "the actual failure is retained"

                                    return
                                        Expect.isEmpty
                                            (store.PendingInputs good.session |> ok)
                                            "other Session remains usable"
                                })

                    } ] ]
