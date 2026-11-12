module Galatea.App.HostFileTests

open System
open System.IO
open System.Threading
open Expecto
open Galatea.App
open Galatea.Core
open Galatea.Runtime

let private requireOk label =
    function
    | Ok value -> value
    | Error error -> failtestf "%s failed: %A" label error

let private limits =
    HostFileLimits.tryCreate 4096L 1024L 256 65_536L 512 16 512L
    |> requireOk "local-file limits"

let private tempRoot () =
    let root =
        Path.Combine(Path.GetTempPath(), "galatea-local-file-test-" + Guid.NewGuid().ToString("N"))

    Directory.CreateDirectory root |> ignore
    root

let ``open reads successive exact ranges of a large file`` () =
    let root = tempRoot ()
    let work = Path.Combine(root, "work")
    let excluded = Path.Combine(root, "excluded")
    Directory.CreateDirectory work |> ignore
    Directory.CreateDirectory excluded |> ignore

    let authority =
        HostFileAuthority.tryCreate root [ excluded ] |> requireOk "local authority"

    let textPath = Path.Combine(work, "note.txt")
    File.WriteAllText(textPath, "before")

    let observed =
        HostFileRead.readPath
            limits
            authority
            work
            { path = "note.txt"
              offset = 0L
              maximumBytes = None }
        |> requireOk "text observation"

    File.WriteAllText(textPath, "after")

    Expect.equal
        (HostFileReadResult.bytes observed)
        (Text.Encoding.UTF8.GetBytes "before")
        "the observation owns its bytes"

    Expect.equal (HostFileReadResult.mediaType observed) "text/plain; charset=utf-8" "strict UTF-8 is text"
    Expect.isSome (HostFileReadResult.text observed) "strict UTF-8 has an exact text view"

    let binaryPath = Path.Combine(work, "value.bin")
    let binary = [| 0uy; 255uy; 1uy |]
    File.WriteAllBytes(binaryPath, binary)

    let binaryObservation =
        HostFileRead.readPath
            limits
            authority
            work
            { path = "value.bin"
              offset = 0L
              maximumBytes = None }
        |> requireOk "binary observation"

    Expect.equal (HostFileReadResult.bytes binaryObservation) binary "binary bytes remain exact"
    Expect.isNone (HostFileReadResult.text binaryObservation) "binary content is not mislabeled as UTF-8"

    let link = Path.Combine(work, "linked.txt")
    File.CreateSymbolicLink(link, textPath) |> ignore

    match
        HostFileRead.readPath
            limits
            authority
            work
            { path = "linked.txt"
              offset = 0L
              maximumBytes = None }
    with
    | Error { reason = HostFileFailure.LinkNotAllowed } -> ()
    | outcome -> failtestf "detected link was not refused: %A" outcome

    let large = Array.init 1025 (fun index -> byte (index % 251))
    File.WriteAllBytes(Path.Combine(work, "large.bin"), large)

    let first =
        HostFileRead.readPath
            limits
            authority
            work
            { path = "large.bin"
              offset = 0L
              maximumBytes = None }
        |> requireOk "first range"

    let second =
        HostFileRead.readPath
            limits
            authority
            work
            { path = "large.bin"
              offset = HostFileReadResult.rangeEnd first
              maximumBytes = None }
        |> requireOk "second range"

    Expect.equal (HostFileReadResult.fileByteLength first) 1025L "the whole-file size remains visible"
    Expect.equal (HostFileReadResult.bytes first) large[..1023] "one physical read stays bounded"
    Expect.equal (HostFileReadResult.bytes second) large[1024..] "the continuation reaches the remaining bytes"
    Expect.equal (HostFileReadResult.rangeEnd second) 1025L "the final range reaches EOF"

let ``search is ordered paginated and refuses a changed snapshot`` () =
    let root = tempRoot ()
    let work = Path.Combine(root, "work")
    Directory.CreateDirectory work |> ignore
    File.WriteAllText(Path.Combine(work, "b.txt"), "needle second")
    File.WriteAllText(Path.Combine(work, "a.txt"), "needle first")
    File.WriteAllBytes(Path.Combine(work, "binary.bin"), [| 0uy; 255uy |])
    let excluded = Path.Combine(work, "excluded")
    Directory.CreateDirectory excluded |> ignore
    File.WriteAllText(Path.Combine(excluded, "secret.txt"), "needle secret")

    File.CreateSymbolicLink(Path.Combine(work, "linked.txt"), Path.Combine(work, "a.txt"))
    |> ignore

    let authority =
        HostFileAuthority.tryCreate root [ excluded ] |> requireOk "local authority"

    let request continuation =
        { path = "."
          mode = HostFileSearchMode.Text
          query = "needle"
          continuation = continuation
          pageSize = 1 }

    use stopped = new CancellationTokenSource()
    stopped.Cancel()

    Expect.throwsT<OperationCanceledException>
        (fun () ->
            HostFileSearch.search limits authority work (request None) stopped.Token
            |> ignore)
        "a cancelled caller stops the search before it reads the tree"

    let first =
        HostFileSearch.search limits authority work (request None) CancellationToken.None
        |> requireOk "first search page"

    let firstHit = first |> HostFileSearchPage.hits |> List.exactlyOne
    Expect.stringEnds (HostFileSearchHit.path firstHit) "a.txt" "text hits use stable path order"
    Expect.equal (HostFileSearchHit.line firstHit) (Some 1) "text search records the line"
    Expect.isFalse (HostFileSearchPage.complete first) "skipped entries are explicit"
    Expect.equal (HostFileSearchPage.skippedExcluded first) 1 "excluded descendants are not searched"
    Expect.equal (HostFileSearchPage.skippedLinks first) 1 "links are not followed"
    Expect.equal (HostFileSearchPage.skippedBinary first) 1 "binary text candidates are not searched"

    let cursor =
        HostFileSearchPage.continuation first
        |> Option.defaultWith (fun () -> failtest "the first search page has no continuation")

    let second =
        HostFileSearch.search limits authority work (request (Some cursor)) CancellationToken.None
        |> requireOk "second search page"

    let secondHit = second |> HostFileSearchPage.hits |> List.exactlyOne
    Expect.stringEnds (HostFileSearchHit.path secondHit) "b.txt" "the cursor reaches the next exact hit"
    Expect.isNone (HostFileSearchPage.continuation second) "the final page closes pagination"

    let stableFirst =
        HostFileSearch.search limits authority work (request None) CancellationToken.None
        |> requireOk "stable first page"

    File.WriteAllText(Path.Combine(work, "c.txt"), "needle later")

    let changedRequest =
        { (request None) with
            continuation = HostFileSearchPage.continuation stableFirst }

    match HostFileSearch.search limits authority work changedRequest CancellationToken.None with
    | Error { reason = HostFileFailure.SnapshotChanged } -> ()
    | outcome -> failtestf "a changed search snapshot was not refused: %A" outcome

let ``authority paths are rechecked after a directory becomes a link`` () =
    for replaceAncestor in [ false; true ] do
        let root = tempRoot ()
        let granted = Path.Combine(root, "granted")
        let outside = Path.Combine(root, "outside")
        let nested = if replaceAncestor then "nested" else ""
        let work = Path.Combine(granted, nested)
        Directory.CreateDirectory work |> ignore
        Directory.CreateDirectory(Path.Combine(outside, nested)) |> ignore
        File.WriteAllText(Path.Combine(outside, nested, "note.txt"), "outside authority")
        let authority = HostFileAuthority.tryCreate work [] |> requireOk "authority"
        Directory.Move(granted, Path.Combine(root, "original"))
        Directory.CreateSymbolicLink(granted, outside) |> ignore

        try
            Expect.equal
                (HostFileAuthority.tryCreate work [])
                (Error HostFileAuthorityFailure.RootIsLink)
                "new grants reject linked roots and ancestors"

            match
                HostFileRead.readPath
                    limits
                    authority
                    work
                    { path = "note.txt"
                      offset = 0L
                      maximumBytes = None }
            with
            | Error { reason = HostFileFailure.LinkNotAllowed } -> ()
            | result -> failtestf "retained authority followed a replaced directory: %A" result
        finally
            Directory.Delete granted
            Directory.Delete(root, true)

let ``text search stops at the hit limit without allocating every matching line`` () =
    let root = tempRoot ()

    try
        let limits =
            HostFileLimits.tryCreate 4096L 262_144L 10_000 16_777_216L 2048 128 512L
            |> requireOk "limits"

        let authority = HostFileAuthority.tryCreate root [] |> requireOk "authority"
        let path = Path.Combine(root, "dense.txt")

        let request =
            { path = "."
              mode = HostFileSearchMode.Text
              query = "x"
              continuation = None
              pageSize = 128 }

        File.WriteAllText(path, String.replicate 2048 "x\n")

        HostFileSearch.search limits authority root request CancellationToken.None
        |> requireOk "exact hit limit"
        |> ignore

        File.WriteAllText(path, String.replicate 131072 "x\n")
        let before = GC.GetAllocatedBytesForCurrentThread()

        let result =
            HostFileSearch.search limits authority root request CancellationToken.None

        let allocated = GC.GetAllocatedBytesForCurrentThread() - before

        match result with
        | Error { reason = HostFileFailure.LimitExceeded } -> ()
        | value -> failtestf "Expected the hit limit, got %A" value

        Expect.isLessThan allocated (8L * 1024L * 1024L) "bounded search avoids materializing 131072 hits"

        File.WriteAllText(path, "猫x\r\nempty\nleft\rx\n")

        let hits =
            HostFileSearch.search limits authority root request CancellationToken.None
            |> requireOk "line endings"
            |> HostFileSearchPage.hits

        Expect.equal (hits |> List.map HostFileSearchHit.line) [ Some 1; Some 3 ] "LF and CRLF retain line numbers"

        Expect.equal
            (hits |> List.map HostFileSearchHit.byteColumn)
            [ Some 4L; Some 6L ]
            "columns count UTF-8 bytes and literal CR"
    finally
        Directory.Delete(root, true)

let tests =
    testList
        "Galatea.App.HostFileTests"
        [ testList
              "unit"
              [ testCaseTask "bounded stream reads empty, partial, and exact-limit values"
                <| fun () ->
                    task {
                        for bytes in [ [||]; [| 1uy; 2uy |]; Array.create 8192 3uy ] do
                            use stream = new MemoryStream(bytes)

                            let! value =
                                (BoundedIO.readStream
                                    8192L
                                    (fun () -> failtest "bounded value overflowed")
                                    CancellationToken.None
                                    stream)

                            Expect.equal value bytes "complete bytes"
                            Expect.isTrue stream.CanRead "caller retains stream ownership"
                    }
                testCaseTask "bounded stream invokes the caller overflow once and preserves its exception"
                <| fun () ->
                    task {
                        use stream = new MemoryStream(Array.create 8193 1uy)
                        let failure = InvalidDataException "caller limit"
                        let mutable overflows = 0

                        let pending =
                            BoundedIO.readStream
                                8192L
                                (fun () ->
                                    overflows <- overflows + 1
                                    failure)
                                CancellationToken.None
                                stream

                        try
                            let! awaited2 = pending
                            awaited2 |> ignore
                            failtest "overflow was accepted"
                        with :? InvalidDataException as observed ->
                            Expect.isTrue (obj.ReferenceEquals(observed, failure)) "original error"

                        Expect.equal overflows 1 "one overflow callback"
                    }
                testCaseTask "bounded stream propagates caller cancellation"
                <| fun () ->
                    task {
                        use stream = new MemoryStream([| 1uy |])
                        use cancellation = new CancellationTokenSource()
                        cancellation.Cancel()

                        let pending =
                            BoundedIO.readStream
                                1L
                                (fun () -> failtest "cancelled read overflowed")
                                cancellation.Token
                                stream

                        try
                            let! awaited3 = pending
                            awaited3 |> ignore
                            failtest "cancelled read succeeded"
                        with :? OperationCanceledException as failure ->
                            Expect.equal failure.CancellationToken cancellation.Token "caller token"
                    }
                testCaseTask "bounded text counts characters rather than UTF-8 bytes"
                <| fun () ->
                    task {
                        for text, expected in [ "日本", Ok "日本"; "日本語", Error() ] do
                            use reader = new StringReader(text)
                            let! actual = (BoundedIO.readText 2 CancellationToken.None reader)
                            Expect.equal actual expected "character bound"
                    } ]
          testList
              "integration"
              [ testCase
                    "text search stops at the hit limit without allocating every matching line"
                    ``text search stops at the hit limit without allocating every matching line``
                testCase
                    "authority paths are rechecked after a directory becomes a link"
                    ``authority paths are rechecked after a directory becomes a link``
                testCase
                    "open reads successive exact ranges of a large file"
                    ``open reads successive exact ranges of a large file``
                testCase
                    "search is ordered paginated and refuses a changed snapshot"
                    ``search is ordered paginated and refuses a changed snapshot`` ] ]
