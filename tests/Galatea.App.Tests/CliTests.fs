module Galatea.App.CliTests

open System
open System.Globalization
open System.IO
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.App
open Galatea.Core
open Galatea.Runtime
open Microsoft.Data.Sqlite

let private requireOk label =
    function
    | Ok value -> value
    | Error error -> failtestf "%s failed: %A" label error

let private contentLimits: ContentLimits =
    { maxParts = 8
      maxInlineUtf8Bytes = 16_384L
      maxReferencedBytes = 1024L * 1024L
      maxPreviewUtf8Bytes = 1024L }

let private viewLimits: CurrentViewLimits = { maxGoals = 8; maxMemoryItems = 8 }

let private stateLimits =
    StateLimits.tryCreate contentLimits viewLimits 8 |> requireOk "state limits"

let private threadLimits =
    ThreadLimits.tryCreate 4096L 10_000_000L |> requireOk "thread limits"

let private admissionLimits =
    AdmissionLimits.tryCreate contentLimits 16 16 10_000_000L 100_000L
    |> requireOk "admission limits"

let private resourceLimit maximum protectedUnits =
    ResourceLimit.tryCreate maximum protectedUnits |> requireOk "resource limit"

let private digest value =
    ContentDigest.tryParse (String.replicate 64 value) |> requireOk "content digest"

let private modelResourceLimits =
    ModelResourceLimits.tryCreate
        (resourceLimit 100_000_000L 1_000_000L)
        (resourceLimit 3_600_000L 600_000L)
        (resourceLimit 100L 16L)
        (resourceLimit 100_000_000L 1_000_000L)
        60_000L
        100_000L
        16L
    |> requireOk "model resource limits"

let private callCapacity =
    ModelCallCapacity.tryCreate 10_000_000L modelResourceLimits
    |> requireOk "model-call capacity"

let private loopLimits =
    LoopLimits.tryCreate stateLimits callCapacity 100_000L 1024L
    |> requireOk "loop limits"

let private actionResourceLimits =
    ActionResourceLimits.tryCreate
        (resourceLimit 100_000_000L 1_000_000L)
        (resourceLimit 3_600_000L 600_000L)
        (resourceLimit 100L 16L)
        (resourceLimit 100_000_000L 1_000_000L)
        60_000L
        100_000L
    |> requireOk "action resource limits"

let private outputPolicyDigest = digest "e"

let private outputPolicy =
    let binding =
        ActionBinding.tryCreate "console" (digest "d") "test-output" "test-output-credential"
        |> requireOk "output binding"

    let attempts =
        ActionAttemptLimits.tryCreate 4096L 0L 0L 0L
        |> requireOk "output attempt limits"

    let reservation =
        ActionReservation.tryCreate 8192L 8192L 0L |> requireOk "output reservation"

    OutputPolicy.tryCreate binding attempts actionResourceLimits reservation
    |> requireOk "output policy"

let private reminderLimits =
    ReminderLimits.tryCreate admissionLimits 8 4096L |> requireOk "reminder limits"

let private schedulerLimits =
    SchedulerLimits.tryCreate 64 4096L |> requireOk "scheduler limits"

let private workLimits = WorkLimits.tryCreate 64 |> requireOk "work limits"

let private contextSelectionLimits =
    ContextSelectionLimits.tryCreate 16 |> requireOk "context selection limits"

let private collectionLimits =
    ContentCollectionLimits.tryCreate 32 32 128
    |> requireOk "content collection limits"

let private exact maximum value =
    ExactText.tryCreate maximum value |> requireOk "exact text"

let private content value =
    [ AgentContent.Text(exact contentLimits.maxInlineUtf8Bytes value) ]
    |> StateContent.tryCreate contentLimits
    |> requireOk "state content"

let private name value =
    ProposalItemName.tryCreate value |> requireOk "proposal item name"

let private binding =
    ModelBinding.tryCreate "fake" "test" "scripted" "in-process" "test-credential"
    |> requireOk "model binding"

let private replyProposal text =
    Proposal.tryCreate { maxStateChanges = 4; maxActions = 2 } [] [ ActionIntent.Reply(content text) ]
    |> requireOk "reply proposal"

let private quietProposal =
    Proposal.tryCreate { maxStateChanges = 4; maxActions = 2 } [] []
    |> requireOk "quiet proposal"

let private toolProposal contract =
    Proposal.tryCreate
        { maxStateChanges = 4; maxActions = 2 }
        []
        [ ToolRequest.create contract (content "tool-input") |> ActionIntent.ToolCall ]
    |> requireOk "tool proposal"

let private eventText event =
    event
    |> AgentEvent.content
    |> List.choose (function
        | AgentContent.Text text -> Some(ExactText.value text)
        | _ -> None)
    |> String.concat "\n"

let private runConfiguration () =
    let model =
        ModelAdapter.create binding (fun request _ ->
            let event = request |> ModelRequest.context |> ModelContext.event

            let response =
                match AgentEvent.kind event with
                | EventKind.Startup -> "quiet"
                | EventKind.Input -> "reply:" + eventText event
                | other -> failwithf "unexpected target E2E event: %A" other

            Task.FromResult(ModelOutcome.Returned(Utf8.encode response, None)))

    let decode _ bytes =
        let response = Utf8.decode bytes

        if String.Equals(response, "quiet", StringComparison.Ordinal) then
            Ok quietProposal
        elif response.StartsWith("reply:", StringComparison.Ordinal) then
            Ok(replyProposal (response.Substring("reply:".Length)))
        else
            Error(exact 1024L "invalid scripted response")

    let required =
        RequiredContextItem.create
            (RequiredContextRef.Limit(name "storage-limit"))
            Revision.initial
            (content "storage is finite")

    let policy =
        SelectionPolicy.tryCreate
            (exact 128L "ordered current-state prefixes"
             |> NonBlankText.tryCreate
             |> requireOk "policy")
            [ CandidateKind.Goal; CandidateKind.History; CandidateKind.Memory ]
        |> requireOk "selection policy"

    let capacity =
        ContextCapacity.tryCreate 1_000_000L 200_000L 100_000L 100_000L 32
        |> requireOk "context capacity"

    let tools =
        ToolRegistry.tryCreate
            (ToolPublicationLimits.tryCreate 4096L 16_384L
             |> requireOk "tool publication limits")
            0
            []
        |> requireOk "empty target tool registry"

    let modelPolicyDigest =
        ContentDigest.tryParse (String.replicate 64 "f")
        |> requireOk "model policy digest"

    { contentLimits = contentLimits
      threadLimits = threadLimits
      admissionLimits = admissionLimits
      loopLimits = loopLimits
      reminderLimits = reminderLimits
      schedulerLimits = schedulerLimits
      workLimits = workLimits
      contextSelectionLimits = contextSelectionLimits
      collectionLimits = collectionLimits
      contextCapacity = capacity
      decision = content "decide one transition"
      proposalFormat = content "return explicit state changes and actions"
      outputPolicy = outputPolicy
      outputPolicyDigest = outputPolicyDigest
      requiredItems = [ required ]
      selectionPolicy = policy
      maximumInputUtf8Bytes = 4096
      maximumCadenceSteps = 64
      activate =
        fun _ _ _ ->
            Task.FromResult(
                Ok
                    { model = model
                      decode = decode
                      tools = tools
                      modelPolicyDigest = modelPolicyDigest
                      authorityPolicies = []
                      subagents = None
                      close = ignore }
            ) }

let private toolRunConfiguration () =
    let mutable invocations = 0
    let mutable operationCalls = 0
    let mutable selectedActionResult = false
    let mutable invokedInput = ""
    let implementation = digest "b"

    let adapter =
        ToolAdapter.create
            implementation
            (fun _ ->
                Ok(fun request _ ->
                    invocations <- invocations + 1

                    invokedInput <-
                        request
                        |> ToolInvocationRequest.input
                        |> StateContent.content
                        |> List.choose (function
                            | AgentContent.Text text -> Some(ExactText.value text)
                            | _ -> None)
                        |> String.concat "\n"

                    Task.FromResult(ToolInvocation.Completed(content "tool-result", Some ResourceUsage.zero))))
            (fun _ _ ->
                Task.FromResult(
                    ToolReconciliation.ProvenStopped(content "tool already stopped", Some ResourceUsage.zero)
                ))

    let actionBinding =
        ActionBinding.tryCreate "fake-tool" implementation "test-tool" "test-credential"
        |> requireOk "tool action binding"

    let attemptLimits =
        ActionAttemptLimits.tryCreate 4096L 4096L 1L 1L
        |> requireOk "tool attempt limits"

    let reservation =
        ActionReservation.tryCreate 65_536L 16_384L 16_384L
        |> requireOk "tool reservation"

    let repeatability =
        Repeatability.tryProvenSafe "the fake adapter has no external side effect"
        |> requireOk "tool repeatability"

    let registration: ToolRegistration =
        { discovery =
            { name = "test.echo"
              description = "Return one deterministic test result."
              inputSchema = "{\"type\":\"object\"}"
              adapter = adapter }
          grant =
            { binding = actionBinding
              limits = attemptLimits
              resources = actionResourceLimits
              reservation = reservation
              notificationRule = None
              safety =
                { effect = Some ActionEffectKind.ReadOnly
                  repeatability = Some repeatability
                  conflicts = None
                  recovery = Some RecoveryRule.ReconcileOnly } }
          availability = ToolAvailability.Published }

    let registry =
        ToolRegistry.tryCreate
            (ToolPublicationLimits.tryCreate 4096L 16_384L
             |> requireOk "tool publication limits")
            1
            [ registration ]
        |> requireOk "tool registry"

    let contract =
        registry
        |> ToolRegistry.publications
        |> List.exactlyOne
        |> ToolPublication.contract

    let model =
        ModelAdapter.create binding (fun request _ ->
            let context = ModelRequest.context request
            let event = ModelContext.event context

            let response =
                match AgentEvent.kind event with
                | EventKind.Startup -> "quiet"
                | EventKind.Input -> "tool"
                | EventKind.OperationChange ->
                    operationCalls <- operationCalls + 1

                    selectedActionResult <-
                        context
                        |> ModelContext.selectedCandidates
                        |> List.exists (function
                            | ContextCandidate.History history ->
                                HistoryCandidate.kind history = HistoryCandidateKind.ActionResult
                            | _ -> false)

                    "reply:tool-complete"
                | other -> failwithf "unexpected tool E2E event: %A" other

            Task.FromResult(ModelOutcome.Returned(Utf8.encode response, None)))

    let decode _ bytes =
        match Utf8.decode bytes with
        | "quiet" -> Ok quietProposal
        | "tool" -> Ok(toolProposal contract)
        | "reply:tool-complete" -> Ok(replyProposal "tool-complete")
        | _ -> Error(exact 1024L "invalid scripted tool response")

    let baseConfiguration = runConfiguration ()

    let configuration =
        { baseConfiguration with
            activate =
                fun _ _ _ ->
                    Task.FromResult(
                        Ok
                            { model = model
                              decode = decode
                              tools = registry
                              modelPolicyDigest = digest "f"
                              authorityPolicies = [ "test-tool", digest "c" ]
                              subagents = None
                              close = ignore }
                    ) }

    configuration,
    (fun () -> invocations),
    (fun () -> operationCalls),
    (fun () -> selectedActionResult),
    (fun () -> invokedInput)

let private freshDirectory () =
    Path.Combine(Path.GetTempPath(), "galatea-app-test-" + Guid.NewGuid().ToString("N"))

let private clock () =
    let mutable value = 1_725_000_000_000L

    fun () ->
        value <- value + 1L
        Instant value

let private services () =
    let mutable run = 0
    let mutable configurations = 0

    let value: AppServices =
        { clock = clock ()
          newRunIdentity =
            fun () ->
                run <- run + 1
                "test-run-" + run.ToString(CultureInfo.InvariantCulture)
          resolveConfiguration =
            fun config ->
                configurations <- configurations + 1
                let root = AgentConfig.json config

                match root.TryGetProperty "model" with
                | true, model when
                    model.ValueKind = JsonValueKind.String
                    && String.Equals(model.GetString(), "fake", StringComparison.Ordinal)
                    ->
                    Ok(runConfiguration ())
                | _ -> Error "expected the fake target model" }

    value, fun () -> configurations

let private toolServices () =
    let configuration, invocations, operationCalls, selectedActionResult, invokedInput =
        toolRunConfiguration ()

    let mutable run = 0
    let mutable configurations = 0

    let value: AppServices =
        { clock = clock ()
          newRunIdentity =
            fun () ->
                run <- run + 1
                "tool-run-" + run.ToString(CultureInfo.InvariantCulture)
          resolveConfiguration =
            fun config ->
                configurations <- configurations + 1
                let root = AgentConfig.json config

                match root.TryGetProperty "model" with
                | true, model when
                    model.ValueKind = JsonValueKind.String
                    && String.Equals(model.GetString(), "fake-tool", StringComparison.Ordinal)
                    ->
                    Ok configuration
                | _ -> Error "expected the fake tool target model" }

    value, (fun () -> configurations), invocations, operationCalls, selectedActionResult, invokedInput

let private retryableReplyServices () =
    let baseConfiguration = runConfiguration ()
    let mutable currentAgent: Agent option = None
    let mutable outputAuthorityRevoked = false
    let mutable now = 1_725_000_000_000L
    let mutable run = 0

    let replyIsBlocked agent =
        let builder = SqliteConnectionStringBuilder()
        builder.DataSource <- Store.databasePath (Agent.store agent)
        builder.Mode <- SqliteOpenMode.ReadOnly
        builder.Pooling <- false
        use connection = new SqliteConnection(builder.ToString())
        connection.Open()
        use command = connection.CreateCommand()

        command.CommandText <-
            "SELECT EXISTS (SELECT 1 FROM scheduler_turns s JOIN actions a ON a.action_id = s.work_identity WHERE s.work_kind = 'action' AND s.status = 'blocked' AND a.intent_kind = 'reply' AND a.status = 'recorded');"

        command.ExecuteScalar() |> Convert.ToInt64 |> (=) 1L

    let clock () =
        now <- now + 1001L

        match currentAgent with
        | Some agent when outputAuthorityRevoked && replyIsBlocked agent ->
            AuthorityGate.setRestriction
                agent
                "test-output"
                RestrictionDecision.Allowed
                outputPolicyDigest
                (Instant now)
            |> requireOk "restore output authority"
            |> ignore

            outputAuthorityRevoked <- false
        | _ -> ()

        Instant now

    let model =
        ModelAdapter.create binding (fun request _ ->
            let response =
                match request |> ModelRequest.context |> ModelContext.event |> AgentEvent.kind with
                | EventKind.Startup -> "quiet"
                | EventKind.Input -> "reply"
                | other -> failwithf "unexpected retryable-reply event: %A" other

            Task.FromResult(ModelOutcome.Returned(Utf8.encode response, None)))

    let decode _ bytes =
        match Utf8.decode bytes with
        | "quiet" -> Ok quietProposal
        | "reply" ->
            let agent =
                currentAgent
                |> Option.defaultWith (fun () -> failtest "retryable-reply activation did not capture the agent")

            AuthorityGate.setRestriction
                agent
                "test-output"
                RestrictionDecision.Revoked
                outputPolicyDigest
                (Instant now)
            |> requireOk "revoke output authority"
            |> ignore

            outputAuthorityRevoked <- true
            Ok(replyProposal "retried reply")
        | other -> failtestf "unexpected retryable-reply response: %s" other

    let configuration =
        { baseConfiguration with
            activate =
                fun agent dispatcher cancellation ->
                    task {
                        currentAgent <- Some agent
                        let! activated = baseConfiguration.activate agent dispatcher cancellation

                        return
                            activated
                            |> Result.map (fun value ->
                                { value with
                                    model = model
                                    decode = decode })
                    } }

    { clock = clock
      newRunIdentity =
        fun () ->
            run <- run + 1
            "retryable-reply-run-" + run.ToString(CultureInfo.InvariantCulture)
      resolveConfiguration = fun _ -> Ok configuration }

let private run services hostWorkingDirectory arguments input =
    let options = Cli.parse arguments |> requireOk "target CLI"
    use stdin = new MemoryStream(Utf8.encode input)
    use stdout = new StringWriter(CultureInfo.InvariantCulture)
    use stderr = new StringWriter(CultureInfo.InvariantCulture)

    let result =
        App.run services hostWorkingDirectory options stdin stdout stderr CancellationToken.None
        |> Async.AwaitTask
        |> Async.RunSynchronously
        |> requireOk "target App run"

    result, stdout.ToString(), stderr.ToString()

let private outputRecord (text: string) =
    let lines = text.Split([| '\r'; '\n' |], StringSplitOptions.RemoveEmptyEntries)

    Expect.equal lines.Length 1 "one input reply is one JSONL record"
    use document = JsonDocument.Parse(lines[0])
    let root = document.RootElement
    root.GetProperty("sequence").GetInt64(), root.GetProperty("text").GetString()

let ``target CLI accepts only the explicit create and open grammar`` () =
    let create =
        Cli.parse [| "create"; "--agent"; "/agent"; "--cwd"; "/work" |]
        |> requireOk "create CLI"

    Expect.equal create.mode CliMode.Create "create mode is explicit"
    Expect.equal create.agentDirectory "/agent" "the selected agent directory is exact"
    Expect.equal create.thread ThreadSelection.Default "create selects its default thread"
    Expect.equal create.workingDirectory (Some "/work") "create records the requested cwd"

    let defaultOpen =
        Cli.parse [| "open"; "--agent"; "/agent" |] |> requireOk "default open CLI"

    Expect.equal defaultOpen.thread ThreadSelection.Default "open defaults to the recorded default thread"

    let threadId = ThreadId.derive [ "target-cli-test" ] |> requireOk "thread identity"

    let namedOpen =
        Cli.parse [| "open"; "--agent"; "/agent"; "--thread"; ThreadId.toText threadId |]
        |> requireOk "named open CLI"

    Expect.equal namedOpen.thread (ThreadSelection.Existing threadId) "a named thread stays typed"

    let newOpen =
        Cli.parse [| "open"; "--agent"; "/agent"; "--new-thread" |]
        |> requireOk "new-thread CLI"

    Expect.equal newOpen.thread ThreadSelection.New "new-thread is an explicit flag"

    for invalid in
        [ [| "create" |]
          [| "create"; "--agent"; "/agent"; "--agent"; "/other" |]
          [| "open"
             "--agent"
             "/agent"
             "--thread"
             ThreadId.toText threadId
             "--new-thread" |]
          [| "create"; "--agent"; "/agent"; "--thread"; ThreadId.toText threadId |] ] do
        Expect.isError (Cli.parse invalid) (sprintf "the invalid invocation is rejected: %A" invalid)

let ``target create and open use one selected directory and complete the fake reply path`` () =
    let agentDirectory = freshDirectory ()
    let firstWorkingDirectory = Path.Combine(agentDirectory, "first-work")
    let secondWorkingDirectory = Path.Combine(agentDirectory, "second-work")
    Directory.CreateDirectory agentDirectory |> ignore
    Directory.CreateDirectory firstWorkingDirectory |> ignore
    Directory.CreateDirectory secondWorkingDirectory |> ignore
    File.WriteAllText(Path.Combine(agentDirectory, "config.json"), "{\"model\":\"fake\"}")
    File.WriteAllText(Path.Combine(agentDirectory, "seed.md"), "Be exact.")
    let services, configurationCount = services ()

    let created, firstOutput, _ =
        run
            services
            firstWorkingDirectory
            [| "create"; "--agent"; agentDirectory; "--cwd"; firstWorkingDirectory |]
            "hello\n"

    let firstSequence, firstText = outputRecord firstOutput
    Expect.equal firstText "hello" "the committed reply reaches target stdout"
    Expect.isTrue (File.Exists(Path.Combine(agentDirectory, "store", "state.sqlite"))) "create owns store/"

    File.Delete(Path.Combine(agentDirectory, "seed.md"))

    let reopened, secondOutput, _ =
        run services firstWorkingDirectory [| "open"; "--agent"; agentDirectory |] "again\n"

    let secondSequence, secondText = outputRecord secondOutput
    Expect.equal reopened.agent created.agent "open preserves the recorded agent identity"
    Expect.equal reopened.thread created.thread "default open resumes the recorded default thread"
    Expect.equal secondText "again" "open decides from recorded state without seed.md"
    Expect.isGreaterThan secondSequence firstSequence "reply sequences advance durably"

    let newThread, noOutput, newThreadReport =
        run
            services
            firstWorkingDirectory
            [| "open"
               "--agent"
               agentDirectory
               "--new-thread"
               "--cwd"
               secondWorkingDirectory |]
            ""

    Expect.notEqual newThread.thread created.thread "new-thread creates a runtime identity"
    Expect.equal noOutput "" "a quiet startup does not invent stdout"

    Expect.stringContains
        newThreadReport
        (ThreadId.toText newThread.thread)
        "the new thread identity is reported on stderr"

    let resumed, thirdOutput, _ =
        run
            services
            firstWorkingDirectory
            [| "open"
               "--agent"
               agentDirectory
               "--thread"
               ThreadId.toText newThread.thread |]
            "named\n"

    let thirdSequence, thirdText = outputRecord thirdOutput
    Expect.equal resumed.thread newThread.thread "--thread resumes the named thread"
    Expect.equal thirdText "named" "the named thread completes the production path"
    Expect.isGreaterThan thirdSequence secondSequence "the global delivery sequence remains stable across threads"
    Expect.equal (configurationCount ()) 4 "each run loads only the selected agent config once"

    let agent =
        Agent.openExisting (Path.Combine(agentDirectory, "store"))
        |> requireOk "reopen target agent"

    let storedThread =
        Thread.openExisting threadLimits agent newThread.thread
        |> requireOk "reopen named thread"

    Expect.equal
        (storedThread
         |> ThreadContext.workingDirectory
         |> NonBlankText.text
         |> ExactText.value)
        (Path.GetFullPath secondWorkingDirectory)
        "--cwd is durable thread state"

let ``target cadence dispatches a tool and returns its result through selected history`` () =
    let agentDirectory = freshDirectory ()
    Directory.CreateDirectory agentDirectory |> ignore
    File.WriteAllText(Path.Combine(agentDirectory, "config.json"), "{\"model\":\"fake-tool\"}")
    File.WriteAllText(Path.Combine(agentDirectory, "seed.md"), "Use the configured tool.")

    let services, configurationCount, invocations, operationCalls, selectedActionResult, invokedInput =
        toolServices ()

    let _, output, _ =
        run services agentDirectory [| "create"; "--agent"; agentDirectory |] "invoke\n"

    let _, text = outputRecord output
    Expect.equal text "tool-complete" "the operation-change turn produces the final reply"
    Expect.equal (invocations ()) 1 "the committed tool action is invoked exactly once"
    Expect.equal (invokedInput ()) "tool-input" "the adapter receives the exact committed tool input"
    Expect.equal (operationCalls ()) 1 "the completed action produces one model-visible operation change"

    Expect.isTrue (selectedActionResult ()) "the operation-change model turn selects the retained action-result history"

    Expect.equal (configurationCount ()) 1 "the selected agent config is resolved once"

let ``target cadence retries a reply refused before output IO`` () =
    let agentDirectory = freshDirectory ()
    Directory.CreateDirectory agentDirectory |> ignore

    try
        File.WriteAllText(Path.Combine(agentDirectory, "config.json"), "{\"model\":\"fake-retry\"}")
        File.WriteAllText(Path.Combine(agentDirectory, "seed.md"), "Retry only unsent output.")

        let _, output, _ =
            run (retryableReplyServices ()) agentDirectory [| "create"; "--agent"; agentDirectory |] "retry\n"

        let _, text = outputRecord output
        Expect.equal text "retried reply" "restored authority retries the reply that never reached output IO"
    finally
        if Directory.Exists agentDirectory then
            Directory.Delete(agentDirectory, true)

let tests =
    testList
        "Galatea.App.CliTests"
        [ testList
              "unit"
              [ testCase
                    "target CLI accepts only the explicit create and open grammar"
                    ``target CLI accepts only the explicit create and open grammar`` ]
          testList
              "e2e"
              [ testCase
                    "target create and open use one selected directory and complete the fake reply path"
                    ``target create and open use one selected directory and complete the fake reply path``
                testCase
                    "target cadence dispatches a tool and returns its result through selected history"
                    ``target cadence dispatches a tool and returns its result through selected history``
                testCase
                    "target cadence retries a reply refused before output IO"
                    ``target cadence retries a reply refused before output IO`` ] ]
