module Galatea.Runtime.RetentionTests

open System
open System.IO
open Expecto
open Galatea.Core
open Galatea.Runtime

let private ok =
    function
    | Ok value -> value
    | Error error -> failtestf "%A" error

let private limits =
    { maxParts = 16
      maxInlineUtf8Bytes = 65536L
      maxReferencedBytes = 1048576L
      maxPreviewUtf8Bytes = 1024L }

let private body text = Content.text limits text |> ok

let private source =
    { principal = "owner"
      channel = "test"
      origin = InputOrigin.Principal }

let private temporary action =
    let root =
        Path.Combine(Path.GetTempPath(), "galatea-retention-" + Guid.NewGuid().ToString("N"))

    try
        use store = Store.openDirectory root |> ok

        let binding =
            { model = "test"
              dialect = "test"
              reasoningEffort = None
              workingDirectory = root
              tools = set [ "work" ]
              readScope = []
              writeScope = [] }

        let admit id content =
            store.AdmitMessage(
                limits,
                { requestId = id
                  selector = "main"
                  source = source
                  binding = binding
                  requestedWorkdir = None
                  content = content }
            )
            |> ok

        action root store binding admit
    finally
        if Directory.Exists root then
            Directory.Delete(root, true)

let private request (store: Store) binding session tools =
    let history, envelopes = store.Conversation(session, limits) |> ok
    let inputs = store.PendingInputs session |> ok

    { session = session
      purpose = ModelPurpose.Respond
      binding = binding
      prefix = body "instructions"
      prefixDigest = "prefix"
      tools = tools
      conversation = Transcript.appendInputs history inputs
      envelopes = envelopes
      inputs = inputs |> List.map _.id }

let private response items =
    { items = items
      envelope = None
      visibleReasoning = None
      stopReason = StopReason.Natural
      usage =
        { ModelUsage.unknown with
            inputTokens = Some 10L
            outputTokens = Some 10L } }

let private turn (store: Store) binding session tools items =
    let call, attempt =
        store.ClaimTurn(request store binding session tools, "model", Instant 1L) |> ok

    let _, children =
        store.CommitTurn(
            limits,
            attempt.id,
            response items,
            (fun _ _ -> Ok("tool", ReplayPolicy.AtMostOnce, None)),
            Instant 2L
        )
        |> ok

    call, children

let private compact (store: Store) binding session =
    let request = request store binding session []

    let compact =
        store.CompactionRequest(request, request.conversation.Length - request.inputs.Length, 128000L, 0, limits)
        |> ok
        |> Option.get

    let _, attempt = store.ClaimCompaction(compact, "model", Instant 3L) |> ok

    store.CompleteCompaction(
        limits,
        4096L,
        attempt.id,
        CallOutcome.Returned(response [ ModelItem.Text(body "Current task facts.") ]),
        Instant 4L
    )
    |> ok
    |> ignore

let private recall (store: Store) session id =
    store.Recall(
        session,
        { scope = "history"
          query = None
          kind = None
          principal = None
          identity = Some id
          fromTime = None
          untilTime = None },
        None,
        1,
        0L,
        16384
    )
    |> ok
    |> _.entries
    |> List.head

let tests =
    testList
        "retention"
        [ testList
              "integration"
              [ testCase "ended Sessions release history without requiring compaction"
                <| fun () ->
                    for hasSummary in [ false; true ] do
                        temporary (fun _ store binding admit ->
                            let bytes = Utf8.encode "finished task artifact"
                            let reference = store.RetainContent(4096L, "text/plain", None, bytes) |> ok

                            let content =
                                AgentContent.tryCreate
                                    limits
                                    [ ContentPart.Reference reference
                                      ContentPart.Text(
                                          ExactText.tryCreate 65536L (String.replicate 4000 "history") |> ok
                                      ) ]
                                |> ok

                            let first = admit "first" content
                            turn store binding first.session [] [] |> ignore

                            if hasSummary then
                                compact store binding first.session

                            let tail = admit "tail" (body "Finished task details.")
                            turn store binding first.session [] [] |> ignore
                            store.CleanHistory(0L, 1024) |> ok |> ignore

                            Expect.isTrue
                                (recall store first.session (InputId.toText tail.input)).available
                                "open context stays protected"

                            store.ApplyControl(
                                limits,
                                first.session,
                                "close",
                                source,
                                SessionControl.Close,
                                Instant 5L
                            )
                            |> ok
                            |> ignore

                            let report = store.CleanHistory(0L, 1024) |> ok
                            Expect.isTrue report.budgetMet "ended history has no permanently protected context"

                            Expect.isFalse
                                (recall store first.session (InputId.toText tail.input)).available
                                "the final tail is eligible"

                            Expect.isError
                                (store.ReadContent(reference, 0L, bytes.Length, 4096))
                                "finished artifacts lose their last reference"

                            Expect.equal (store.CleanHistory(0L, 1024) |> ok).removedRecords 0 "cleanup is repeatable")
                testCase "ending a Session preserves unresolved work and its original input"
                <| fun () ->
                    temporary (fun _ store binding admit ->
                        let first = admit "first" (body "Evidence needed to resolve the external action.")

                        let declaration =
                            { name = "work"
                              description = "work"
                              inputSchema = ExactText.tryCreate 4096L "{}" |> ok
                              contractKey = "work" }

                        let tool =
                            { providerCallId = "unknown"
                              name = "work"
                              arguments = ExactText.tryCreate 4096L "{}" |> ok }

                        let parent, calls =
                            turn store binding first.session [ declaration ] [ ModelItem.ToolCall tool ]

                        let _, attempt = store.ClaimCall(limits, calls.Head.id, Instant 3L) |> ok

                        store.CompleteCall(
                            limits,
                            attempt.id,
                            CallOutcome.Indeterminate(Problem.create (body "Unknown effect.")),
                            Instant 4L
                        )
                        |> ok
                        |> ignore

                        store.ApplyControl(limits, first.session, "close", source, SessionControl.Close, Instant 5L)
                        |> ok
                        |> ignore

                        store.CleanHistory(0L, 1024) |> ok |> ignore

                        Expect.isTrue
                            (recall store first.session (InputId.toText first.input)).available
                            "unresolved action protects its authorizing input"

                        Expect.equal (store.Call parent.id |> ok) parent "model ancestry remains recoverable"

                        Expect.equal
                            (store.Call calls.Head.id |> ok)
                            calls.Head
                            "the blocked action remains recoverable")
                testCase "bounded cleanup removes old detail but preserves receipts outcomes and current context"
                <| fun () ->
                    temporary (fun root store binding admit ->
                        let bytes = Utf8.encode "obsolete exact content"
                        let reference = store.RetainContent(4096L, "text/plain", None, bytes) |> ok

                        let original =
                            AgentContent.tryCreate
                                limits
                                [ ContentPart.Text(ExactText.tryCreate 65536L (String.replicate 4000 "old") |> ok)
                                  ContentPart.Reference reference ]
                            |> ok

                        let first = admit "first" original
                        let firstCall, _ = turn store binding first.session [] []

                        for n in 1..3 do
                            admit (string n) (body (String.replicate 4000 "history")) |> ignore
                            turn store binding first.session [] [] |> ignore

                        compact store binding first.session
                        // The latest compaction request is itself retained evidence.
                        // Advance the cut once more before expecting its old references
                        // to become unreferenced.
                        admit "after-summary" (body (String.replicate 4000 "new work")) |> ignore
                        turn store binding first.session [] [] |> ignore
                        compact store binding first.session
                        let context = store.Conversation(first.session, limits) |> ok
                        let firstPass = store.CleanHistory(0L, 1) |> ok
                        Expect.equal firstPass.removedRecords 1 "pass respects its mutation bound"
                        store.CleanHistory(0L, 1024) |> ok |> ignore
                        let old = recall store first.session (InputId.toText first.input)
                        Expect.isFalse old.available "removed detail is explicitly unavailable"
                        Expect.equal old.principal "owner" "source survives cleanup"
                        Expect.isGreaterThan old.byteLength 0L "original length survives"

                        Expect.equal
                            (old.metadata.GetProperty("digest").GetString()
                             |> Option.ofObj
                             |> Option.map _.Length)
                            (Some 64)
                            "original payload digest survives"

                        Expect.equal
                            (store.Conversation(first.session, limits) |> ok)
                            context
                            "current summary and tail stay intact"

                        Expect.isTrue
                            (store.HasReturnedAttempt firstCall.id |> ok)
                            "known success does not depend on retained text"

                        Expect.isTrue
                            (admit "first" original).duplicate
                            "receipt deduplication does not need old payload"

                        Expect.isError
                            (store.ReadContent(reference, 0L, bytes.Length, 4096))
                            "unreferenced exact bytes become unavailable"

                        Expect.isFalse
                            (File.Exists(
                                Path.Combine(root, "content", ExactContentRef.digest reference |> ContentDigest.toText)
                            ))
                            "unreferenced file is removed")
                testCase "unsettled tool work protects its Call ancestry and original input"
                <| fun () ->
                    temporary (fun _ store binding admit ->
                        let first = admit "first" (body (String.replicate 4000 "original"))

                        let declaration =
                            { name = "work"
                              description = "work"
                              inputSchema = ExactText.tryCreate 4096L "{}" |> ok
                              contractKey = "work" }

                        let tool =
                            { providerCallId = "slow"
                              name = "work"
                              arguments = ExactText.tryCreate 4096L "{}" |> ok }

                        let parent, children =
                            turn store binding first.session [ declaration ] [ ModelItem.ToolCall tool ]

                        store.PendingResults(limits, first.session, Instant Int64.MaxValue, TimeSpan.Zero)
                        |> ok
                        |> ignore

                        let second = admit "second" (body (String.replicate 4000 "other"))
                        turn store binding first.session [] [] |> ignore
                        admit "third" (body (String.replicate 4000 "recent")) |> ignore
                        turn store binding first.session [] [] |> ignore
                        compact store binding first.session
                        store.CleanHistory(0L, 1024) |> ok |> ignore

                        Expect.isTrue
                            (recall store first.session (InputId.toText first.input)).available
                            "original input belongs to protected ancestry"

                        Expect.equal (store.Call parent.id |> ok) parent "parent Call stays recoverable"
                        Expect.equal (store.Call children.Head.id |> ok) children.Head "pending tool stays recoverable"

                        Expect.isFalse
                            (recall store first.session (InputId.toText second.input)).available
                            "unrelated old detail is still cleaned")
                testCase "failed database cleanup cannot delete content whose record rolls back"
                <| fun () ->
                    temporary (fun _ store binding admit ->
                        let bytes = Utf8.encode "must survive rollback"
                        let reference = store.RetainContent(4096L, "text/plain", None, bytes) |> ok

                        let first =
                            admit
                                "first"
                                (AgentContent.tryCreate
                                    limits
                                    [ ContentPart.Reference reference
                                      ContentPart.Text(ExactText.tryCreate 65536L (String.replicate 4000 "old") |> ok) ]
                                 |> ok)

                        turn store binding first.session [] [] |> ignore
                        compact store binding first.session

                        store.Transact(fun transaction ->
                            use command = transaction.connection.CreateCommand()
                            command.Transaction <- transaction.transaction

                            command.CommandText <-
                                "CREATE TRIGGER refuse_cleanup BEFORE UPDATE OF payload ON inputs WHEN NEW.payload IS NULL BEGIN SELECT RAISE(ABORT, 'injected cleanup failure'); END;"

                            command.ExecuteNonQuery() |> ignore)
                        |> ok

                        Expect.isError (store.CleanHistory(0L, 1024)) "failed transaction is reported"

                        Expect.isTrue
                            (recall store first.session (InputId.toText first.input)).available
                            "payload deletion rolled back"

                        Expect.equal
                            (store.ReadContent(reference, 0L, bytes.Length, 4096) |> ok)
                            bytes
                            "file deletion occurs only after commit") ] ]
