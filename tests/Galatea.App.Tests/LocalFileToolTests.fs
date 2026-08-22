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
        LocalFiles.openPath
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
        LocalFiles.openPath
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
        LocalFiles.openPath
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
        LocalFiles.openPath
            limits
            authority
            work
            { path = "large.bin"
              offset = 0L
              maximumBytes = None }
        |> requireOk "first range"

    let second =
        LocalFiles.openPath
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

    let first =
        LocalFiles.search limits authority work (request None)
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
        LocalFiles.search limits authority work (request (Some cursor))
        |> requireOk "second search page"

    let secondHit = second |> LocalSearchPage.hits |> List.exactlyOne
    Expect.stringEnds (LocalSearchHit.path secondHit) "b.txt" "the cursor reaches the next exact hit"
    Expect.isNone (LocalSearchPage.continuation second) "the final page closes pagination"

    let stableFirst =
        LocalFiles.search limits authority work (request None)
        |> requireOk "stable first page"

    File.WriteAllText(Path.Combine(work, "c.txt"), "needle later")

    let changedRequest =
        { (request None) with
            continuation = LocalSearchPage.continuation stableFirst }

    match LocalFiles.search limits authority work changedRequest with
    | Error { reason = LocalFileFailure.SnapshotChanged } -> ()
    | outcome -> failtestf "a changed search snapshot was not refused: %A" outcome

let private contentDigest bytes =
    ContentDigest.compute 65_536L bytes |> requireOk "content digest"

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
                  contentDigest firstBytes,
                  [ { offset = 6L
                      oldText = "beta"
                      newText = "BETA" } ]
              )
              LocalPatchChange.Create("created.txt", "created\n")
              LocalPatchChange.Delete("delete.txt", contentDigest deleteBytes) ] }

    match LocalFiles.applyPatch limits authority work request with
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
                  contentDigest (File.ReadAllBytes racePath),
                  [ { offset = 0L
                      oldText = "original"
                      newText = "ours" } ]
              ) ] }

    let raceHooks = { beforeCommit = fun _ -> File.WriteAllText(racePath, "external") }

    match LocalFiles.applyPatchWith raceHooks limits authority work raceRequest with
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
                  contentDigest (File.ReadAllBytes partialOne),
                  [ { offset = 0L
                      oldText = "one"
                      newText = "ONE" } ]
              )
              LocalPatchChange.Update(
                  "partial-two.txt",
                  contentDigest (File.ReadAllBytes partialTwo),
                  [ { offset = 0L
                      oldText = "two"
                      newText = "TWO" } ]
              ) ] }

    let partialHooks =
        { beforeCommit =
            fun index ->
                if index = 1 then
                    raise (IOException "injected second commit failure") }

    match LocalFiles.applyPatchWith partialHooks limits authority work partialRequest with
    | LocalPatchOutcome.Indeterminate report ->
        Expect.equal (LocalPatchReport.confirmedPaths report) [ partialOne ] "the first write is confirmed"
        Expect.equal (LocalPatchReport.unresolvedPaths report) [ partialTwo ] "the second stays unresolved"
    | outcome -> failtestf "partial writes were not reported as indeterminate: %A" outcome

    Expect.equal (File.ReadAllText partialOne) "ONE" "the confirmed first write remains visible"
    Expect.equal (File.ReadAllText partialTwo) "two" "the unresolved target was not claimed as written"

    let inspection =
        LocalFiles.inspectPatch limits authority work partialRequest
        |> requireOk "partial patch inspection"

    Expect.equal (LocalPatchInspection.state inspection) "mixed" "reconciliation preserves mixed evidence"

    Expect.equal
        (LocalPatchInspection.items inspection |> List.map snd)
        [ LocalPatchObservedState.Intended; LocalPatchObservedState.Original ]
        "reconciliation identifies the exact intended and original values"

let ``local tools use the working directory committed with the call`` () =
    let root = tempRoot ()
    let first = Path.Combine(root, "first")
    let second = Path.Combine(root, "second")
    let storeDirectory = Path.Combine(root, "agent-store")
    Directory.CreateDirectory first |> ignore
    Directory.CreateDirectory second |> ignore
    File.WriteAllText(Path.Combine(first, "value.txt"), "from-first")
    File.WriteAllText(Path.Combine(second, "value.txt"), "from-second")

    let resolved =
        LimitWiring.resolveLimits HostConfig.defaults |> requireOk "resolved limits"

    let exact maximum value =
        ExactText.tryCreate maximum value |> requireOk "exact text"

    let stateContent value =
        AgentContent.tryCreate resolved.content [ ContentPart.Text(exact resolved.content.maxInlineUtf8Bytes value) ]
        |> requireOk "state content"

    let workingDirectory value =
        exact 16_384L value |> NonBlankText.tryCreate |> requireOk "working directory"

    use store =
        AgentSession.create
            storeDirectory
            (exact resolved.content.maxInlineUtf8Bytes "seed")
            (workingDirectory first)
            (Instant 1L)
            resolved.content
        |> requireOk "agent store"

    let authority =
        LocalAuthority.tryCreate root [ storeDirectory ] |> requireOk "local authority"

    let mutable now = 10L

    let clock () =
        now <- now + 1L
        now

    let registrations =
        LocalTools.create limits resolved.content authority clock store
        |> requireOk "local tools"

    let registry =
        ToolRegistry.tryCreate 3 resolved.maximumToolDescriptionBytes resolved.maximumToolSchemaBytes registrations
        |> requireOk "tool registry"

    let openContract =
        ToolRegistry.publications registry
        |> List.find (fun publication ->
            publication
            |> ToolPublication.contract
            |> ToolContractKey.name
            |> NonBlankText.text
            |> ExactText.value
            |> (=) "open")
        |> ToolPublication.contract

    let state = AgentSession.read resolved.currentViews store |> requireOk "state"

    let thread = AgentState.defaultThread state

    let eventId =
        EventId.derive [ "local-tools"; Guid.NewGuid().ToString("N") ]
        |> requireOk "event id"

    let source = EventSource.tryCreate "test" "input" None |> requireOk "event source"

    AgentInbox.admit
        resolved.content
        resolved.work
        store
        eventId
        thread
        source
        EventKind.Input
        (stateContent "open value.txt" |> AgentContent.content)
        (clock ())
    |> requireOk "admit event"
    |> ignore

    let capabilities =
        DecisionPermissions.tryCreate 1 [ DecisionPermission.Call(Capability.Tool openContract) ]
        |> requireOk "capabilities"

    let contextSettings: AgentContextSettings =
        { contentLimits = resolved.content
          maximumUtf8Bytes = resolved.maximumContextUtf8Bytes
          maximumHistoryFacts = resolved.maximumHistoryFacts
          decisionLimits = resolved.decision
          instruction = stateContent "decide"
          decisionFormat = stateContent "return a decision"
          permissions = capabilities
          capabilityFingerprints =
            Map.ofList
                [ Capability.Tool openContract,
                  (ToolRegistry.resolve openContract registry
                   |> Option.defaultWith (fun () -> failtest "open adapter is missing"))
                      .fingerprint ] }

    let mutable modelCalls = 0

    let model: ModelAdapter =
        { adapter = "test-model"
          decide =
            fun _ _ _ ->
                modelCalls <- modelCalls + 1

                let calls =
                    if modelCalls = 1 then
                        [ CapabilityCall.Tool(ToolRequest.create openContract (stateContent "{\"path\":\"value.txt\"}")) ]
                    else
                        []

                Decision.tryCreate resolved.decision [] calls None
                |> requireOk "decision"
                |> fun decision ->
                    CallOutcome.Returned
                        { decision = decision
                          evidence = stateContent "test evidence" }
                |> System.Threading.Tasks.Task.FromResult }

    let settings: AgentLoopSettings =
        { contentLimits = resolved.content
          viewLimits = resolved.currentViews
          workLimits = resolved.work
          decisionBlocker = None
          modelAttemptTimeout = TimeSpan.FromMinutes 1.0
          operationAttemptTimeout = TimeSpan.FromMinutes 1.0
          clock = clock
          buildContext =
            fun current event -> AgentContext.build contextSettings store current event |> Result.mapError string
          model = model
          resolveCapability =
            function
            | CapabilityCall.Tool request -> ToolRegistry.resolve (ToolRequest.contract request) registry
            | _ -> None }

    AgentLoop.advance settings store CancellationToken.None
    |> _.GetAwaiter().GetResult()
    |> requireOk "model step"
    |> ignore

    AgentSession.setWorkingDirectory thread (workingDirectory second) store
    |> requireOk "change working directory"
    |> ignore

    AgentLoop.advance settings store CancellationToken.None
    |> _.GetAwaiter().GetResult()
    |> requireOk "tool step"
    |> ignore

    AgentLoop.advance settings store CancellationToken.None
    |> _.GetAwaiter().GetResult()
    |> requireOk "result step"
    |> ignore

    let history =
        AgentHistory.read resolved.content 16 (AgentState.agent state) thread store
        |> requireOk "history"

    let observed =
        history.items
        |> List.choose (fun candidate ->
            match
                HistoryCandidate.kind candidate, HistoryCandidate.detail candidate, HistoryCandidate.source candidate
            with
            | HistoryCandidateKind.Result, HistoryDetail.Available content, HistorySource.Operation operationId when
                AgentStore.readOperation store (OperationId.toText operationId)
                |> requireOk "result operation"
                |> _.kind
                <> OperationKind.Model
                ->
                Some content
            | _ -> None)
        |> List.last

    match AgentContent.content observed with
    | [ ContentPart.Text _; ContentPart.Text body ] ->
        Expect.equal (ExactText.value body) "from-first" "the call uses its immutable model context"
    | content -> failtestf "unexpected open result: %A" content

let tests =
    testList
        "Galatea.App.LocalFileToolTests"
        [ testList
              "integration"
              [ testCase
                    "open reads successive exact ranges of a large file"
                    ``open reads successive exact ranges of a large file``
                testCase
                    "search is ordered paginated and refuses a changed snapshot"
                    ``search is ordered paginated and refuses a changed snapshot``
                testCase
                    "apply_patch validates all work and exposes an indeterminate partial write"
                    ``apply_patch validates all work and exposes an indeterminate partial write``
                testCase
                    "local tools use the working directory committed with the call"
                    ``local tools use the working directory committed with the call`` ] ]
