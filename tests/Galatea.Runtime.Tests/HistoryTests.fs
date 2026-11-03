module Galatea.Runtime.HistoryTests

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

let private temporary action =
    let root =
        Path.Combine(Path.GetTempPath(), "galatea-history-" + Guid.NewGuid().ToString("N"))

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
        "history"
        [ testList
              "integration"
              [ testCase "batch context reads preserve order and reject foreign or missing inputs"
                <| fun () ->
                    temporary (fun store admit ->
                        let first = admit "main" "first" (body "first")
                        let second = admit "main" "second" (body "second")
                        let foreign = admit "other" "foreign" (body "private")

                        let read ids =
                            store.Transact(fun tx -> SessionContext.readInputs tx first.session ids)

                        let order = [ second.entry; first.entry; second.entry ]
                        Expect.equal (read order |> ok |> List.map _.id) order "requested order and duplicates survive"
                        Expect.isEmpty (read [] |> ok) "empty batch stays empty"
                        Expect.isError (read [ foreign.entry ]) "another Session cannot supply context"
                        let missing = EntryId.derive [ "missing" ] |> ok
                        Expect.isError (read [ first.entry; missing ]) "a partial batch cannot silently omit a source"

                        Expect.equal
                            (read [ first.entry ] |> ok |> List.map _.id)
                            [ first.entry ]
                            "refusal leaves store usable")
                testCase "malformed cursors are rejected without poisoning the store"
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
                                (store.ConversationPage(receipt.session, None, None, None, Some cursor, 1))
                                "conversation paging rejects external cursor data"

                            Expect.isError
                                (store.ListSessions(true, None, None, None, Some cursor, 1))
                                "Session paging rejects external cursor data"

                        let page = store.ConversationPage(receipt.session, None, None, None, None, 1) |> ok
                        Expect.equal page.entries.Head.id (EntryId.toText receipt.entry) "valid reads still work")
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
                testCase "sparse searches yield between bounded scans and retain their snapshot"
                <| fun () ->
                    temporary (fun store admit ->
                        let first = admit "main" "first" (body "needle")

                        for index in 1..256 do
                            admit "main" (string index) (body "unrelated") |> ignore

                        let search cursor =
                            store.ConversationPage(first.session, Some "needle", None, None, cursor, 1)
                            |> ok

                        let page = search None
                        Expect.isEmpty page.entries "one request does not scan all retained records"
                        Expect.isSome page.continuation "an empty match page can continue scanning"
                        admit "main" "later" (body "needle") |> ignore

                        let second = search page.continuation
                        Expect.isEmpty second.entries "the second bounded scan also yields"

                        Expect.notEqual
                            second.continuation
                            page.continuation
                            "the scan cursor advances without matches"

                        let last = search second.continuation

                        Expect.equal
                            (last.entries |> List.map _.id)
                            [ EntryId.toText first.entry ]
                            "the original match survives"

                        Expect.equal last.snapshot page.snapshot "later matches remain outside the captured snapshot"
                        Expect.isNone last.continuation "the search ends after exhausting its snapshot")
                testCase "search pagination and response trimming do not skip matching records"
                <| fun () ->
                    temporary (fun store admit ->
                        let receipts =
                            [ for index in 1..130 -> admit "main" (string index) (body "needle") ]

                        let session = receipts.Head.session

                        let rec collect cursor found =
                            let page =
                                store.ConversationPage(session, Some "needle", None, None, cursor, 32) |> ok

                            let page = page.Take 7
                            let found = found @ (page.entries |> List.map _.id)

                            match page.continuation with
                            | None -> found
                            | Some _ -> collect page.continuation found

                        Expect.equal
                            (collect None [])
                            (receipts |> List.rev |> List.map (fun receipt -> EntryId.toText receipt.entry))
                            "all matching records occur exactly once, in order")
                testCase "cursor preserves the snapshot and rejects changed filters"
                <| fun () ->
                    temporary (fun store admit ->
                        let first = admit "main" "1" (body "first")
                        let second = admit "main" "2" (body "second")

                        let captured =
                            store.ConversationPage(first.session, None, None, None, None, 32) |> ok

                        admit "main" "3" (body "later") |> ignore
                        let page = captured.Take 1
                        Expect.equal captured.entries.Length 2 "trimming preserves the captured page"
                        Expect.throws (fun () -> captured.Take 0 |> ignore) "an empty trim cannot advance past records"
                        Expect.equal page.entries.Head.id (EntryId.toText second.entry) "newest record"

                        let next =
                            store.ConversationPage(first.session, None, None, None, page.continuation, 1)
                            |> ok

                        Expect.equal next.entries.Head.id (EntryId.toText first.entry) "original older record"
                        Expect.isNone next.continuation "later admission is outside the frozen snapshot"

                        Expect.isError
                            (store.ConversationPage(first.session, Some "changed", None, None, page.continuation, 1))
                            "cursor cannot silently change its filters")
                testCase "Session snapshot bounds history repair across concurrent admissions and pages"
                <| fun () ->
                    temporary (fun store admit ->
                        let first = admit "main" "first" (body "first")
                        let baseline = store.SessionStatus first.session |> ok |> Option.get

                        let missing =
                            [ for index in 1..40 -> admit "main" (string index) (body ("missing " + string index)) ]

                        let snapshot = store.SessionStatus first.session |> ok |> Option.get

                        Expect.equal
                            snapshot.historyPosition
                            missing[39].position
                            "history boundary is captured with Session state"

                        admit "other" "unrelated" (body "another Session") |> ignore
                        admit "main" "later" (body "outside captured boundary") |> ignore

                        let page cursor after through =
                            store.ConversationPage(
                                first.session,
                                None,
                                None,
                                None,
                                cursor,
                                7,
                                after = after,
                                through = through
                            )

                        let initial = page None baseline.historyPosition snapshot.historyPosition |> ok
                        Expect.isSome initial.continuation "gap spans several pages"

                        Expect.isError
                            (page initial.continuation baseline.historyPosition (snapshot.historyPosition + 1L))
                            "cursor cannot change upper boundary"

                        Expect.isError
                            (page initial.continuation 0L snapshot.historyPosition)
                            "cursor cannot change lower boundary"

                        Expect.isError
                            (page None snapshot.historyPosition baseline.historyPosition)
                            "reversed range is refused"

                        let found = ResizeArray<ConversationRecord>()
                        let mutable next = initial
                        let mutable reading = true

                        while reading do
                            Expect.equal
                                next.snapshot
                                snapshot.historyPosition
                                "every page retains the selected cutoff"

                            found.AddRange next.entries

                            match next.continuation with
                            | Some cursor ->
                                next <- page (Some cursor) baseline.historyPosition snapshot.historyPosition |> ok
                            | None -> reading <- false

                        Expect.equal
                            (found |> Seq.map _.id |> Set.ofSeq)
                            (missing |> List.map (fun item -> EntryId.toText item.entry) |> Set.ofList)
                            "repair includes each missing record exactly within its window"

                        Expect.equal found.Count missing.Length "no duplicate records across pages")
                testCase "conversation trimming preserves anchored records and the frozen snapshot"
                <| fun () ->
                    temporary (fun store admit ->
                        let receipts =
                            [ for index in 1..9 -> admit "main" (string index) (body ("record " + string index)) ]

                        let session = receipts.Head.session
                        let anchor = Some(EntryId.toText receipts[2].entry)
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
                            [ EntryId.toText receipts[1].entry; EntryId.toText receipts[0].entry ]
                            "continuation resumes after the emitted anchor"

                        Expect.isNone next.continuation "anchored paging reaches the oldest record"

                        Expect.isError
                            (store.ConversationPage(session, None, None, None, trimmed.continuation, 3))
                            "the continuation retains its anchor identity"

                        let rest =
                            store.ConversationPage(session, None, None, None, (full.Take 1).continuation, 32)
                            |> ok

                        Expect.equal rest.entries full.entries.Tail "later admissions stay outside the frozen page"
                        Expect.isNone rest.continuation "the original snapshot is exhausted") ] ]
