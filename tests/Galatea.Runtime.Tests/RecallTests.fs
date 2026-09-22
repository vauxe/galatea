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
              [ testCase "cursor preserves the snapshot and rejects changed filters"
                <| fun () ->
                    temporary (fun store admit ->
                        let first = admit "main" "1" (body "first")
                        let second = admit "main" "2" (body "second")
                        let page = store.Recall(first.session, filter, None, 1, 0L, 4096) |> ok
                        Expect.equal page.entries.Head.id (InputId.toText first.input) "first record"
                        admit "main" "3" (body "later") |> ignore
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
                            admit "main" (string index) (body "no match") |> ignore

                        let page =
                            store.Recall(first.session, { filter with query = Some "absent" }, None, 8, 0L, 1024)
                            |> ok

                        Expect.isEmpty page.entries "no invented matches"
                        Expect.isSome page.continuation "bounded scan exposes the remaining range"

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
