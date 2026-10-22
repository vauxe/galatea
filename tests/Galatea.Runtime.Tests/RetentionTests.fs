module Galatea.Runtime.RetentionTests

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

    let _, children, _ =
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

let private execution store clock notify =
    Execution(
        store,
        { context = ContextPolicy.defaults
          contentLimits = limits
          model = fun _ -> failwith "Paused and ended Sessions must not call a model."
          compactionModel = None
          tools = []
          toolPublication = ToolPublicationPolicy.empty
          prefix = fun _ -> body "instructions"
          presentation = fun _ -> None
          reply = fun _ _ _ _ -> Task.FromResult(CallOutcome.Returned None)
          notify = notify
          clock = clock
          attemptTimeout = TimeSpan.FromSeconds 1.
          inlineResultBytes = 1024L
          resultWindow = TimeSpan.Zero
          limits = ExecutionLimits.defaults },
        historyBytes = 0L
    )

let tests =
    testList
        "retention"
        [ testList
              "integration"
              [ testCase "running scheduler drains multiple cleanup batches and preserves unadmitted captures"
                <| fun () ->
                    temporary (fun _ store _ admit ->
                        store.Configure
                            { ExecutionLimits.defaults with
                                maxPendingInputs = 512 }

                        let first = admit "first" (body "old history")

                        for index in 1..300 do
                            admit (string index) (body "old history") |> ignore

                        store.ApplyControl(limits, first.session, "close", source, SessionControl.Close, Instant 0L)
                        |> ok
                        |> ignore

                        let capture =
                            store.RetainContent(1024L, "text/plain", None, Utf8.encode "unsent attachment")
                            |> ok

                        let remaining () =
                            store.WithConnection(fun connection ->
                                use command = connection.CreateCommand()
                                command.CommandText <- "SELECT COUNT(*) FROM inputs WHERE payload IS NOT NULL;"
                                command.ExecuteScalar() |> unbox<int64>)

                        use stop = new CancellationTokenSource(TimeSpan.FromSeconds 10.)
                        let execution = execution store (fun () -> Instant 0L) ignore
                        let running = execution.Run stop.Token

                        try
                            while remaining () > 0L && not running.IsCompleted && not stop.IsCancellationRequested do
                                Thread.Sleep 10

                            Expect.equal
                                (remaining ())
                                0L
                                "all eligible batches finish without another input or restart"

                            Expect.isFalse running.IsCompleted "idle scheduler stays available"

                            Expect.equal
                                (store.ReadContent(capture, 0L, 1024, 1024) |> ok |> Utf8.decode)
                                "unsent attachment"
                                "online cleanup does not collect unadmitted captures"
                        finally
                            stop.Cancel()
                            running.GetAwaiter().GetResult())
                testCase "protected history reports changed budgets and recovery after the retry interval"
                <| fun () ->
                    temporary (fun _ store _ admit ->
                        let first = admit "first" (body "protected input")

                        store.ApplyControl(limits, first.session, "pause", source, SessionControl.Pause, Instant 0L)
                        |> ok
                        |> ignore

                        let mutable now = Instant 0L
                        let reports = ResizeArray<RetentionReport option>()

                        let execution =
                            execution store (fun () -> now) (function
                                | RuntimeEvent.HistoryLimit report -> reports.Add report
                                | _ -> ())

                        let step () =
                            execution.Step(first.session, CancellationToken.None).GetAwaiter().GetResult()
                            |> ignore

                        step ()
                        Expect.equal reports.Count 1 "protected bytes are reported"
                        Expect.isFalse reports[0].Value.budgetMet "warning retains measured budget state"

                        Expect.equal execution.HistoryLimit reports[0] "late clients can read the current warning"

                        now <- Instant 60_000L
                        step ()
                        Expect.equal reports.Count 1 "unchanged pressure does not repeat warnings"

                        admit "another" (body "additional protected history") |> ignore
                        now <- Instant 120_000L
                        step ()
                        Expect.equal reports.Count 2 "changed protected bytes update the current condition"

                        Expect.isGreaterThan
                            reports[1].Value.retainedBytes
                            reports[0].Value.retainedBytes
                            "the updated condition carries the current byte count"

                        store.ApplyControl(limits, first.session, "close", source, SessionControl.Close, now)
                        |> ok
                        |> ignore

                        now <- Instant 180_000L
                        step ()
                        let retained = recall store first.session (InputId.toText first.input)
                        Expect.isFalse retained.available "later cleanup notices newly eligible history"
                        Expect.isNone execution.HistoryLimit "meeting the budget clears the current warning"
                        Expect.equal reports.Count 3 "recovery is published to existing clients"
                        Expect.isNone reports[2] "the recovery event clears the condition"

                        now <- Instant 240_000L
                        step ()
                        Expect.equal reports.Count 3 "unchanged recovery does not repeat events")
                testCase "cleanup stops after freeing the last owner of shared context"
                <| fun () ->
                    for shared in [ false; true ] do
                        temporary (fun _ store binding _ ->
                            let saved =
                                [ for index in 1..3 do
                                      let receipt =
                                          store.AdmitMessage(
                                              limits,
                                              { requestId = string index
                                                selector = string index
                                                source = source
                                                binding = binding
                                                requestedWorkdir = None
                                                content = body "work" }
                                          )
                                          |> ok

                                      let prefix = if shared && index = 2 then "1" else string index

                                      let requested =
                                          { request store binding receipt.session [] with
                                              prefix = body (String.replicate 60000 prefix)
                                              prefixDigest = prefix }

                                      let _, attempt = store.ClaimTurn(requested, "model", Instant 1L) |> ok

                                      let completed, _, _ =
                                          store.CommitTurn(
                                              limits,
                                              attempt.id,
                                              response [],
                                              (fun _ _ -> Error "No tools"),
                                              Instant 2L
                                          )
                                          |> ok

                                      store.ApplyControl(
                                          limits,
                                          receipt.session,
                                          "end-" + string index,
                                          source,
                                          SessionControl.Close,
                                          Instant 3L
                                      )
                                      |> ok
                                      |> ignore

                                      yield receipt, completed ]

                            let initial = store.CleanHistory(Int64.MaxValue, 1024) |> ok
                            let budget = initial.retainedBytes - 30000L
                            let bounded = store.CleanHistory(budget, 2) |> ok
                            Expect.equal bounded.removedRecords 2 "the mutation bound still applies"
                            Expect.isFalse bounded.budgetMet "the first two payloads cannot release request context"

                            let cleaned = store.CleanHistory(budget, 1024) |> ok
                            Expect.isTrue cleaned.budgetMet "unowned context counts toward released bytes"
                            let remaining = if shared then List.skip 2 saved else List.tail saved

                            Expect.equal
                                (store.Attempts() |> ok)
                                (remaining |> List.map snd)
                                "newer exact requests survive"

                            for receipt, _ in remaining do
                                Expect.isTrue
                                    (recall store receipt.session (InputId.toText receipt.input)).available
                                    "newer input payloads survive"

                            let measured = store.CleanHistory(Int64.MaxValue, 1024) |> ok

                            Expect.equal
                                cleaned.retainedBytes
                                measured.retainedBytes
                                "the report includes shared storage exactly once")
                testCase "shared request reconstruction refuses corrupt or missing context"
                <| fun () ->
                    for sql in
                        [ "UPDATE request_context SET payload = CAST('null' AS BLOB);"
                          "UPDATE attempts SET payload = CAST(json_set(CAST(payload AS TEXT), '$.request.prefix', 'missing') AS BLOB);" ] do
                        temporary (fun _ store binding admit ->
                            let receipt = admit "first" (body "message")

                            store.ClaimTurn(request store binding receipt.session [], "model", Instant 1L)
                            |> ok
                            |> ignore

                            store.Transact(fun transaction -> StoreRecords.execute transaction sql [])
                            |> ok
                            |> ignore

                            Expect.throwsT<StoreFailure>
                                (fun () -> store.Attempts() |> ignore)
                                "invalid context cannot become a reconstructed model request")
                testCase "shared request context survives reopen, search and retention"
                <| fun () ->
                    temporary (fun root store binding admit ->
                        let mutable saved = None
                        let mutable logicalBytes = 0L

                        for index in 1..20 do
                            let receipt = admit (string index) (body (String.replicate 1000 "x"))

                            let requested =
                                { request store binding receipt.session [] with
                                    prefix = body "searchable shared instructions" }

                            let _, attempt = store.ClaimTurn(requested, "model", Instant 1L) |> ok

                            let completed, _, _ =
                                store.CommitTurn(
                                    limits,
                                    attempt.id,
                                    response [],
                                    (fun _ _ -> Error "No tools"),
                                    Instant 2L
                                )
                                |> ok

                            logicalBytes <- logicalBytes + (Serialization.encode completed).LongLength
                            saved <- Some(receipt.session, completed)

                        let session, expected = saved.Value
                        let retained = store.CleanHistory(Int64.MaxValue, 1024) |> ok
                        Expect.isLessThan retained.retainedBytes (logicalBytes / 2L) "unchanged history shares storage"
                        (store :> IDisposable).Dispose()
                        use reopened = Store.openDirectory root |> ok
                        let actual = reopened.Attempts() |> ok |> List.last
                        Expect.equal actual expected "every request field and outcome survives restart"

                        let search =
                            reopened.ConversationPage(
                                session,
                                Some "searchable shared instructions",
                                None,
                                None,
                                None,
                                3
                            )
                            |> ok

                        Expect.equal search.entries.Length 3 "search traverses shared context"
                        Expect.isSome search.continuation "search retains pagination"

                        let filter =
                            { scope = "history"
                              query = Some "shared instructions"
                              kind = Some "attempt"
                              principal = None
                              identity = Some(AttemptId.toText expected.id)
                              fromTime = None
                              untilTime = None }

                        let recalled = reopened.Recall(session, filter, None, 1, 13L, 100) |> ok

                        Expect.equal
                            recalled.entries.Head.bytes
                            (Serialization.encode expected).[13..112]
                            "recall offsets address the full logical record"

                        reopened.ApplyControl(limits, session, "end", source, SessionControl.Close, Instant 3L)
                        |> ok
                        |> ignore

                        let cleaned = reopened.CleanHistory(0L, 1024) |> ok
                        Expect.equal cleaned.retainedBytes 0L "retention releases shared context after its final owner"

                        let nodes =
                            reopened.Transact(fun tx ->
                                StoreRecords.scalar tx "SELECT COUNT(*) FROM request_context;" []
                                |> unbox<int64>)
                            |> ok

                        Expect.equal nodes 0L "shared storage has no orphaned nodes"

                        let absent =
                            reopened.Recall(
                                session,
                                { filter with
                                    query = Some "shared instructions" },
                                None,
                                1,
                                0L,
                                100
                            )
                            |> ok

                        Expect.isEmpty absent.entries "removed context cannot match a retained-metadata search"

                        let metadata =
                            reopened.Recall(session, { filter with query = Some "Execute" }, None, 1, 0L, 100)
                            |> ok

                        Expect.isFalse
                            metadata.entries.Head.available
                            "metadata remains searchable after context removal")
                testCase "ended Sessions release history without requiring compaction"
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

                        Expect.throwsT<StoreFailure>
                            (fun () -> store.CleanHistory(0L, 1024) |> ignore)
                            "storage failure is reported"

                        Expect.isTrue
                            (recall store first.session (InputId.toText first.input)).available
                            "payload deletion rolled back"

                        Expect.equal
                            (store.ReadContent(reference, 0L, bytes.Length, 4096) |> ok)
                            bytes
                            "file deletion occurs only after commit") ] ]
