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

let private source = InputSource.User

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
              tools = set [ "work" ] }

        let admit id content =
            store.AdmitMessage(
                limits,
                { requestId = id
                  selector = "main"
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
      imageDetailPolicy = ImageDetailPolicy.PerImage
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
    let call, observation =
        store.BeginModelStep(request store binding session tools, Instant 1L) |> ok

    let _, children, _ =
        store.CommitTurn(
            limits,
            observation.id,
            response items,
            (fun _ _ -> Ok(CallResources.execution None)),
            Instant 2L
        )
        |> ok

    call, children

let private compactAt threshold (store: Store) binding session =
    let request = request store binding session []

    let compact =
        store.CompactionRequest(
            request,
            request.conversation.Length - request.inputs.Length,
            128000L,
            threshold,
            limits
        )
        |> ok
        |> Option.get

    let _, observation = store.BeginCompaction(compact, Instant 3L) |> ok

    store.CompleteCompaction(
        limits,
        observation.id,
        CallOutcome.Returned(response [ ModelItem.Text(body "Current task facts.") ]),
        Instant 4L
    )
    |> ok
    |> ignore

let private compact store binding session = compactAt 96_000L store binding session

// Inspect retained storage facts without depending on a model-facing search tool.
let private retainedInput (store: Store) session id =
    store.Transact(fun tx ->
        StoreRecords.query
            tx
            "SELECT payload IS NOT NULL, metadata FROM entries WHERE session_id = @session AND id = @id;"
            [ "@session", box (SessionId.toText session); "@id", box id ]
            (fun reader ->
                use document = System.Text.Json.JsonDocument.Parse(reader.GetFieldValue<byte[]> 1)
                let metadata = document.RootElement.Clone()

                {| available = reader.GetBoolean 0
                   source = metadata.GetProperty("source").GetString()
                   byteLength = metadata.GetProperty("byteLength").GetInt64()
                   metadata = metadata |})
        |> List.exactlyOne)
    |> ok

let private executionWithHistory historyBytes store clock notify =
    Execution(
        store,
        { context = ContextPolicy.defaults
          contentLimits = limits
          model = fun _ -> failwith "Paused and ended Sessions must not call a model."

          tools = []
          prefix = fun _ -> body "instructions"

          notify = notify
          clock = clock
          operationTimeout = TimeSpan.FromSeconds 1.
          inlineResultBytes = 1024L

          limits = ExecutionLimits.defaults },
        ?historyBytes = historyBytes
    )

let private execution = executionWithHistory (Some 0L)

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

                        store.IssueCapture(
                            None,
                            store.Directory,
                            ContentDigest.toText (ExactContentRef.digest capture),
                            ExactContentRef.byteLength capture
                        )
                        |> ok
                        |> ignore

                        let remaining () =
                            store.WithConnection(fun connection ->
                                use command = connection.CreateCommand()
                                command.CommandText <- "SELECT COUNT(*) FROM entries WHERE payload IS NOT NULL;"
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
                testCase "scheduler collects multiple content batches without a history budget"
                <| fun () ->
                    temporary (fun _ store _ _ ->
                        for index in 1..260 do
                            store.RetainContent(1024L, "text/plain", None, Utf8.encode (string index))
                            |> ok
                            |> ignore

                        let remaining () =
                            store.WithConnection(fun connection ->
                                use command = connection.CreateCommand()
                                command.CommandText <- "SELECT COUNT(*) FROM content_objects WHERE available = 1;"
                                command.ExecuteScalar() |> unbox<int64>)

                        use stop = new CancellationTokenSource(TimeSpan.FromSeconds 10.)

                        let running =
                            (executionWithHistory None store (fun () -> Instant 0L) ignore).Run stop.Token

                        try
                            while remaining () > 0L && not running.IsCompleted && not stop.IsCancellationRequested do
                                Thread.Sleep 10

                            Expect.equal
                                (remaining ())
                                0L
                                "all orphan batches collected without a restart or history budget"

                            Expect.isFalse running.IsCompleted "maintenance keeps the scheduler available"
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
                        let retained = retainedInput store first.session (EntryId.toText first.entry)
                        Expect.isFalse retained.available "later cleanup notices newly eligible history"
                        Expect.isNone execution.HistoryLimit "meeting the budget clears the current warning"
                        Expect.equal reports.Count 3 "recovery is published to existing clients"
                        Expect.isNone reports[2] "the recovery event clears the condition"

                        now <- Instant 240_000L
                        step ()
                        Expect.equal reports.Count 3 "unchanged recovery does not repeat events")
                testCase "cleanup bounds request metadata removal without shared context owners"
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

                                      let _, observation = store.BeginModelStep(requested, Instant 1L) |> ok

                                      let completed, _, _ =
                                          store.CommitTurn(
                                              limits,
                                              observation.id,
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

                            Expect.isFalse
                                bounded.budgetMet
                                "the first two records do not include the large request metadata"

                            let cleaned = store.CleanHistory(budget, 1024) |> ok
                            Expect.isTrue cleaned.budgetMet "removing the large request metadata meets the budget"
                            let remaining = List.tail saved

                            Expect.equal
                                (store.Observations() |> ok)
                                (remaining |> List.map snd)
                                "newer request metadata survives"

                            for receipt, _ in remaining do
                                Expect.isTrue
                                    (retainedInput store receipt.session (EntryId.toText receipt.entry)).available
                                    "newer input payloads survive"

                            let measured = store.CleanHistory(Int64.MaxValue, 1024) |> ok

                            Expect.equal
                                cleaned.retainedBytes
                                measured.retainedBytes
                                "the report matches retained payload bytes")
                testCase "dispatch refuses a request that silently drops retained context"
                <| fun () ->
                    temporary (fun _ store binding admit ->
                        let first = admit "first" (body "first message")

                        let _, started =
                            store.BeginModelStep(request store binding first.session [], Instant 1L) |> ok

                        store.CommitTurn(limits, started.id, response [], (fun _ _ -> Error "No tools"), Instant 2L)
                        |> ok
                        |> ignore

                        let next = admit "second" (body "second message")
                        let complete = request store binding first.session []

                        let incomplete =
                            { complete with
                                conversation = complete.conversation |> List.tail }

                        Expect.isError
                            (store.BeginModelStep(incomplete, Instant 3L))
                            "current history cannot be silently dropped"

                        Expect.equal
                            (store.PendingInputs first.session |> ok |> List.map _.id)
                            [ next.entry ]
                            "failed admission preserves new input"

                        store.BeginModelStep(complete, Instant 3L) |> ok |> ignore)
                testCase "context append and response commit roll back together"
                <| fun () ->
                    temporary (fun _ store binding admit ->
                        let receipt = admit "first" (body "message")

                        let _, observation =
                            store.BeginModelStep(request store binding receipt.session [], Instant 1L) |> ok

                        let change sql =
                            store.Transact(fun tx -> StoreRecords.execute tx sql []) |> ok |> ignore

                        change
                            "CREATE TEMP TRIGGER refuse_context BEFORE INSERT ON session_context WHEN NEW.observation_id IS NOT NULL BEGIN SELECT RAISE(ABORT, 'context append failed'); END;"

                        let complete () =
                            store.CommitTurn(
                                limits,
                                observation.id,
                                response [ ModelItem.Text(body "reply") ],
                                (fun _ _ -> Error "No tools"),
                                Instant 2L
                            )

                        Expect.throwsT<StoreFailure>
                            (fun () -> complete () |> ignore)
                            "context failure aborts the response transaction"

                        Expect.equal
                            (store.Conversation(receipt.session, limits) |> ok)
                            ([], [])
                            "partial input references roll back"

                        Expect.equal
                            (store.PendingInputs receipt.session |> ok |> List.map _.id)
                            [ receipt.entry ]
                            "input remains pending"

                        Expect.isNone
                            (store.Observations() |> ok |> List.exactlyOne).outcome
                            "no response was falsely committed"

                        change "DROP TRIGGER refuse_context;"
                        complete () |> ok |> ignore

                        Expect.equal
                            (store.Conversation(receipt.session, limits) |> ok |> fst |> List.length)
                            2
                            "retrying the same commit appends one exchange")
                testCase "unavailable context sources fail explicitly without hiding request history"
                <| fun () ->
                    temporary (fun _ store binding admit ->
                        let receipt = admit "first" (body "message")

                        let _, observation =
                            store.BeginModelStep(request store binding receipt.session [], Instant 1L) |> ok

                        store.CommitTurn(
                            limits,
                            observation.id,
                            response [],
                            (fun _ _ -> Error "No tools"),
                            Instant 2L
                        )
                        |> ok
                        |> ignore

                        store.Transact(fun transaction ->
                            StoreRecords.execute transaction "UPDATE entries SET payload = NULL;" [])
                        |> ok
                        |> ignore

                        Expect.isError
                            (store.Conversation(receipt.session, limits))
                            "missing context is not silently dropped"

                        Expect.equal
                            (store.Observations() |> ok |> List.length)
                            1
                            "request diagnostics remain inspectable")
                testCase "request metadata and context references survive reopen, search and retention"
                <| fun () ->
                    temporary (fun root store binding admit ->
                        let mutable saved = None
                        let mutable logicalBytes = 0L

                        for index in 1..20 do
                            let receipt = admit (string index) (body (String.replicate 1000 "x"))

                            let requested =
                                { request store binding receipt.session [] with
                                    prefix = body "searchable shared instructions" }

                            let _, observation = store.BeginModelStep(requested, Instant 1L) |> ok

                            let completed, _, _ =
                                store.CommitTurn(
                                    limits,
                                    observation.id,
                                    response [],
                                    (fun _ _ -> Error "No tools"),
                                    Instant 2L
                                )
                                |> ok

                            logicalBytes <- logicalBytes + (Serialization.encode requested).LongLength
                            saved <- Some(receipt.session, completed)

                        let session, expected = saved.Value
                        let retained = store.CleanHistory(Int64.MaxValue, 1024) |> ok

                        Expect.isLessThan
                            retained.retainedBytes
                            (logicalBytes / 2L)
                            "history references use less space than complete request snapshots"

                        (store :> IDisposable).Dispose()
                        use reopened = Store.openDirectory root |> ok
                        let actual = reopened.Observations() |> ok |> List.last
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

                        Expect.equal search.entries.Length 3 "search includes saved request metadata"
                        Expect.isSome search.continuation "search retains pagination"

                        let retained =
                            reopened.ConversationRecord(CallId.toText expected.id, session = session)
                            |> ok
                            |> Option.get

                        match retained.payload with
                        | ConversationPayload.CallObservation actual ->
                            Expect.equal
                                (Serialization.encode actual)
                                (Serialization.encode expected)
                                "history returns the full logical record"
                        | _ -> failtest "Expected a retained CallObservation."

                        reopened.ApplyControl(limits, session, "end", source, SessionControl.Close, Instant 3L)
                        |> ok
                        |> ignore

                        let cleaned = reopened.CleanHistory(0L, 1024) |> ok
                        Expect.equal cleaned.retainedBytes 0L "retention releases closed history payloads"

                        let nodes =
                            reopened.Transact(fun tx ->
                                StoreRecords.scalar
                                    tx
                                    "SELECT (SELECT COUNT(*) FROM session_context) + (SELECT COUNT(*) FROM context_envelopes);"
                                    []
                                |> unbox<int64>)
                            |> ok

                        Expect.equal nodes 0L "closed context references are released"

                        let absent =
                            reopened.ConversationPage(session, Some "shared instructions", None, None, None, 1)
                            |> ok

                        Expect.isEmpty absent.entries "removed context cannot match a history search"

                        let metadata =
                            reopened.ConversationRecord(CallId.toText expected.id, session = session)
                            |> ok
                            |> Option.get

                        Expect.equal
                            metadata.payload
                            ConversationPayload.Unavailable
                            "history retains the identity and reports unavailable detail")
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
                                (retainedInput store first.session (EntryId.toText tail.entry)).available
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
                                (retainedInput store first.session (EntryId.toText tail.entry)).available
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

                        let _, observation = store.StartTool(calls.Head.id, Instant 3L) |> ok

                        store.CompleteTool(
                            limits,
                            observation.id,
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
                            (retainedInput store first.session (EntryId.toText first.entry)).available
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
                        let old = retainedInput store first.session (EntryId.toText first.entry)
                        Expect.isFalse old.available "removed detail is explicitly unavailable"
                        Expect.equal old.source "user" "source survives cleanup"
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
                            (store.HasReturnedObservation firstCall.id |> ok)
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
                testCase "cancelled running tool protects its Call ancestry until its outcome is known"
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

                        store.StartTool(children.Head.id, Instant 3L) |> ok |> ignore

                        store.ApplyControl(limits, first.session, "cancel", source, SessionControl.Cancel, Instant 4L)
                        |> ok
                        |> ignore

                        let second = admit "second" (body (String.replicate 4000 "other"))
                        turn store binding first.session [] [] |> ignore
                        admit "third" (body (String.replicate 4000 "recent")) |> ignore
                        turn store binding first.session [] [] |> ignore
                        compactAt 32_000L store binding first.session
                        store.CleanHistory(0L, 1024) |> ok |> ignore

                        Expect.isTrue
                            (retainedInput store first.session (EntryId.toText first.entry)).available
                            "original input belongs to protected ancestry"

                        Expect.equal (store.Call parent.id |> ok) parent "parent Call stays recoverable"
                        Expect.equal (store.Call children.Head.id |> ok) children.Head "pending tool stays recoverable"

                        Expect.isFalse
                            (retainedInput store first.session (EntryId.toText second.entry)).available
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
                                "CREATE TRIGGER refuse_cleanup BEFORE UPDATE OF payload ON entries WHEN NEW.payload IS NULL BEGIN SELECT RAISE(ABORT, 'injected cleanup failure'); END;"

                            command.ExecuteNonQuery() |> ignore)
                        |> ok

                        Expect.throwsT<StoreFailure>
                            (fun () -> store.CleanHistory(0L, 1024) |> ignore)
                            "storage failure is reported"

                        Expect.isTrue
                            (retainedInput store first.session (EntryId.toText first.entry)).available
                            "payload deletion rolled back"

                        Expect.equal
                            (store.ReadContent(reference, 0L, bytes.Length, 4096) |> ok)
                            bytes
                            "file deletion occurs only after commit") ] ]
