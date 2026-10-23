module Galatea.App.LocalFileToolTests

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
    LocalFileLimits.tryCreate 4096L 1024L 256 65_536L 512 16 512L 8 32 65_536L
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
        LocalAuthority.tryCreate root [ excluded ] |> requireOk "local authority"

    let textPath = Path.Combine(work, "note.txt")
    File.WriteAllText(textPath, "before")

    let observed =
        LocalFileOpen.openPath
            limits
            authority
            work
            { path = "note.txt"
              offset = 0L
              maximumBytes = None }
        |> requireOk "text observation"

    File.WriteAllText(textPath, "after")

    Expect.equal (LocalOpen.bytes observed) (Text.Encoding.UTF8.GetBytes "before") "the observation owns its bytes"

    Expect.equal (LocalOpen.mediaType observed) "text/plain; charset=utf-8" "strict UTF-8 is text"
    Expect.isSome (LocalOpen.text observed) "strict UTF-8 has an exact text view"

    let binaryPath = Path.Combine(work, "value.bin")
    let binary = [| 0uy; 255uy; 1uy |]
    File.WriteAllBytes(binaryPath, binary)

    let binaryObservation =
        LocalFileOpen.openPath
            limits
            authority
            work
            { path = "value.bin"
              offset = 0L
              maximumBytes = None }
        |> requireOk "binary observation"

    Expect.equal (LocalOpen.bytes binaryObservation) binary "binary bytes remain exact"
    Expect.isNone (LocalOpen.text binaryObservation) "binary content is not mislabeled as UTF-8"

    let link = Path.Combine(work, "linked.txt")
    File.CreateSymbolicLink(link, textPath) |> ignore

    match
        LocalFileOpen.openPath
            limits
            authority
            work
            { path = "linked.txt"
              offset = 0L
              maximumBytes = None }
    with
    | Error { reason = LocalFileFailure.LinkNotAllowed } -> ()
    | outcome -> failtestf "detected link was not refused: %A" outcome

    let large = Array.init 1025 (fun index -> byte (index % 251))
    File.WriteAllBytes(Path.Combine(work, "large.bin"), large)

    let first =
        LocalFileOpen.openPath
            limits
            authority
            work
            { path = "large.bin"
              offset = 0L
              maximumBytes = None }
        |> requireOk "first range"

    let second =
        LocalFileOpen.openPath
            limits
            authority
            work
            { path = "large.bin"
              offset = LocalOpen.rangeEnd first
              maximumBytes = None }
        |> requireOk "second range"

    Expect.equal (LocalOpen.fileByteLength first) 1025L "the whole-file size remains visible"
    Expect.equal (LocalOpen.bytes first) large[..1023] "one physical read stays bounded"
    Expect.equal (LocalOpen.bytes second) large[1024..] "the continuation reaches the remaining bytes"
    Expect.equal (LocalOpen.rangeEnd second) 1025L "the final range reaches EOF"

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
        LocalAuthority.tryCreate root [ excluded ] |> requireOk "local authority"

    let request continuation =
        { path = "."
          mode = LocalSearchMode.Text
          query = "needle"
          continuation = continuation
          pageSize = 1 }

    use stopped = new CancellationTokenSource()
    stopped.Cancel()

    Expect.throwsT<OperationCanceledException>
        (fun () ->
            LocalFileSearch.search limits authority work (request None) stopped.Token
            |> ignore)
        "a cancelled caller stops the search before it reads the tree"

    let first =
        LocalFileSearch.search limits authority work (request None) CancellationToken.None
        |> requireOk "first search page"

    let firstHit = first |> LocalSearchPage.hits |> List.exactlyOne
    Expect.stringEnds (LocalSearchHit.path firstHit) "a.txt" "text hits use stable path order"
    Expect.equal (LocalSearchHit.line firstHit) (Some 1) "text search records the line"
    Expect.isFalse (LocalSearchPage.complete first) "skipped entries are explicit"
    Expect.equal (LocalSearchPage.skippedExcluded first) 1 "excluded descendants are not searched"
    Expect.equal (LocalSearchPage.skippedLinks first) 1 "links are not followed"
    Expect.equal (LocalSearchPage.skippedBinary first) 1 "binary text candidates are not searched"

    let cursor =
        LocalSearchPage.continuation first
        |> Option.defaultWith (fun () -> failtest "the first search page has no continuation")

    let second =
        LocalFileSearch.search limits authority work (request (Some cursor)) CancellationToken.None
        |> requireOk "second search page"

    let secondHit = second |> LocalSearchPage.hits |> List.exactlyOne
    Expect.stringEnds (LocalSearchHit.path secondHit) "b.txt" "the cursor reaches the next exact hit"
    Expect.isNone (LocalSearchPage.continuation second) "the final page closes pagination"

    let stableFirst =
        LocalFileSearch.search limits authority work (request None) CancellationToken.None
        |> requireOk "stable first page"

    File.WriteAllText(Path.Combine(work, "c.txt"), "needle later")

    let changedRequest =
        { (request None) with
            continuation = LocalSearchPage.continuation stableFirst }

    match LocalFileSearch.search limits authority work changedRequest CancellationToken.None with
    | Error { reason = LocalFileFailure.SnapshotChanged } -> ()
    | outcome -> failtestf "a changed search snapshot was not refused: %A" outcome

let ``apply_patch validates all work and exposes an indeterminate partial write`` () =
    let root = tempRoot ()
    let work = Path.Combine(root, "work")
    Directory.CreateDirectory work |> ignore

    let authority = LocalAuthority.tryCreate root [] |> requireOk "local authority"

    let firstPath = Path.Combine(work, "first.txt")
    let deletePath = Path.Combine(work, "delete.txt")
    File.WriteAllText(firstPath, "alpha beta\n")
    File.WriteAllText(deletePath, "remove\n")

    let firstBytes = File.ReadAllBytes firstPath
    let deleteBytes = File.ReadAllBytes deletePath

    let request =
        { changes =
            [ LocalPatchChange.Update(
                  "first.txt",
                  ContentDigest.compute firstBytes,
                  [ { offset = 6L
                      oldText = "beta"
                      newText = "BETA" } ]
              )
              LocalPatchChange.Create("created.txt", "created\n")
              LocalPatchChange.Delete("delete.txt", ContentDigest.compute deleteBytes) ] }

    match LocalFilePatch.applyPatch limits authority work request with
    | LocalPatchOutcome.Applied report ->
        Expect.equal (LocalPatchReport.confirmedPaths report |> List.length) 3 "every change is confirmed"
    | outcome -> failtestf "exact patch did not apply: %A" outcome

    Expect.equal (File.ReadAllText firstPath) "alpha BETA\n" "the exact byte-offset hunk is applied"
    Expect.equal (File.ReadAllText(Path.Combine(work, "created.txt"))) "created\n" "create is exact"
    Expect.isFalse (File.Exists deletePath) "delete is exact"

    let racePath = Path.Combine(work, "race.txt")
    File.WriteAllText(racePath, "original")

    let raceRequest =
        { changes =
            [ LocalPatchChange.Update(
                  "race.txt",
                  ContentDigest.compute (File.ReadAllBytes racePath),
                  [ { offset = 0L
                      oldText = "original"
                      newText = "ours" } ]
              ) ] }

    let raceHooks = { beforeCommit = fun _ -> File.WriteAllText(racePath, "external") }

    match LocalFilePatch.applyPatchWith raceHooks limits authority work raceRequest with
    | LocalPatchOutcome.Refused { reason = LocalFileFailure.SnapshotChanged } -> ()
    | outcome -> failtestf "a pre-write race did not refuse atomically: %A" outcome

    Expect.equal (File.ReadAllText racePath) "external" "the raced file is not overwritten"

    let partialOne = Path.Combine(work, "partial-one.txt")
    let partialTwo = Path.Combine(work, "partial-two.txt")
    File.WriteAllText(partialOne, "one")
    File.WriteAllText(partialTwo, "two")

    let partialRequest =
        { changes =
            [ LocalPatchChange.Update(
                  "partial-one.txt",
                  ContentDigest.compute (File.ReadAllBytes partialOne),
                  [ { offset = 0L
                      oldText = "one"
                      newText = "ONE" } ]
              )
              LocalPatchChange.Update(
                  "partial-two.txt",
                  ContentDigest.compute (File.ReadAllBytes partialTwo),
                  [ { offset = 0L
                      oldText = "two"
                      newText = "TWO" } ]
              ) ] }

    let partialHooks =
        { beforeCommit =
            fun index ->
                if index = 1 then
                    raise (IOException "injected second commit failure") }

    match LocalFilePatch.applyPatchWith partialHooks limits authority work partialRequest with
    | LocalPatchOutcome.Indeterminate report ->
        Expect.equal (LocalPatchReport.confirmedPaths report) [ partialOne ] "the first write is confirmed"
        Expect.equal (LocalPatchReport.unresolvedPaths report) [ partialTwo ] "the second stays unresolved"
    | outcome -> failtestf "partial writes were not reported as indeterminate: %A" outcome

    Expect.equal (File.ReadAllText partialOne) "ONE" "the confirmed first write remains visible"
    Expect.equal (File.ReadAllText partialTwo) "two" "the unresolved target was not claimed as written"

    let inspection =
        LocalFilePatch.inspectPatch limits authority work partialRequest
        |> requireOk "partial patch inspection"

    Expect.equal (LocalPatchInspection.state inspection) "mixed" "reconciliation preserves mixed evidence"

    Expect.equal
        (LocalPatchInspection.items inspection |> List.map snd)
        [ LocalPatchObservedState.Intended; LocalPatchObservedState.Original ]
        "reconciliation identifies the exact intended and original values"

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
        let authority = LocalAuthority.tryCreate work [] |> requireOk "authority"
        Directory.Move(granted, Path.Combine(root, "original"))
        Directory.CreateSymbolicLink(granted, outside) |> ignore

        try
            Expect.equal
                (LocalAuthority.tryCreate work [])
                (Error LocalAuthorityFailure.RootIsLink)
                "new grants reject linked roots and ancestors"

            match
                LocalFileOpen.openPath
                    limits
                    authority
                    work
                    { path = "note.txt"
                      offset = 0L
                      maximumBytes = None }
            with
            | Error { reason = LocalFileFailure.LinkNotAllowed } -> ()
            | result -> failtestf "retained authority followed a replaced directory: %A" result
        finally
            Directory.Delete granted
            Directory.Delete(root, true)

let ``text search stops at the hit limit without allocating every matching line`` () =
    let root = tempRoot ()

    try
        let limits =
            LocalFileLimits.tryCreate 4096L 262_144L 10_000 16_777_216L 2048 128 512L 32 128 4_194_304L
            |> requireOk "limits"

        let authority = LocalAuthority.tryCreate root [] |> requireOk "authority"
        let path = Path.Combine(root, "dense.txt")

        let request =
            { path = "."
              mode = LocalSearchMode.Text
              query = "x"
              continuation = None
              pageSize = 128 }

        File.WriteAllText(path, String.replicate 2048 "x\n")

        LocalFileSearch.search limits authority root request CancellationToken.None
        |> requireOk "exact hit limit"
        |> ignore

        File.WriteAllText(path, String.replicate 131072 "x\n")
        let before = GC.GetAllocatedBytesForCurrentThread()

        let result =
            LocalFileSearch.search limits authority root request CancellationToken.None

        let allocated = GC.GetAllocatedBytesForCurrentThread() - before

        match result with
        | Error { reason = LocalFileFailure.LimitExceeded } -> ()
        | value -> failtestf "Expected the hit limit, got %A" value

        Expect.isLessThan allocated (8L * 1024L * 1024L) "bounded search avoids materializing 131072 hits"

        File.WriteAllText(path, "猫x\r\nempty\nleft\rx\n")

        let hits =
            LocalFileSearch.search limits authority root request CancellationToken.None
            |> requireOk "line endings"
            |> LocalSearchPage.hits

        Expect.equal (hits |> List.map LocalSearchHit.line) [ Some 1; Some 3 ] "LF and CRLF retain line numbers"

        Expect.equal
            (hits |> List.map LocalSearchHit.byteColumn)
            [ Some 4L; Some 6L ]
            "columns count UTF-8 bytes and literal CR"
    finally
        Directory.Delete(root, true)

let ``protected authority roots remain read only`` () =
    let root = tempRoot ()

    try
        for name in [ ".git"; ".GIT"; ".galatea"; ".GALATEA" ] do
            let directory = Path.Combine(root, name)
            Directory.CreateDirectory directory |> ignore
            let path = Path.Combine(directory, "existing.txt")
            File.WriteAllText(path, "original")

            let authority =
                LocalAuthority.tryCreate directory [] |> requireOk "narrow authority"

            let observed =
                LocalFileOpen.openPath
                    limits
                    authority
                    directory
                    { path = path
                      offset = 0L
                      maximumBytes = None }
                |> requireOk "protected files remain readable"

            let digest = LocalOpen.bytes observed |> ContentDigest.compute

            for change in
                [ LocalPatchChange.Create(Path.Combine(directory, "new.txt"), "new")
                  LocalPatchChange.Delete(path, digest)
                  LocalPatchChange.Update(
                      path,
                      digest,
                      [ { offset = 0L
                          oldText = "original"
                          newText = "changed" } ]
                  ) ] do
                match LocalFilePatch.applyPatch limits authority directory { changes = [ change ] } with
                | LocalPatchOutcome.Refused { reason = LocalFileFailure.Excluded } -> ()
                | result -> failtestf "Protected authority %s was not refused: %A" name result

            Expect.equal (File.ReadAllText path) "original" "protected contents are unchanged"
            Expect.isFalse (File.Exists(Path.Combine(directory, "new.txt"))) "no file was created"

        let notes = Path.Combine(root, ".galatea", "notes")
        Directory.CreateDirectory notes |> ignore

        let authority =
            LocalAuthority.tryCreate notes [] |> requireOk "separate notes authority"

        match
            LocalFilePatch.applyPatch
                limits
                authority
                notes
                { changes = [ LocalPatchChange.Create("plan.md", "next step") ] }
        with
        | LocalPatchOutcome.Applied _ ->
            Expect.equal
                (File.ReadAllText(Path.Combine(notes, "plan.md")))
                "next step"
                "application notes remain writable"
        | outcome -> failtestf "Separately authorized notes were refused: %A" outcome
    finally
        Directory.Delete(root, true)

let tests =
    testList
        "Galatea.App.LocalFileToolTests"
        [ testList
              "integration"
              [ testCase "protected authority roots remain read only" ``protected authority roots remain read only``
                testCase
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
                    ``search is ordered paginated and refuses a changed snapshot``
                testCase
                    "apply_patch validates all work and exposes an indeterminate partial write"
                    ``apply_patch validates all work and exposes an indeterminate partial write`` ] ]
