module Galatea.App.HostFileTests

open System
open System.IO
open System.Threading
open Expecto
open Galatea.App
open Galatea.App.Fixtures

let private fileLimits =
    { HostFileLimits.defaults with
        maximumOpenBytes = 1024
        maximumSearchEntries = 256
        maximumSearchUtf8Bytes = 65_536L
        maximumSearchHits = 512
        maximumSearchPageSize = 16 }

let private fileCase name action =
    testCase name (fun () -> withDirectorySync "galatea-local-file-test-" action)

let private readReq path offset =
    { path = path
      offset = offset
      maximumBytes = None }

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
                                BoundedIO.readStream
                                    8192L
                                    (fun () -> failtest "bounded value overflowed")
                                    CancellationToken.None
                                    stream

                            Expect.equal value bytes "complete bytes"
                            Expect.isTrue stream.CanRead "caller retains stream ownership"
                    }
                testCaseTask "bounded stream invokes the caller overflow once and preserves its exception"
                <| fun () ->
                    task {
                        use stream = new MemoryStream(Array.create 8193 1uy)
                        let failure = InvalidDataException "caller limit"
                        let mutable overflows = 0

                        try
                            let! _ =
                                BoundedIO.readStream
                                    8192L
                                    (fun () ->
                                        overflows <- overflows + 1
                                        failure)
                                    CancellationToken.None
                                    stream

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

                        try
                            let! _ =
                                BoundedIO.readStream
                                    1L
                                    (fun () -> failtest "cancelled read overflowed")
                                    cancellation.Token
                                    stream

                            failtest "cancelled read succeeded"
                        with :? OperationCanceledException as failure ->
                            Expect.equal failure.CancellationToken cancellation.Token "caller token"
                    }
                testCaseTask "bounded text counts characters rather than UTF-8 bytes"
                <| fun () ->
                    task {
                        for text, expected in [ "日本", Ok "日本"; "日本語", Error() ] do
                            use reader = new StringReader(text)
                            let! actual = BoundedIO.readText 2 CancellationToken.None reader
                            Expect.equal actual expected "character bound"
                    } ]
          testList
              "integration"
              [ fileCase "text search stops at the hit limit without allocating every matching line" (fun root ->
                    let limits = HostFileLimits.defaults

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

                    Expect.equal
                        (hits |> List.map HostFileSearchHit.line)
                        [ Some 1; Some 3 ]
                        "LF and CRLF retain line numbers"

                    Expect.equal
                        (hits |> List.map HostFileSearchHit.byteColumn)
                        [ Some 4L; Some 6L ]
                        "columns count UTF-8 bytes and literal CR")
                testCase "descriptor-bound reads refuse links and escapes below the root" (fun () ->
                    if OperatingSystem.IsLinux() then
                        withDirectorySync "galatea-local-file-test-" (fun root ->
                            let work = Path.Combine(root, "work")
                            let outside = Path.Combine(root, "outside")
                            Directory.CreateDirectory(Path.Combine(work, "real")) |> ignore
                            Directory.CreateDirectory outside |> ignore
                            File.WriteAllText(Path.Combine(work, "real", "note.txt"), "inside")
                            File.WriteAllText(Path.Combine(outside, "note.txt"), "outside authority")
                            Directory.CreateSymbolicLink(Path.Combine(work, "swapped"), outside) |> ignore

                            let opened path =
                                match BoundedIO.Beneath.openRead work path false with
                                | Ok handle ->
                                    handle.Dispose()
                                    Ok()
                                | Error failure -> Error failure

                            Expect.equal (opened (Path.Combine(work, "real", "note.txt"))) (Ok()) "plain files open"

                            // No lexical check runs here: the open alone must refuse the replaced directory.
                            Expect.equal
                                (opened (Path.Combine(work, "swapped", "note.txt")))
                                (Error BoundedIO.BeneathFailure.Link)
                                "an intermediate link is refused by the descriptor lookup"

                            Expect.equal
                                (opened (Path.Combine(outside, "note.txt")))
                                (Error BoundedIO.BeneathFailure.Outside)
                                "an escape from the root is refused"

                            Expect.equal
                                (opened (Path.Combine(work, "real")))
                                (Error BoundedIO.BeneathFailure.NotRegularFile)
                                "a directory is not a regular file"

                            let authority = HostFileAuthority.tryCreate work [] |> requireOk "authority"

                            match HostFileRead.readPath fileLimits authority work (readReq "real/note.txt" 4L) with
                            | Ok read ->
                                Expect.equal (HostFileReadResult.bytes read) "de"B "ranges read from the descriptor"
                            | Error failure -> failtestf "descriptor read failed: %A" failure

                            match HostFileRead.readPath fileLimits authority work (readReq "real/note.txt" 7L) with
                            | Error { reason = HostFileFailure.InvalidRequest } -> ()
                            | outcome -> failtestf "an offset past EOF must be refused: %A" outcome))
                testCase "authority paths are rechecked after a directory becomes a link" (fun () ->
                    for replaceAncestor in [ false; true ] do
                        withDirectorySync "galatea-local-file-test-" (fun root ->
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

                                match HostFileRead.readPath fileLimits authority work (readReq "note.txt" 0L) with
                                | Error { reason = HostFileFailure.LinkNotAllowed } -> ()
                                | result -> failtestf "retained authority followed a replaced directory: %A" result
                            finally
                                Directory.Delete granted))
                fileCase "open reads successive exact ranges of a large file" (fun root ->
                    let work = Path.Combine(root, "work")
                    let excluded = Path.Combine(root, "excluded")
                    Directory.CreateDirectory work |> ignore
                    Directory.CreateDirectory excluded |> ignore

                    let authority =
                        HostFileAuthority.tryCreate root [ excluded ] |> requireOk "local authority"

                    let textPath = Path.Combine(work, "note.txt")
                    File.WriteAllText(textPath, "before")

                    let observed =
                        HostFileRead.readPath fileLimits authority work (readReq "note.txt" 0L)
                        |> requireOk "text observation"

                    File.WriteAllText(textPath, "after")

                    Expect.equal
                        (HostFileReadResult.bytes observed)
                        (Text.Encoding.UTF8.GetBytes "before")
                        "the observation owns its bytes"

                    Expect.equal
                        (HostFileReadResult.mediaType observed)
                        "text/plain; charset=utf-8"
                        "strict UTF-8 is text"

                    Expect.isSome (HostFileReadResult.text observed) "strict UTF-8 has an exact text view"
                    let binary = [| 0uy; 255uy; 1uy |]
                    File.WriteAllBytes(Path.Combine(work, "value.bin"), binary)

                    let binaryObs =
                        HostFileRead.readPath fileLimits authority work (readReq "value.bin" 0L)
                        |> requireOk "binary observation"

                    Expect.equal (HostFileReadResult.bytes binaryObs) binary "binary bytes remain exact"
                    Expect.isNone (HostFileReadResult.text binaryObs) "binary content is not mislabeled as UTF-8"
                    File.CreateSymbolicLink(Path.Combine(work, "linked.txt"), textPath) |> ignore

                    match HostFileRead.readPath fileLimits authority work (readReq "linked.txt" 0L) with
                    | Error { reason = HostFileFailure.LinkNotAllowed } -> ()
                    | outcome -> failtestf "detected link was not refused: %A" outcome

                    let large = Array.init 1025 (fun index -> byte (index % 251))
                    File.WriteAllBytes(Path.Combine(work, "large.bin"), large)

                    let first =
                        HostFileRead.readPath fileLimits authority work (readReq "large.bin" 0L)
                        |> requireOk "first range"

                    let second =
                        HostFileRead.readPath
                            fileLimits
                            authority
                            work
                            (readReq "large.bin" (HostFileReadResult.rangeEnd first))
                        |> requireOk "second range"

                    Expect.equal (HostFileReadResult.fileByteLength first) 1025L "the whole-file size remains visible"
                    Expect.equal (HostFileReadResult.bytes first) large[..1023] "one physical read stays bounded"

                    Expect.equal
                        (HostFileReadResult.bytes second)
                        large[1024..]
                        "the continuation reaches the remaining bytes"

                    Expect.equal (HostFileReadResult.rangeEnd second) 1025L "the final range reaches EOF")
                fileCase "search is ordered paginated and refuses a changed snapshot" (fun root ->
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
                            HostFileSearch.search fileLimits authority work (request None) stopped.Token
                            |> ignore)
                        "a cancelled caller stops the search before it reads the tree"

                    let search cursor label =
                        HostFileSearch.search fileLimits authority work (request cursor) CancellationToken.None
                        |> requireOk label

                    let first = search None "first search page"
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

                    let second = search (Some cursor) "second search page"
                    let secondHit = second |> HostFileSearchPage.hits |> List.exactlyOne

                    Expect.stringEnds
                        (HostFileSearchHit.path secondHit)
                        "b.txt"
                        "the cursor reaches the next exact hit"

                    Expect.isNone (HostFileSearchPage.continuation second) "the final page closes pagination"
                    let stableFirst = search None "stable first page"
                    File.WriteAllText(Path.Combine(work, "c.txt"), "needle later")
                    let changed = request (HostFileSearchPage.continuation stableFirst)

                    match HostFileSearch.search fileLimits authority work changed CancellationToken.None with
                    | Error { reason = HostFileFailure.SnapshotChanged } -> ()
                    | outcome -> failtestf "a changed search snapshot was not refused: %A" outcome) ] ]
