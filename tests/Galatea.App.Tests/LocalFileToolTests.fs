module Galatea.App.LocalFileToolTests

open System
open System.IO
open System.Text.Json
open System.Threading
open Expecto
open Galatea.App
open Galatea.Core
open Galatea.Runtime
open Microsoft.Data.Sqlite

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

let ``open captures exact bytes and refuses detected aliases and overflow`` () =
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
        LocalFiles.openPath limits authority work "note.txt"
        |> requireOk "text observation"

    File.WriteAllText(textPath, "after")

    Expect.equal (LocalOpen.bytes observed) (Text.Encoding.UTF8.GetBytes "before") "the observation owns its bytes"

    Expect.equal (LocalOpen.mediaType observed) "text/plain; charset=utf-8" "strict UTF-8 is text"
    Expect.isSome (LocalOpen.text observed) "strict UTF-8 has an exact text view"

    let binaryPath = Path.Combine(work, "value.bin")
    let binary = [| 0uy; 255uy; 1uy |]
    File.WriteAllBytes(binaryPath, binary)

    let binaryObservation =
        LocalFiles.openPath limits authority work "value.bin"
        |> requireOk "binary observation"

    Expect.equal (LocalOpen.bytes binaryObservation) binary "binary bytes remain exact"
    Expect.isNone (LocalOpen.text binaryObservation) "binary content is not mislabeled as UTF-8"

    let link = Path.Combine(work, "linked.txt")
    File.CreateSymbolicLink(link, textPath) |> ignore

    match LocalFiles.openPath limits authority work "linked.txt" with
    | Error { reason = LocalFileFailure.LinkNotAllowed } -> ()
    | outcome -> failtestf "detected link was not refused: %A" outcome

    File.WriteAllBytes(Path.Combine(work, "large.bin"), Array.zeroCreate 1025)

    match LocalFiles.openPath limits authority work "large.bin" with
    | Error { reason = LocalFileFailure.LimitExceeded } -> ()
    | outcome -> failtestf "oversized open was not refused: %A" outcome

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

let ``apply_patch validates all work and exposes partial uncertainty`` () =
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
    | LocalPatchOutcome.Uncertain report ->
        Expect.equal (LocalPatchReport.confirmedPaths report) [ partialOne ] "the first write is confirmed"
        Expect.equal (LocalPatchReport.unresolvedPaths report) [ partialTwo ] "the second stays unresolved"
    | outcome -> failtestf "partial writes were not reported as uncertain: %A" outcome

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

let private targetContentLimits: ContentLimits =
    { maxParts = 8
      maxInlineUtf8Bytes = 16_384L
      maxReferencedBytes = 65_536L
      maxPreviewUtf8Bytes = 1024L }

let private targetStateLimits =
    StateLimits.tryCreate targetContentLimits { maxGoals = 8; maxMemoryItems = 8 } 8
    |> requireOk "state limits"

let private targetAdmissionLimits =
    AdmissionLimits.tryCreate targetContentLimits 16 8 10_000_000L 100_000L
    |> requireOk "admission limits"

let private targetThreadLimits =
    ThreadLimits.tryCreate 4096L 10_000_000L |> requireOk "thread limits"

let private resourceLimit maximum protectedUnits =
    ResourceLimit.tryCreate maximum protectedUnits |> requireOk "resource limit"

let private modelResources =
    ModelResourceLimits.tryCreate
        (resourceLimit 100_000_000L 1_000_000L)
        (resourceLimit 3_600_000L 600_000L)
        (resourceLimit 100L 16L)
        (resourceLimit 100_000_000L 1_000_000L)
        60_000L
        100_000L
        8L
    |> requireOk "model resources"

let private actionResources =
    ActionResourceLimits.tryCreate
        (resourceLimit 100_000_000L 1_000_000L)
        (resourceLimit 3_600_000L 600_000L)
        (resourceLimit 100L 16L)
        (resourceLimit 100_000_000L 1_000_000L)
        60_000L
        100_000L
    |> requireOk "action resources"

let private localAttemptLimits =
    ActionAttemptLimits.tryCreate 8192L 4096L 2L 1L
    |> requireOk "action attempt limits"

let private localReservation =
    ActionReservation.tryCreate 65_536L 16_384L 16_384L
    |> requireOk "action reservation"

let private exact maximum value =
    ExactText.tryCreate maximum value |> requireOk "exact text"

let private nonBlank value =
    exact 4096L value |> NonBlankText.tryCreate |> requireOk "non-blank text"

let private targetContent value =
    [ AgentContent.Text(exact targetContentLimits.maxInlineUtf8Bytes value) ]
    |> StateContent.tryCreate targetContentLimits
    |> requireOk "state content"

let private createTargetAgent directory workingDirectory =
    let creation: AgentCreation =
        { seed = exact 4096L "Be exact."
          seedSource = nonBlank "/agent/seed.md"
          defaultWorkingDirectory = nonBlank workingDirectory
          createdAt = Instant 1L
          contentLimits = targetContentLimits }

    Agent.create directory creation |> requireOk "agent creation"

let private inputSource =
    EventSource.tryCreate "test-ingress" "local-tools" None
    |> requireOk "event source"

let private admitTargetInput agent =
    let occurrence: EventOccurrence =
        { upstreamIdentity = UpstreamIdentity.tryCreate "local-tool-input" |> requireOk "upstream identity"
          thread = Agent.defaultThread agent
          source = inputSource
          kind = EventKind.Input
          content = [ AgentContent.Text(exact 4096L "inspect the file") ]
          admittedAt = Instant 10L }

    Admission.admit targetAdmissionLimits agent occurrence
    |> requireOk "event admission"
    |> AdmissionResult.event

let private contract name registry =
    ToolRegistry.publications registry
    |> List.find (fun publication ->
        publication
        |> ToolPublication.contract
        |> ToolContractKey.name
        |> NonBlankText.text
        |> ExactText.value
        |> fun value -> String.Equals(value, name, StringComparison.Ordinal))
    |> ToolPublication.contract

let private targetContext agent registry event =
    let pending =
        State.readPending targetStateLimits agent (AgentEvent.id event)
        |> requireOk "pending state"

    let capabilities =
        ToolRegistry.capabilities registry
        |> ContextCapabilities.create Revision.initial

    let required =
        RequiredContextItem.create
            (RequiredContextRef.Limit(ProposalItemName.tryCreate "local-tool-limit" |> requireOk "limit name"))
            Revision.initial
            (targetContent "local work is bounded")

    let policy =
        SelectionPolicy.tryCreate
            (nonBlank "ordered local context")
            [ CandidateKind.Goal; CandidateKind.History; CandidateKind.Memory ]
        |> requireOk "selection policy"

    let emptyPage kind =
        CandidatePage.tryCreate 0 kind [] None |> requireOk "empty page"

    let request =
        ContextRequest.tryCreate
            1
            (targetContent "make one local observation")
            (targetContent "return one unconditional tool action")
            (PendingState.thread pending)
            (PendingState.views pending)
            (PendingState.event pending)
            capabilities
            [ required ]
            policy
            [ emptyPage CandidateKind.Goal
              emptyPage CandidateKind.History
              emptyPage CandidateKind.Memory ]
        |> requireOk "context request"

    ContextCapacity.tryCreate 1_000_000L 200_000L 100_000L 100_000L 32
    |> requireOk "context capacity"
    |> fun capacity -> Context.build capacity request
    |> requireOk "model context"

let private commitLocalAction agent registry event tool input =
    let call =
        ModelCall.record
            targetStateLimits
            (ModelCallCapacity.tryCreate 10_000_000L modelResources
             |> requireOk "model-call capacity")
            agent
            (Instant 11L)
            (targetContext agent registry event)
        |> requireOk "model call"
        |> ModelCallRecord.call

    let proposal =
        Proposal.tryCreate
            { maxStateChanges = 0; maxActions = 1 }
            []
            [ ToolRequest.create tool (targetContent input) |> ActionIntent.ToolCall ]
        |> requireOk "proposal"

    TransitionCommit.commit targetStateLimits (Instant 12L) call proposal
    |> requireOk "transition commit"
    |> ValidatedTransition.actions
    |> List.exactlyOne
    |> ValidatedAction.id

let private acquire agent =
    Dispatcher.acquire
        agent
        (DispatcherOwner.tryCreate "local-tool-test" |> requireOk "dispatcher owner")
        CancellationToken.None
    |> fun work -> work.GetAwaiter().GetResult()
    |> requireOk "dispatcher acquisition"

let private pendingOperationEvent agent =
    let builder = SqliteConnectionStringBuilder()
    builder.DataSource <- Store.databasePath (Agent.store agent)
    builder.Mode <- SqliteOpenMode.ReadOnly
    builder.Pooling <- false
    use connection = new SqliteConnection(builder.ToString())
    connection.Open()
    use command = connection.CreateCommand()

    command.CommandText <-
        "SELECT event_id FROM events WHERE kind = 'operation_change' AND status = 'pending' ORDER BY admission_position LIMIT 1;"

    let eventId =
        match command.ExecuteScalar() with
        | :? string as value -> EventId.tryParse value |> requireOk "operation event identity"
        | _ -> failtest "local tool did not create an operation event"

    State.readPending targetStateLimits agent eventId
    |> requireOk "operation event"
    |> PendingState.event

let ``target local tools use the committed working directory and generic lifecycle`` () =
    let root = tempRoot ()
    let first = Path.Combine(root, "first")
    let second = Path.Combine(root, "second")
    Directory.CreateDirectory first |> ignore
    Directory.CreateDirectory second |> ignore
    File.WriteAllText(Path.Combine(first, "value.txt"), "from-first")
    let binary = [| 0uy; 255uy; 1uy |]
    File.WriteAllBytes(Path.Combine(first, "value.bin"), binary)
    File.WriteAllText(Path.Combine(second, "value.txt"), "from-second")
    File.WriteAllBytes(Path.Combine(second, "value.bin"), binary)
    let agentDirectory = Path.Combine(tempRoot (), "agent")
    let agent = createTargetAgent agentDirectory first

    let localAuthority =
        LocalAuthority.tryCreate root [ agentDirectory ] |> requireOk "local authority"

    let registrations =
        LocalTools.create
            limits
            targetStateLimits
            localAuthority
            agent
            localAttemptLimits
            actionResources
            localReservation
        |> requireOk "local registrations"

    let registry =
        ToolRegistry.tryCreate
            (ToolPublicationLimits.tryCreate 1024L 16_384L |> requireOk "publication limits")
            3
            registrations
        |> requireOk "local registry"

    Expect.equal (ToolRegistry.publications registry |> List.length) 3 "all baseline local file tools publish"

    ToolRegistry.publications registry
    |> List.iter (fun publication ->
        Expect.stringContains
            (publication |> ToolPublication.description |> ExactText.value)
            "UNCONFINED"
            "each local tool states its execution mode")

    let policy name =
        let key = contract name registry

        ToolRegistry.resolve key registry
        |> Option.defaultWith (fun () -> failtestf "%s has no binding" name)
        |> ToolBinding.contract
        |> ToolContract.policy

    Expect.equal (policy "open" |> ToolPolicy.effect) ActionEffectKind.ReadOnly "open is host-owned read-only policy"

    Expect.equal
        (policy "apply_patch" |> ToolPolicy.effect)
        ActionEffectKind.Mutating
        "apply_patch is host-owned mutating policy"

    Expect.isTrue
        (policy "apply_patch" |> ToolPolicy.conflicts |> ConflictScope.isBroad)
        "input-dependent external paths keep a broad conflict scope"

    Expect.equal
        (policy "apply_patch" |> ToolPolicy.recovery)
        RecoveryRule.ReconcileOnly
        "an uncertain patch is never repeated"

    let openContract = contract "open" registry

    let action =
        commitLocalAction agent registry (admitTargetInput agent) openContract "{\"path\":\"value.txt\"}"

    Thread.setWorkingDirectory targetThreadLimits agent (Agent.defaultThread agent) second
    |> requireOk "working-directory change"
    |> ignore

    Expect.equal
        (Operations.openWorkingDirectory agent action
         |> requireOk "action working directory"
         |> NonBlankText.text
         |> ExactText.value)
        first
        "the committed action keeps its original working directory"

    AuthorityGate.setRestriction
        agent
        LocalTools.authority
        RestrictionDecision.Allowed
        (contentDigest (Text.Encoding.UTF8.GetBytes "local-policy"))
        (Instant 20L)
    |> requireOk "local authority restriction"
    |> ignore

    let dispatcher = acquire agent

    try
        let binding =
            ToolRegistry.resolve openContract registry
            |> Option.defaultWith (fun () -> failtest "open has no binding")

        let result =
            ToolDispatch.execute
                targetContentLimits
                (fun () -> Instant 21L)
                dispatcher
                binding
                action
                CancellationToken.None
            |> fun work -> work.GetAwaiter().GetResult()
            |> requireOk "open dispatch"

        Expect.equal
            (result |> ToolDispatchResult.state |> ActionState.invocation)
            (Some InvocationOutcome.Returned)
            "open settles through the generic action lifecycle"

        let openEvent = pendingOperationEvent agent

        match AgentEvent.content openEvent with
        | [ AgentContent.Text metadata; AgentContent.Text body ] ->
            use document = JsonDocument.Parse(ExactText.value metadata)
            Expect.equal (document.RootElement.GetProperty("mode").GetString()) "unconfined" "result mode is honest"
            Expect.equal (ExactText.value body) "from-first" "dispatch uses the recorded directory, not the later one"
        | content -> failtestf "unexpected open result content: %A" content

        let binaryAction =
            commitLocalAction agent registry openEvent openContract "{\"path\":\"value.bin\"}"

        ToolDispatch.execute
            targetContentLimits
            (fun () -> Instant 22L)
            dispatcher
            binding
            binaryAction
            CancellationToken.None
        |> fun work -> work.GetAwaiter().GetResult()
        |> requireOk "binary open dispatch"
        |> ignore

        let binaryEvent = pendingOperationEvent agent

        match AgentEvent.content binaryEvent with
        | [ AgentContent.Text metadata; AgentContent.Reference reference ] ->
            use document = JsonDocument.Parse(ExactText.value metadata)

            Expect.equal
                (document.RootElement.GetProperty("delivery").GetString())
                "content_ref"
                "binary bytes use an exact retained reference"

            Expect.equal
                (Content.read targetContentLimits.maxReferencedBytes (Agent.store agent) reference
                 |> requireOk "retained binary content")
                binary
                "the retained reference resolves to the observed bytes"
        | content -> failtestf "unexpected binary open result content: %A" content

        let searchContract = contract "search" registry

        let searchAction =
            commitLocalAction
                agent
                registry
                binaryEvent
                searchContract
                "{\"mode\":\"paths\",\"query\":\"value\",\"page_size\":1}"

        let searchBinding =
            ToolRegistry.resolve searchContract registry
            |> Option.defaultWith (fun () -> failtest "search has no binding")

        ToolDispatch.execute
            targetContentLimits
            (fun () -> Instant 23L)
            dispatcher
            searchBinding
            searchAction
            CancellationToken.None
        |> fun work -> work.GetAwaiter().GetResult()
        |> requireOk "search dispatch"
        |> ignore

        let searchEvent = pendingOperationEvent agent

        match AgentEvent.content searchEvent with
        | [ AgentContent.Text value ] ->
            use document = JsonDocument.Parse(ExactText.value value)
            Expect.equal (document.RootElement.GetProperty("hits").GetArrayLength()) 1 "search returns its bounded page"
        | content -> failtestf "unexpected search result content: %A" content

        Thread.setWorkingDirectory targetThreadLimits agent (Agent.defaultThread agent) first
        |> requireOk "restore working directory"
        |> ignore

        let patchContract = contract "apply_patch" registry

        let expected =
            File.ReadAllBytes(Path.Combine(first, "value.txt"))
            |> contentDigest
            |> ContentDigest.toText

        let patchInput =
            sprintf
                "{\"changes\":[{\"operation\":\"update\",\"path\":\"value.txt\",\"expected_digest\":\"%s\",\"hunks\":[{\"offset\":0,\"old\":\"from-first\",\"new\":\"patched\"}]}]}"
                expected

        let patchAction =
            commitLocalAction agent registry searchEvent patchContract patchInput

        let patchBinding =
            ToolRegistry.resolve patchContract registry
            |> Option.defaultWith (fun () -> failtest "apply_patch has no binding")

        let patchDispatch =
            ToolDispatch.execute
                targetContentLimits
                (fun () -> Instant 24L)
                dispatcher
                patchBinding
                patchAction
                CancellationToken.None
            |> fun work -> work.GetAwaiter().GetResult()
            |> requireOk "patch dispatch"

        Expect.equal
            (patchDispatch |> ToolDispatchResult.state |> ActionState.invocation)
            (Some InvocationOutcome.Returned)
            "apply_patch settles through the generic action lifecycle"

        Expect.equal
            (File.ReadAllText(Path.Combine(first, "value.txt")))
            "patched"
            "the committed patch effect is exact"
    finally
        Dispatcher.fence dispatcher
        |> fun work -> work.GetAwaiter().GetResult()
        |> requireOk "dispatcher fence"

let tests =
    testList
        "Galatea.App.LocalFileToolTests"
        [ testList
              "integration"
              [ testCase
                    "open captures exact bytes and refuses detected aliases and overflow"
                    ``open captures exact bytes and refuses detected aliases and overflow``
                testCase
                    "search is ordered paginated and refuses a changed snapshot"
                    ``search is ordered paginated and refuses a changed snapshot``
                testCase
                    "apply_patch validates all work and exposes partial uncertainty"
                    ``apply_patch validates all work and exposes partial uncertainty``
                testCase
                    "target local tools use the committed working directory and generic lifecycle"
                    ``target local tools use the committed working directory and generic lifecycle`` ] ]
