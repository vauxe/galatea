module Galatea.Runtime.RetentionTests

open System
open System.IO
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.Core
open Galatea.Runtime
open Galatea.RuntimeFixture

let private withRetentionSync run =
    withStoreSync (fun store root ->
        let b = binding root [ "work" ]
        run root store b (admitContent store b "main"))

let private retentionTest name run =
    storeTest name (fun store root ->
        let b = binding root [ "work" ]
        run root store b (admitContent store b "main"))

let private retentionCase name run =
    testCase name (fun () -> withRetentionSync run)

let private reply items = billedResponse 10L 10L items

let private turn (store: Store) session tools items =
    let call, observation =
        store.BeginModelStep(sessionRequest store session tools, Instant 1L) |> ok

    let _, children, _ =
        store.CommitTurn(limits, observation.id, reply items, allowExec, Instant 2L)
        |> ok

    call, children

let private compactAt threshold (store: Store) session =
    let req = sessionRequest store session []

    let compact =
        store.CompactionRequest(req, req.conversation.Length - req.inputs.Length, 128000L, threshold, limits)
        |> ok
        |> Option.get

    let _, observation = store.BeginCompaction(compact, Instant 3L) |> ok

    store.CompleteCompaction(
        limits,
        observation.id,
        CallOutcome.Returned(reply [ ModelItem.Text(body "Current task facts.") ]),
        Instant 4L
    )
    |> ok
    |> ignore

let private compact = compactAt 96_000L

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

let private execSql (store: Store) sql =
    store.Transact(fun tx -> StoreRecords.execute tx sql []) |> ok |> ignore

let private countRows (store: Store) sql =
    store.WithConnection(fun connection ->
        use command = connection.CreateCommand()
        command.CommandText <- sql
        command.ExecuteScalar() |> unbox<int64>)

let private executionWithHistory historyBytes store clock notify =
    Execution(
        store,
        { execSettings [] (modelTurn (fun _ _ _ -> failwith "unexpected")) with
            model = fun _ -> failwith "Paused and ended Sessions must not call a model."
            notify = notify
            clock = clock
            operationTimeout = TimeSpan.FromSeconds 1.
            inlineResultBytes = 1024L },
        ?historyBytes = historyBytes
    )

let private execution = executionWithHistory (Some 0L)

let private drainUntil (exec: Execution) remaining check =
    task {
        use stop = new CancellationTokenSource(TimeSpan.FromSeconds 10.)
        let running = exec.Run stop.Token

        do!
            Galatea.TestSupport.withAsyncCleanup
                (fun () ->
                    task {
                        while remaining () > 0L && not running.IsCompleted && not stop.IsCancellationRequested do
                            do! Task.Delay 10

                        check running
                    })
                (fun () ->
                    task {
                        stop.Cancel()
                        return! running
                    })
    }

let private contentWithRef reference repeat fill =
    AgentContent.tryCreate
        limits
        [ ContentPart.Reference reference
          ContentPart.Text(exact (String.replicate repeat fill)) ]
    |> ok

let tests =
    testList
        "retention"
        [ testList
              "integration"
              [ retentionTest
                    "running scheduler drains multiple cleanup batches and preserves unadmitted captures"
                    (fun _ store _ admit ->
                        task {
                            store.Configure
                                { ExecutionLimits.defaults with
                                    maxPendingInputs = 512 }

                            let first = admit "first" (body "old history")

                            for index in 1..300 do
                                admit (string index) (body "old history") |> ignore

                            controlAt store first.session "close" (Instant 0L) SessionControl.Close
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
                                countRows store "SELECT COUNT(*) FROM entries WHERE payload IS NOT NULL;"

                            let exec = execution store (fun () -> Instant 0L) ignore

                            do!
                                drainUntil exec remaining (fun running ->
                                    Expect.equal
                                        (remaining ())
                                        0L
                                        "all eligible batches finish without another input or restart"

                                    Expect.isFalse running.IsCompleted "idle scheduler stays available"

                                    Expect.equal
                                        (store.ReadContent(capture, 0L, 1024, 1024) |> ok |> Utf8.decode)
                                        "unsent attachment"
                                        "online cleanup does not collect unadmitted captures")
                        })
                retentionTest "scheduler collects multiple content batches without a history budget" (fun _ store _ _ ->
                    task {
                        for index in 1..260 do
                            store.RetainContent(1024L, "text/plain", None, Utf8.encode (string index))
                            |> ok
                            |> ignore

                        let remaining () =
                            countRows store "SELECT COUNT(*) FROM content_objects WHERE available = 1;"

                        let exec = executionWithHistory None store (fun () -> Instant 0L) ignore

                        do!
                            drainUntil exec remaining (fun running ->
                                Expect.equal
                                    (remaining ())
                                    0L
                                    "all orphan batches collected without a restart or history budget"

                                Expect.isFalse running.IsCompleted "maintenance keeps the scheduler available")
                    })
                retentionTest
                    "protected history reports changed budgets and recovery after the retry interval"
                    (fun _ store _ admit ->
                        task {
                            let first = admit "first" (body "protected input")

                            controlAt store first.session "pause" (Instant 0L) SessionControl.Pause
                            |> ignore

                            let mutable current = Instant 0L
                            let reports = ResizeArray<RetentionReport option>()

                            let exec =
                                execution store (fun () -> current) (function
                                    | RuntimeEvent.HistoryLimit report -> reports.Add report
                                    | _ -> ())

                            let step () =
                                task {
                                    let! _ = exec.Step(first.session, CancellationToken.None)
                                    ()
                                }

                            do! step ()
                            Expect.equal reports.Count 1 "protected bytes are reported"
                            Expect.isFalse reports[0].Value.budgetMet "warning retains measured budget state"
                            Expect.equal exec.HistoryLimit reports[0] "late clients can read the current warning"

                            current <- Instant 60_000L
                            do! step ()
                            Expect.equal reports.Count 1 "unchanged pressure does not repeat warnings"
                            admit "another" (body "additional protected history") |> ignore
                            current <- Instant 120_000L
                            do! step ()
                            Expect.equal reports.Count 2 "changed protected bytes update the current condition"

                            Expect.isGreaterThan
                                reports[1].Value.retainedBytes
                                reports[0].Value.retainedBytes
                                "updated byte count"

                            controlAt store first.session "close" current SessionControl.Close |> ignore
                            current <- Instant 180_000L
                            do! step ()

                            Expect.isFalse
                                (retainedInput store first.session (EntryId.toText first.entry)).available
                                "later cleanup notices newly eligible history"

                            Expect.isNone exec.HistoryLimit "meeting the budget clears the current warning"
                            Expect.equal reports.Count 3 "recovery is published to existing clients"
                            Expect.isNone reports[2] "the recovery event clears the condition"
                            current <- Instant 240_000L
                            do! step ()
                            Expect.equal reports.Count 3 "unchanged recovery does not repeat events"
                        })
                testCase "cleanup bounds request metadata removal without shared context owners" (fun () ->
                    for shared in [ false; true ] do
                        withRetentionSync (fun _ store b _ ->
                            let saved =
                                [ for index in 1..3 ->
                                      let receipt = admitContent store b (string index) (string index) (body "work")
                                      let prefix = if shared && index = 2 then "1" else string index

                                      let requested =
                                          sessionRequest store receipt.session []
                                          |> withFacts (fun f ->
                                              { f with
                                                  prefix = body (String.replicate 60000 prefix)
                                                  prefixDigest = prefix })

                                      let _, obs = store.BeginModelStep(requested, Instant 1L) |> ok

                                      let completed, _, _ =
                                          store.CommitTurn(limits, obs.id, reply [], noTools, Instant 2L) |> ok

                                      controlAt
                                          store
                                          receipt.session
                                          ("end-" + string index)
                                          (Instant 3L)
                                          SessionControl.Close
                                      |> ignore

                                      receipt, completed ]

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
                                "the report matches retained payload bytes"))
                retentionCase "dispatch refuses a request that silently drops retained context" (fun _ store _ admit ->
                    let first = admit "first" (body "first message")

                    let _, started =
                        store.BeginModelStep(sessionRequest store first.session [], Instant 1L) |> ok

                    store.CommitTurn(limits, started.id, reply [], noTools, Instant 2L)
                    |> ok
                    |> ignore

                    let next = admit "second" (body "second message")
                    let complete = sessionRequest store first.session []

                    let incomplete =
                        { complete with
                            conversation = complete.conversation.Tail }

                    Expect.isError
                        (store.BeginModelStep(incomplete, Instant 3L))
                        "current history cannot be silently dropped"

                    Expect.equal
                        (store.PendingInputs first.session |> ok |> List.map _.id)
                        [ next.entry ]
                        "new input preserved"

                    store.BeginModelStep(complete, Instant 3L) |> ok |> ignore)
                retentionCase "context append and response commit roll back together" (fun _ store _ admit ->
                    let receipt = admit "first" (body "message")

                    let _, obs =
                        store.BeginModelStep(sessionRequest store receipt.session [], Instant 1L) |> ok

                    execSql
                        store
                        "CREATE TEMP TRIGGER refuse_context BEFORE INSERT ON session_context WHEN NEW.observation_id IS NOT NULL BEGIN SELECT RAISE(ABORT, 'context append failed'); END;"

                    let complete () =
                        store.CommitTurn(limits, obs.id, reply [ ModelItem.Text(body "reply") ], noTools, Instant 2L)

                    Expect.throwsT<StoreFailure> (fun () -> complete () |> ignore) "context failure aborts transaction"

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

                    execSql store "DROP TRIGGER refuse_context;"
                    complete () |> ok |> ignore

                    Expect.equal
                        (store.Conversation(receipt.session, limits) |> ok |> fst |> List.length)
                        2
                        "one exchange appended")
                retentionCase
                    "unavailable context sources fail explicitly without hiding request history"
                    (fun _ store _ admit ->
                        let receipt = admit "first" (body "message")

                        let _, obs =
                            store.BeginModelStep(sessionRequest store receipt.session [], Instant 1L) |> ok

                        store.CommitTurn(limits, obs.id, reply [], noTools, Instant 2L) |> ok |> ignore
                        execSql store "UPDATE entries SET payload = NULL;"

                        Expect.isError
                            (store.Conversation(receipt.session, limits))
                            "missing context is not silently dropped"

                        Expect.equal
                            (store.Observations() |> ok |> List.length)
                            1
                            "request diagnostics remain inspectable")
                retentionCase
                    "request metadata and context references survive reopen, search and retention"
                    (fun root store _ admit ->
                        let mutable saved = None
                        let mutable logicalBytes = 0L

                        for index in 1..20 do
                            let receipt = admit (string index) (body (String.replicate 1000 "x"))

                            let requested =
                                sessionRequest store receipt.session []
                                |> withFacts (fun f ->
                                    { f with
                                        prefix = body "searchable shared instructions" })

                            let _, obs = store.BeginModelStep(requested, Instant 1L) |> ok

                            let completed, _, _ =
                                store.CommitTurn(limits, obs.id, reply [], noTools, Instant 2L) |> ok

                            logicalBytes <- logicalBytes + (Serialization.encode requested).LongLength
                            saved <- Some(receipt.session, completed)

                        let session, expected = saved.Value
                        let retained = store.CleanHistory(Int64.MaxValue, 1024) |> ok

                        Expect.isLessThan
                            retained.retainedBytes
                            (logicalBytes / 2L)
                            "references use less space than snapshots"

                        (store :> IDisposable).Dispose()
                        use reopened = Store.openDirectory root |> ok

                        Expect.equal
                            (reopened.Observations() |> ok |> List.last)
                            expected
                            "request fields survive restart"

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

                        match
                            (reopened.ConversationRecord(CallId.toText expected.id, session = session)
                             |> ok
                             |> Option.get)
                                .payload
                        with
                        | ConversationPayload.CallObservation actual ->
                            Expect.equal
                                (Serialization.encode actual)
                                (Serialization.encode expected)
                                "full logical record returned"
                        | _ -> failtest "Expected a retained CallObservation."

                        controlAt reopened session "end" (Instant 3L) SessionControl.Close |> ignore

                        Expect.equal
                            (reopened.CleanHistory(0L, 1024) |> ok).retainedBytes
                            0L
                            "closed history payloads released"

                        let nodes =
                            reopened.Transact(fun tx ->
                                StoreRecords.scalar
                                    tx
                                    "SELECT (SELECT COUNT(*) FROM session_context) + (SELECT COUNT(*) FROM context_envelopes);"
                                    []
                                |> unbox<int64>)
                            |> ok

                        Expect.equal nodes 0L "closed context references are released"

                        Expect.isEmpty
                            (reopened.ConversationPage(session, Some "shared instructions", None, None, None, 1)
                             |> ok)
                                .entries
                            "removed context cannot match a history search"

                        let metadata =
                            reopened.ConversationRecord(CallId.toText expected.id, session = session)
                            |> ok
                            |> Option.get

                        Expect.equal
                            metadata.payload
                            ConversationPayload.Unavailable
                            "identity retained with unavailable detail")
                testCase "ended Sessions release history without requiring compaction" (fun () ->
                    for hasSummary in [ false; true ] do
                        withRetentionSync (fun _ store _ admit ->
                            let bytes = Utf8.encode "finished task artifact"
                            let reference = store.RetainContent(4096L, "text/plain", None, bytes) |> ok
                            let first = admit "first" (contentWithRef reference 4000 "history")
                            turn store first.session [] [] |> ignore

                            if hasSummary then
                                compact store first.session

                            let tail = admit "tail" (body "Finished task details.")
                            turn store first.session [] [] |> ignore
                            store.CleanHistory(0L, 1024) |> ok |> ignore

                            Expect.isTrue
                                (retainedInput store first.session (EntryId.toText tail.entry)).available
                                "open context stays protected"

                            controlAt store first.session "close" (Instant 5L) SessionControl.Close
                            |> ignore

                            Expect.isTrue
                                (store.CleanHistory(0L, 1024) |> ok).budgetMet
                                "ended history has no permanently protected context"

                            Expect.isFalse
                                (retainedInput store first.session (EntryId.toText tail.entry)).available
                                "the final tail is eligible"

                            Expect.isError
                                (store.ReadContent(reference, 0L, bytes.Length, 4096))
                                "finished artifacts lose their last reference"

                            Expect.equal (store.CleanHistory(0L, 1024) |> ok).removedRecords 0 "cleanup is repeatable"))
                retentionCase
                    "ending a Session preserves unresolved work and its original input"
                    (fun _ store _ admit ->
                        let first = admit "first" (body "Evidence needed to resolve the external action.")

                        let parent, calls =
                            turn store first.session [ declaration "work" ] [ toolCallArgs "unknown" "work" "{}" ]

                        let _, obs = store.StartTool(calls.Head.id, Instant 3L) |> ok

                        store.CompleteTool(
                            limits,
                            obs.id,
                            CallOutcome.Indeterminate(Problem.create (body "Unknown effect.")),
                            Instant 4L
                        )
                        |> ok
                        |> ignore

                        controlAt store first.session "close" (Instant 5L) SessionControl.Close
                        |> ignore

                        store.CleanHistory(0L, 1024) |> ok |> ignore

                        Expect.isTrue
                            (retainedInput store first.session (EntryId.toText first.entry)).available
                            "authorizing input protected"

                        Expect.equal (store.Call parent.id |> ok) parent "model ancestry remains recoverable"

                        Expect.equal
                            (store.Call calls.Head.id |> ok)
                            calls.Head
                            "the blocked action remains recoverable")
                retentionCase
                    "bounded cleanup removes old detail but preserves receipts outcomes and current context"
                    (fun root store _ admit ->
                        let bytes = Utf8.encode "obsolete exact content"
                        let reference = store.RetainContent(4096L, "text/plain", None, bytes) |> ok
                        let original = contentWithRef reference 4000 "old"
                        let first = admit "first" original
                        turn store first.session [] [] |> ignore

                        for n in 1..3 do
                            admit (string n) (body (String.replicate 4000 "history")) |> ignore
                            turn store first.session [] [] |> ignore

                        compact store first.session
                        admit "after-summary" (body (String.replicate 4000 "new work")) |> ignore
                        turn store first.session [] [] |> ignore
                        compact store first.session
                        let context = store.Conversation(first.session, limits) |> ok

                        Expect.equal
                            (store.CleanHistory(0L, 1) |> ok).removedRecords
                            1
                            "pass respects its mutation bound"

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
                retentionCase
                    "cancelled running tool protects its Call ancestry until its outcome is known"
                    (fun _ store _ admit ->
                        let first = admit "first" (body (String.replicate 4000 "original"))

                        let parent, children =
                            turn store first.session [ declaration "work" ] [ toolCallArgs "slow" "work" "{}" ]

                        store.StartTool(children.Head.id, Instant 3L) |> ok |> ignore

                        controlAt store first.session "cancel" (Instant 4L) SessionControl.Cancel
                        |> ignore

                        let second = admit "second" (body (String.replicate 4000 "other"))
                        turn store first.session [] [] |> ignore
                        admit "third" (body (String.replicate 4000 "recent")) |> ignore
                        turn store first.session [] [] |> ignore
                        compactAt 32_000L store first.session
                        store.CleanHistory(0L, 1024) |> ok |> ignore

                        Expect.isTrue
                            (retainedInput store first.session (EntryId.toText first.entry)).available
                            "original input protected"

                        Expect.equal (store.Call parent.id |> ok) parent "parent Call stays recoverable"
                        Expect.equal (store.Call children.Head.id |> ok) children.Head "pending tool stays recoverable"

                        Expect.isFalse
                            (retainedInput store first.session (EntryId.toText second.entry)).available
                            "unrelated old detail cleaned")
                retentionCase
                    "failed database cleanup cannot delete content whose record rolls back"
                    (fun _ store _ admit ->
                        let bytes = Utf8.encode "must survive rollback"
                        let reference = store.RetainContent(4096L, "text/plain", None, bytes) |> ok
                        let first = admit "first" (contentWithRef reference 4000 "old")
                        turn store first.session [] [] |> ignore
                        compact store first.session

                        execSql
                            store
                            "CREATE TRIGGER refuse_cleanup BEFORE UPDATE OF payload ON entries WHEN NEW.payload IS NULL BEGIN SELECT RAISE(ABORT, 'injected cleanup failure'); END;"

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
