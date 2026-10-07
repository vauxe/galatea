module Galatea.Runtime.RecallTests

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
    { maxParts = 8
      maxInlineUtf8Bytes = 65_536L
      maxReferencedBytes = 1_048_576L
      maxPreviewUtf8Bytes = 1024L }

let private filter =
    { scope = "history"
      query = None
      kind = None
      principal = None
      identity = None
      fromTime = None
      untilTime = None }

let private temporary action =
    let root =
        Path.Combine(Path.GetTempPath(), "galatea-recall-" + Guid.NewGuid().ToString("N"))

    try
        use store = Store.openDirectory root |> ok

        store.Configure
            { ExecutionLimits.defaults with
                maxPendingInputs = 512 }

        let admit selector id content =
            store.AdmitMessage(
                limits,
                { requestId = id
                  selector = selector
                  requestedWorkdir = None
                  source =
                    { principal = "owner"
                      channel = "test"
                      origin = InputOrigin.Principal }
                  binding =
                    { model = "test"
                      dialect = "test"
                      reasoningEffort = None
                      workingDirectory = root
                      tools = Set.empty
                      readScope = []
                      writeScope = [] }
                  content = content }
            )
            |> ok

        action store admit
    finally
        if Directory.Exists root then
            Directory.Delete(root, true)

let private body text = Content.text limits text |> ok

let tests =
    testList
        "recall"
        [ testList
              "integration"
              [ testCase "malformed cursors are rejected without poisoning the store"
                <| fun () ->
                    temporary (fun store admit ->
                        let receipt = admit "main" "1" (body "retained")

                        let cursors =
                            [ "not-base64!"
                              String.replicate 2049 "A"
                              for raw in [ "x"; "null"; "[]"; "{}"; "{\"filter\":42}" ] do
                                  Convert.ToBase64String(Utf8.encode raw) ]

                        for cursor in cursors do
                            Expect.isError
                                (store.Recall(receipt.session, filter, Some cursor, 1, 0L, 4096))
                                "recall rejects external cursor data"

                            Expect.isError
                                (store.ConversationPage(receipt.session, None, None, None, Some cursor, 1))
                                "conversation paging rejects external cursor data"

                            Expect.isError
                                (store.ListSessions("owner", "test", false, true, None, None, None, Some cursor, 1))
                                "Session paging rejects external cursor data"

                        let page = store.Recall(receipt.session, filter, None, 1, 0L, 4096) |> ok
                        Expect.equal page.entries.Head.id (InputId.toText receipt.input) "valid reads still work")
                testCase "malformed persisted records still raise a store failure"
                <| fun () ->
                    temporary (fun store admit ->
                        let receipt = admit "main" "1" (body "retained")

                        store.Transact(fun transaction ->
                            StoreRecords.execute transaction "UPDATE sessions SET payload = X'78';" []
                            |> ignore)
                        |> ok

                        Expect.throwsT<StoreFailure>
                            (fun () -> store.Session receipt.session |> ignore)
                            "persisted JSON corruption remains fatal")
                testCase "cursor preserves the snapshot and rejects changed filters"
                <| fun () ->
                    temporary (fun store admit ->
                        let first = admit "main" "1" (body "first")
                        let second = admit "main" "2" (body "second")

                        let captured = store.Recall(first.session, filter, None, 32, 0L, 4096) |> ok
                        admit "main" "3" (body "later") |> ignore
                        let page = captured.Take 1
                        Expect.equal captured.entries.Length 2 "trimming preserves the captured page"
                        Expect.throws (fun () -> captured.Take 0 |> ignore) "an empty trim cannot advance past records"
                        Expect.equal page.entries.Head.id (InputId.toText first.input) "first record"
                        let next = store.Recall(first.session, filter, page.continuation, 1, 0L, 4096) |> ok
                        Expect.equal next.entries.Head.id (InputId.toText second.input) "original second record"
                        Expect.isNone next.continuation "later admission is outside the frozen snapshot"

                        Expect.isError
                            (store.Recall(
                                first.session,
                                { filter with query = Some "changed" },
                                page.continuation,
                                1,
                                0L,
                                4096
                            ))
                            "cursor cannot silently change its filters")
                testCase "conversation trimming preserves anchored records and the frozen snapshot"
                <| fun () ->
                    temporary (fun store admit ->
                        let receipts =
                            [ for index in 1..9 -> admit "main" (string index) (body ("record " + string index)) ]

                        let session = receipts.Head.session
                        let anchor = Some(InputId.toText receipts[2].input)
                        let captured = store.ConversationPage(session, None, anchor, None, None, 4) |> ok
                        let full = store.ConversationPage(session, None, None, None, None, 32) |> ok
                        admit "main" "later" (body "later") |> ignore

                        let trimmed = captured.Take 1
                        Expect.equal trimmed.entries.Head.id anchor.Value "trimming keeps the requested anchor visible"
                        Expect.equal trimmed.snapshot captured.snapshot "trimming retains the captured snapshot"
                        Expect.equal captured.entries.Length 4 "the captured page is immutable"
                        Expect.throws (fun () -> captured.Take 0 |> ignore) "a trim must retain a record"

                        let next =
                            store.ConversationPage(session, None, anchor, None, trimmed.continuation, 3)
                            |> ok

                        Expect.equal
                            (next.entries |> List.map _.id)
                            [ InputId.toText receipts[1].input; InputId.toText receipts[0].input ]
                            "continuation resumes after the emitted anchor"

                        Expect.isNone next.continuation "anchored paging reaches the oldest record"

                        Expect.isError
                            (store.ConversationPage(session, None, None, None, trimmed.continuation, 3))
                            "the continuation retains its anchor identity"

                        let rest =
                            store.ConversationPage(session, None, None, None, (full.Take 1).continuation, 32)
                            |> ok

                        Expect.equal rest.entries full.entries.Tail "later admissions stay outside the frozen page"
                        Expect.isNone rest.continuation "the original snapshot is exhausted")
                testCase "text queries match decoded values rather than JSON escape sequences"
                <| fun () ->
                    temporary (fun store admit ->
                        let first =
                            admit "main" "text" (body "你好 日本語 𠮷 😀 \"quoted\" C:\\notes /path line1\nline2 MiXeD")

                        let search text =
                            store.Recall(first.session, { filter with query = Some text }, None, 8, 0L, 4096)
                            |> ok

                        let exact =
                            store.Recall(first.session, filter, None, 8, 0L, 4096) |> ok |> _.entries.Head

                        for text in
                            [ "你好"
                              "日本語"
                              "𠮷"
                              "😀"
                              "\"quoted\""
                              "C:\\notes"
                              "/path"
                              "line1\nline2"
                              "MiXeD" ] do
                            let page = search text
                            Expect.equal page.entries.Length 1 ("decoded match for " + text)
                            Expect.equal page.entries.Head.bytes exact.bytes "search preserves the exact stored bytes"

                        for text in [ "mixed"; "\\u4F60\\u597D"; "line1\\nline2"; "principal" ] do
                            Expect.isEmpty (search text).entries "case, escapes and property names do not match text"

                        Expect.isEmpty
                            (search "testowner").entries
                            "a query cannot bridge independently stored text values")
                testCase "native tool JSON is searched as its original argument text"
                <| fun () ->
                    temporary (fun store admit ->
                        let first = admit "main" "tool-input" (body "Inspect the arguments.")
                        let session = store.Session first.session |> ok |> Option.get
                        let inputs = store.PendingInputs first.session |> ok

                        let exact text =
                            ExactText.tryCreate limits.maxInlineUtf8Bytes text |> ok

                        let request =
                            { session = first.session
                              binding = session.binding
                              purpose = ModelPurpose.Respond
                              prefix = body "instructions"
                              prefixDigest = "prefix"
                              tools =
                                [ { name = "inspect"
                                    description = "Inspect argument text."
                                    inputSchema = exact "{}"
                                    contractKey = "inspect" } ]
                              conversation = Transcript.appendInputs [] inputs
                              envelopes = []
                              inputs = inputs |> List.map _.id }

                        let _, attempt = store.ClaimTurn(request, "model", Instant 1L) |> ok

                        let response =
                            { items =
                                [ ModelItem.ToolCall
                                      { providerCallId = "inspect-text"
                                        name = "inspect"
                                        arguments = exact """{"literal":"新しい𠮷","escaped":"\u8A18\u61B6"}""" } ]
                              envelope = None
                              visibleReasoning = None
                              stopReason = StopReason.ToolUse
                              usage =
                                { ModelUsage.unknown with
                                    inputTokens = Some 10L
                                    outputTokens = Some 10L } }

                        store.CommitTurn(
                            limits,
                            attempt.id,
                            response,
                            (fun _ _ -> Ok("inspect", ReplayPolicy.Repeatable, None)),
                            Instant 2L
                        )
                        |> ok
                        |> ignore

                        let search query =
                            store.Recall(
                                first.session,
                                { filter with
                                    identity = Some(AttemptId.toText attempt.id)
                                    query = Some query },
                                None,
                                1,
                                0L,
                                4096
                            )
                            |> ok
                            |> _.entries

                        Expect.equal (search "新しい𠮷").Length 1 "literal tool text survives persistence escaping"
                        Expect.equal (search "\\u8A18\\u61B6").Length 1 "intentional inner JSON escapes remain text"
                        Expect.isEmpty (search "記憶") "recall does not recursively reinterpret embedded JSON strings")
                testCase "content granted after a search starts does not enter its frozen snapshot"
                <| fun () ->
                    temporary (fun store admit ->
                        let retain value =
                            store.RetainContent(4096L, "text/plain", None, Utf8.encode value) |> ok

                        let first = retain "first"
                        let laterGrant = retain "middle"
                        let last = retain "last"

                        let receipt =
                            admit
                                "main"
                                "first"
                                (AgentContent.tryCreate
                                    limits
                                    [ ContentPart.Reference first; ContentPart.Reference last ]
                                 |> ok)

                        let filter = { filter with scope = "content" }
                        let page = store.Recall(receipt.session, filter, None, 1, 0L, 4096) |> ok

                        admit "main" "later" (AgentContent.tryCreate limits [ ContentPart.Reference laterGrant ] |> ok)
                        |> ignore

                        let next =
                            store.Recall(receipt.session, filter, page.continuation, 1, 0L, 4096) |> ok

                        Expect.equal
                            next.entries.Head.id
                            (ExactContentRef.digest last |> ContentDigest.toText)
                            "late access cannot change an earlier snapshot"

                        Expect.isNone next.continuation "the snapshot contains only its original grants")
                testCase "filtered scans are bounded and large records support exact ranges"
                <| fun () ->
                    temporary (fun store admit ->
                        let first = admit "main" "first" (body (String.replicate 5000 "你好"))

                        for index in 1..129 do
                            let text = if index = 129 then "迟到𠮷" else "no match"
                            admit "main" (string index) (body text) |> ignore

                        let page =
                            store.Recall(first.session, { filter with query = Some "absent" }, None, 8, 0L, 1024)
                            |> ok

                        Expect.isEmpty page.entries "no invented matches"
                        Expect.isSome page.continuation "bounded scan exposes the remaining range"

                        let lateFilter = { filter with query = Some "迟到𠮷" }
                        let early = store.Recall(first.session, lateFilter, None, 8, 0L, 1024) |> ok
                        Expect.isEmpty early.entries "text matching does not bypass the scan bound"
                        Expect.isSome early.continuation "the later match remains searchable"

                        let late =
                            store.Recall(first.session, lateFilter, early.continuation, 8, 0L, 1024) |> ok

                        Expect.equal late.entries.Length 1 "the next scan finds decoded text"
                        Expect.isNone late.continuation "the scan ends at its frozen boundary"

                        let rangeFilter =
                            { filter with
                                identity = Some(InputId.toText first.input) }

                        let full =
                            store.Recall(first.session, rangeFilter, None, 1, 0L, 16_384)
                            |> ok
                            |> _.entries.Head

                        let firstRange =
                            store.Recall(first.session, rangeFilter, None, 1, 0L, 1024)
                            |> ok
                            |> _.entries.Head

                        let secondRange =
                            store.Recall(first.session, rangeFilter, None, 1, 1024L, 1024)
                            |> ok
                            |> _.entries.Head

                        Expect.equal
                            (Array.append firstRange.bytes secondRange.bytes)
                            full.bytes[..2047]
                            "record slices preserve exact stored bytes")
                testCase "queries search decoded surviving metadata after payload retention"
                <| fun () ->
                    temporary (fun store admit ->
                        let bootstrap = admit "bootstrap" "binding" (body "initial binding")
                        let binding = store.Session bootstrap.session |> ok |> Option.get |> _.binding
                        let principal = "审阅者𠮷\"\\"

                        let admitHistory id text =
                            store.AdmitMessage(
                                limits,
                                { requestId = id
                                  selector = "retained"
                                  requestedWorkdir = None
                                  source =
                                    { principal = principal
                                      channel = "test"
                                      origin = InputOrigin.Principal }
                                  binding = binding
                                  content = body text }
                            )
                            |> ok

                        let first = admitHistory "old" (String.replicate 1000 "payload-only-你好")

                        let request () =
                            let history, envelopes = store.Conversation(first.session, limits) |> ok
                            let inputs = store.PendingInputs first.session |> ok

                            { session = first.session
                              binding = binding
                              purpose = ModelPurpose.Respond
                              prefix = body "instructions"
                              prefixDigest = "prefix"
                              tools = []
                              conversation = Transcript.appendInputs history inputs
                              envelopes = envelopes
                              inputs = inputs |> List.map _.id }

                        let response items =
                            { items = items
                              envelope = None
                              visibleReasoning = None
                              stopReason = StopReason.Natural
                              usage =
                                { ModelUsage.unknown with
                                    inputTokens = Some 10L
                                    outputTokens = Some 10L } }

                        // Advance compaction twice so the first payload is no longer
                        // protected by the latest summary's own request.
                        for round in 1..2 do
                            if round = 2 then
                                admitHistory "new" (String.replicate 1000 "new work") |> ignore

                            let _, turn = store.ClaimTurn(request (), "model", Instant 1L) |> ok

                            store.CommitTurn(limits, turn.id, response [], (fun _ _ -> Error "no tools"), Instant 2L)
                            |> ok
                            |> ignore

                            let request = request ()

                            let compact =
                                store.CompactionRequest(
                                    request,
                                    request.conversation.Length - request.inputs.Length,
                                    128_000L,
                                    0,
                                    limits
                                )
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

                        store.CleanHistory(0L, 1024) |> ok |> ignore

                        let search query =
                            store.Recall(
                                first.session,
                                { filter with
                                    identity = Some(InputId.toText first.input)
                                    query = Some query },
                                None,
                                1,
                                0L,
                                4096
                            )
                            |> ok

                        let old = search principal |> _.entries |> List.exactlyOne
                        Expect.isFalse old.available "retention leaves searchable metadata without payload"
                        Expect.isEmpty old.bytes "search does not reconstruct deleted evidence"
                        Expect.equal old.principal principal "the surviving source remains exact"
                        Expect.isEmpty (search "payload-only-你好").entries "deleted text is not searchable")
                testCase "content references grant access only to receiving Sessions"
                <| fun () ->
                    temporary (fun store admit ->
                        let reference =
                            store.RetainContent(1024L, "text/plain", None, Utf8.encode "private") |> ok

                        let first =
                            admit "one" "1" (AgentContent.tryCreate limits [ ContentPart.Reference reference ] |> ok)

                        let second = admit "two" "2" (body "unrelated")
                        let digest = ExactContentRef.digest reference

                        Expect.isTrue
                            (store.CanReadContent(first.session, digest) |> ok)
                            "receiving Session can open its evidence"

                        Expect.isFalse
                            (store.CanReadContent(second.session, digest) |> ok)
                            "digest knowledge alone is insufficient"

                        let contentFilter = { filter with scope = "content" }

                        Expect.equal
                            ((store.Recall(first.session, contentFilter, None, 8, 0L, 1024) |> ok).entries.Length)
                            1
                            "own metadata is visible"

                        Expect.isEmpty
                            ((store.Recall(second.session, contentFilter, None, 8, 0L, 1024) |> ok).entries)
                            "another Session cannot enumerate it") ] ]
