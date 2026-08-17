module Galatea.App.SubagentTests

open System
open System.IO
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.App
open Galatea.Core
open Galatea.Runtime
open Galatea.App.ProviderProtocol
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

let private exact maximum value =
    ExactText.tryCreate maximum value |> requireOk "exact text"

let private nonBlank value =
    exact 4096L value |> NonBlankText.tryCreate |> requireOk "non-blank text"

let private content value =
    [ AgentContent.Text(exact contentLimits.maxInlineUtf8Bytes value) ]
    |> StateContent.tryCreate contentLimits
    |> requireOk "state content"

let private digest value =
    ContentDigest.compute 4096L (Utf8.encode value) |> requireOk "content digest"

let private admissionLimits =
    AdmissionLimits.tryCreate contentLimits 64 16 30_000_000L 500_000L
    |> requireOk "admission limits"

let private threadLimits =
    ThreadLimits.tryCreate 4096L 30_000_000L |> requireOk "thread limits"

let private stateLimits =
    StateLimits.tryCreate contentLimits { maxGoals = 8; maxMemoryItems = 8 } 16
    |> requireOk "state limits"

let private subagentLimits =
    SubagentLimits.tryCreate admissionLimits threadLimits 4 4 8 2 2 60_000L 64
    |> requireOk "subagent limits"

let private resourceLimit maximum protectedUnits =
    ResourceLimit.tryCreate maximum protectedUnits |> requireOk "resource limit"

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

let private actionResourceLimits =
    ActionResourceLimits.tryCreate
        (resourceLimit 100_000_000L 1_000_000L)
        (resourceLimit 3_600_000L 600_000L)
        (resourceLimit 100L 16L)
        (resourceLimit 100_000_000L 1_000_000L)
        60_000L
        100_000L
    |> requireOk "action resource limits"

let private callCapacity =
    ModelCallCapacity.tryCreate 20_000_000L modelResourceLimits
    |> requireOk "model-call capacity"

let private loopLimits =
    LoopLimits.tryCreate stateLimits callCapacity 1_000_000L 4096L
    |> requireOk "loop limits"

let private proposalLimits: ProposalLimits = { maxStateChanges = 1; maxActions = 2 }

let private workLimits = WorkLimits.tryCreate 64 |> requireOk "work limits"

let private contextCapacity =
    ContextCapacity.tryCreate 2_000_000L 500_000L 250_000L 250_000L 64
    |> requireOk "context capacity"

let private attemptLimits =
    ActionAttemptLimits.tryCreate 8192L 4096L 0L 1L
    |> requireOk "action-attempt limits"

let private reservation =
    ActionReservation.tryCreate 65_536L 16_384L 16_384L
    |> requireOk "action reservation"

let private publicationLimits =
    ToolPublicationLimits.tryCreate 4096L 16_384L |> requireOk "publication limits"

let private childModelBinding =
    ModelBinding.tryCreate "fake-subagent" "child-model-authority" "bounded-reviewer" "in-process" "child-model-binding"
    |> requireOk "child model binding"

let private createAgent () =
    let directory =
        Path.Combine(Path.GetTempPath(), "galatea-subagent-test-" + Guid.NewGuid().ToString("N"))

    let creation: AgentCreation =
        { seed = exact 4096L "PARENT SECRET PROFILE MUST NOT CROSS"
          seedSource = nonBlank "/agent/seed.md"
          defaultWorkingDirectory = nonBlank "/parent-workspace"
          createdAt = Instant 1L
          contentLimits = contentLimits }

    Agent.create directory creation |> requireOk "agent creation"

let private acquire agent =
    let owner =
        DispatcherOwner.tryCreate "target-subagent-e2e" |> requireOk "dispatcher owner"

    Dispatcher.acquire agent owner CancellationToken.None
    |> fun work -> work.GetAwaiter().GetResult()
    |> requireOk "dispatcher acquisition"

let private fence dispatcher =
    Dispatcher.fence dispatcher
    |> fun work -> work.GetAwaiter().GetResult()
    |> requireOk "dispatcher fence"

let private allow agent authority marker at =
    AuthorityGate.setRestriction agent authority RestrictionDecision.Allowed (digest marker) at
    |> requireOk ("allow " + authority)
    |> ignore

let private inspectRegistration () =
    let inspectImplementation = digest "target-subagent-inspect-v1"

    let binding =
        ActionBinding.tryCreate "fake-child-tool" inspectImplementation "child.inspect" "isolated-inspect-binding"
        |> requireOk "inspect binding"

    let adapter =
        let prepare _ =
            Ok(fun _ _ ->
                task {
                    return
                        ToolInvocation.Uncertain(
                            content "the child tool response was lost after send",
                            Some ResourceUsage.zero
                        )
                })

        let reconcile _ _ =
            task {
                return ToolReconciliation.StillUnknown(Some(content "the exact child action remains unresolved"), None)
            }

        ToolAdapter.create inspectImplementation prepare reconcile

    { discovery =
        { name = "inspect"
          description = "Inspect one explicitly selected target."
          inputSchema =
            """{"type":"object","additionalProperties":false,"required":["target"],"properties":{"target":{"type":"string"}}}"""
          adapter = adapter }
      grant =
        { binding = binding
          limits = attemptLimits
          resources = actionResourceLimits
          reservation = reservation
          notificationRule = None
          safety =
            { effect = Some ActionEffectKind.Mutating
              repeatability = Some Repeatability.unsafeToRepeat
              conflicts = Some ConflictScope.broad
              recovery = Some RecoveryRule.ReconcileOnly } }
      availability = ToolAvailability.Published }

let private toolContract name registry =
    ToolRegistry.publications registry
    |> List.find (fun publication ->
        publication
        |> ToolPublication.contract
        |> ToolContractKey.name
        |> NonBlankText.text
        |> ExactText.value
        |> fun value -> String.Equals(value, name, StringComparison.Ordinal))
    |> ToolPublication.contract

let private emptyPage kind =
    CandidatePage.tryCreate 0 kind [] None |> requireOk "empty page"

let private context agent registry event =
    let pending =
        State.readPending stateLimits agent (AgentEvent.id event)
        |> requireOk "pending state"

    let required =
        RequiredContextItem.create
            (RequiredContextRef.Limit(ProposalItemName.tryCreate "test_limit" |> requireOk "limit name"))
            Revision.initial
            (content "test work is bounded")

    let policy =
        SelectionPolicy.tryCreate
            (nonBlank "ordered current-state prefixes")
            [ CandidateKind.Goal; CandidateKind.History; CandidateKind.Memory ]
        |> requireOk "selection policy"

    let request =
        ContextRequest.tryCreate
            1
            (content "perform the requested test transition")
            (content "return one explicit tool action")
            (PendingState.thread pending)
            (PendingState.views pending)
            (PendingState.event pending)
            (ToolRegistry.capabilities registry
             |> ContextCapabilities.create Revision.initial)
            [ required ]
            policy
            [ emptyPage CandidateKind.Goal
              emptyPage CandidateKind.History
              emptyPage CandidateKind.Memory ]
        |> requireOk "context request"

    Context.build contextCapacity request |> requireOk "model context"

let private commitToolAction agent registry event toolName input at =
    let call =
        ModelCall.record stateLimits callCapacity agent at (context agent registry event)
        |> requireOk "model call"
        |> ModelCallRecord.call

    let proposal =
        Proposal.tryCreate
            { maxStateChanges = 0; maxActions = 1 }
            []
            [ ToolRequest.create (toolContract toolName registry) (content input)
              |> ActionIntent.ToolCall ]
        |> requireOk "tool proposal"

    TransitionCommit.commit stateLimits at call proposal
    |> requireOk "tool transition"
    |> ValidatedTransition.actions
    |> List.exactlyOne
    |> ValidatedAction.id

let private dispatch clock dispatcher registry contract action =
    let binding =
        ToolRegistry.resolve contract registry
        |> Option.defaultWith (fun () -> failtest "tool contract has no binding")

    ToolDispatch.execute contentLimits clock dispatcher binding action CancellationToken.None
    |> fun work -> work.GetAwaiter().GetResult()
    |> requireOk "tool dispatch"

let private nextPending agent thread =
    let builder = SqliteConnectionStringBuilder()
    builder.DataSource <- Store.databasePath (Agent.store agent)
    builder.Mode <- SqliteOpenMode.ReadOnly
    builder.Pooling <- false

    use connection = new SqliteConnection(builder.ToString())
    connection.Open()
    use command = connection.CreateCommand()

    command.CommandText <-
        "SELECT event_id FROM events WHERE thread_id = @thread_id AND status = 'pending' ORDER BY admission_position LIMIT 1;"

    command.Parameters.AddWithValue("@thread_id", ThreadId.toText thread) |> ignore

    let eventId =
        match command.ExecuteScalar() with
        | :? string as value -> EventId.tryParse value |> requireOk "pending event identity"
        | _ -> failtest "expected a pending event"

    State.readPending stateLimits agent eventId
    |> requireOk "open pending event"
    |> PendingState.event

let private recordedModelCallCount agent =
    let builder = SqliteConnectionStringBuilder()
    builder.DataSource <- Store.databasePath (Agent.store agent)
    builder.Mode <- SqliteOpenMode.ReadOnly
    builder.Pooling <- false

    use connection = new SqliteConnection(builder.ToString())
    connection.Open()
    use command = connection.CreateCommand()
    command.CommandText <- "SELECT COUNT(*) FROM model_calls WHERE status = 'recorded';"
    Convert.ToInt64(command.ExecuteScalar())

let private admitInitial agent at =
    let source =
        EventSource.tryCreate "test-ingress" "subagent" None |> requireOk "event source"

    let occurrence: EventOccurrence =
        { upstreamIdentity = UpstreamIdentity.tryCreate "subagent-e2e" |> requireOk "upstream identity"
          thread = Agent.defaultThread agent
          source = source
          kind = EventKind.Input
          content = [ AgentContent.Text(exact 4096L "delegate an isolated review") ]
          admittedAt = at }

    Admission.admit admissionLimits agent occurrence
    |> requireOk "initial admission"
    |> AdmissionResult.event

let ``scratch model sees only explicit material and its child action survives terminal reporting`` () =
    let agent = createAgent ()
    let dispatcher = acquire agent
    let mutable tick = 100L

    let clock () =
        tick <- tick + 1L
        Instant tick

    try
        let inspect = inspectRegistration ()

        let childRegistry =
            ToolRegistry.tryCreate publicationLimits 8 [ inspect ]
            |> requireOk "child registry"

        let calls = ResizeArray<SubagentModelContext>()
        let frames = ResizeArray<ModelFrame>()
        let inspectContract = toolContract "inspect" childRegistry

        let wireBinding: ProviderBinding =
            { identity = ModelIdentity "fake-scratch-provider"
              provider = "fake-scratch"
              endpoint = "in-process"
              credentialPrincipal = "scratch-provider-binding"
              authorityRevision = AuthorityRevision "test" }

        let mutable providerCall = 0

        let client: ModelClient =
            { binding = wireBinding
              respond =
                fun frame _ ->
                    frames.Add frame
                    providerCall <- providerCall + 1

                    if providerCall = 1 then
                        ModelResponse.ofParts
                            [ ModelToolCall
                                  { tool = ToolName "inspect"
                                    args = ToolArgs "{\"target\":\"restart-boundary\"}" } ]
                            None
                    else
                        ModelResponse.ofParts
                            [ ModelContent(
                                  ContentPart.Text
                                      "report: explicit material reviewed; child action remains independently recoverable"
                              ) ]
                            None
                    |> Task.FromResult }

        let bridge =
            ProviderBridge.tryCreate
                (ModelBinding.account childModelBinding)
                contentLimits
                proposalLimits
                1_000_000L
                (ToolRegistry.publications childRegistry)
                client
            |> requireOk "scratch provider bridge"

        let childModel context cancellation =
            task {
                calls.Add context
                return! ProviderWiring.subagentDecision contentLimits bridge context cancellation
            }

        let subagentRegistration =
            Subagents.create
                subagentLimits
                childModelBinding
                (nonBlank "isolated-child-environment")
                (nonBlank "/scratch/subagent")
                (ToolRegistry.publications childRegistry)
                agent
                dispatcher
                clock
                attemptLimits
                actionResourceLimits
                reservation
            |> requireOk "subagent registration"

        let mainRegistry =
            ToolRegistry.tryCreate publicationLimits 8 [ inspect; subagentRegistration ]
            |> requireOk "main registry"

        allow agent Subagents.authority "subagent-policy" (clock ())
        allow agent "child.inspect" "inspect-policy" (clock ())
        allow agent (ModelBinding.account childModelBinding) "child-model-policy" (clock ())

        let initial = admitInitial agent (clock ())

        let startInput =
            """{"operation":"start","prompt":"review the restart boundary","material":["selected evidence only"],"tools":["inspect"],"maximum_turns":4,"maximum_actions_per_turn":1,"maximum_duration_ms":30000}"""

        let startAction =
            commitToolAction agent mainRegistry initial "subagent" startInput (clock ())

        let subagentContract = toolContract "subagent" mainRegistry
        let started = dispatch clock dispatcher mainRegistry subagentContract startAction

        Expect.equal
            (started |> ToolDispatchResult.state |> ActionState.settlement)
            (Some EffectSettlement.MayStillRun)
            "start returns one stable open handle"

        let child =
            SubagentRecords.tryOpenByStartAction subagentLimits agent startAction
            |> requireOk "open child by start action"
            |> Option.defaultWith (fun () -> failtest "start action has no child record")

        let runner: SubagentRunnerConfiguration =
            { agent = agent
              limits = subagentLimits
              stateLimits = stateLimits
              loopLimits = loopLimits
              workLimits = workLimits
              contextCapacity = contextCapacity
              decision = content "use only the isolated scratch context"
              proposalFormat = content "return child tool calls or one sourced terminal report"
              tools = childRegistry
              model = childModel
              clock = clock }

        let first =
            Subagents.advance runner dispatcher (Subagent.id child) CancellationToken.None
            |> fun work -> work.GetAwaiter().GetResult()
            |> requireOk "first child turn"

        let childAction =
            match first with
            | SubagentAdvanceResult.Progressed transition ->
                transition
                |> ValidatedTransition.actions
                |> List.exactlyOne
                |> ValidatedAction.id
            | other -> failtestf "first child turn did not commit its ordinary action: %A" other

        let parentStartEvent = nextPending agent (Agent.defaultThread agent)
        let handle = Subagent.id child |> SubagentId.toText

        let steerInput =
            JsonSerializer.Serialize
                {| operation = "steer"
                   handle = handle
                   message = "include the durable action boundary" |}

        let steerAction =
            commitToolAction agent mainRegistry parentStartEvent "subagent" steerInput (clock ())

        dispatch clock dispatcher mainRegistry subagentContract steerAction |> ignore

        let second =
            Subagents.advance runner dispatcher (Subagent.id child) CancellationToken.None
            |> fun work -> work.GetAwaiter().GetResult()
            |> requireOk "second child turn"

        match second with
        | SubagentAdvanceResult.TerminalDelivered terminal ->
            Expect.equal (Subagent.status terminal) SubagentStatus.Completed "the report is terminal"
        | other -> failtestf "second child turn did not deliver its report: %A" other

        let firstContext = calls[0]

        Expect.equal
            (firstContext
             |> SubagentModelContext.tools
             |> List.map (fun tool ->
                 tool
                 |> ToolPublication.contract
                 |> ToolContractKey.name
                 |> NonBlankText.text
                 |> ExactText.value))
            [ "inspect" ]
            "the child sees only the explicitly selected host tool"

        Expect.equal
            (firstContext
             |> SubagentModelContext.thread
             |> ThreadContext.workingDirectory
             |> NonBlankText.text
             |> ExactText.value)
            "/scratch/subagent"
            "the child uses the configured isolated working directory"

        let providerSystemText =
            frames
            |> Seq.collect _.system
            |> Seq.map ContentPart.render
            |> String.concat "\n"

        Expect.isFalse
            (providerSystemText.Contains("PARENT SECRET PROFILE", StringComparison.Ordinal))
            "the provider frame never receives the caller profile"

        Expect.isFalse
            (providerSystemText.Contains("Inspect one explicitly selected target.", StringComparison.Ordinal))
            "the system text does not duplicate provider catalog definitions"

        for frame in frames do
            let tools = frame.catalog.tools

            Expect.equal
                (tools
                 |> List.map (fun definition ->
                     let (ToolName name) = definition.tool
                     name, definition.description))
                [ "inspect", "Inspect one explicitly selected target." ]
                "the provider catalog receives exactly the selected child tool publication"

        let providerRecentText =
            frames
            |> Seq.collect _.recent
            |> Seq.collect _.content
            |> Seq.choose (function
                | MessagePart.Content part -> Some(ContentPart.render part)
                | MessagePart.ToolCall _
                | MessagePart.ToolResult _ -> None)
            |> String.concat "\n"

        Expect.stringContains
            providerRecentText
            "selected evidence only"
            "the provider receives the explicit scratch material"

        let inspectResult =
            dispatch clock dispatcher childRegistry inspectContract childAction

        let inspectState = ToolDispatchResult.state inspectResult

        Expect.equal
            (ActionState.invocation inspectState)
            (Some InvocationOutcome.Uncertain)
            "the child tool call remains an ordinary uncertain action after the child report"

        let recovered =
            let binding =
                ToolRegistry.resolve inspectContract childRegistry
                |> Option.defaultWith (fun () -> failtest "inspect recovery binding is missing")

            ToolDispatch.recover contentLimits clock dispatcher binding childAction CancellationToken.None
            |> fun work -> work.GetAwaiter().GetResult()
            |> requireOk "recover child action"
            |> ToolDispatchResult.state

        Expect.isTrue
            (ActionState.recoveryExhausted recovered)
            "child completion cannot erase or falsely settle its independently recoverable action"

        let parentSteerEvent = nextPending agent (Agent.defaultThread agent)

        let cancelInput =
            JsonSerializer.Serialize
                {| operation = "cancel"
                   handle = handle |}

        let cancelAction =
            commitToolAction agent mainRegistry parentSteerEvent "subagent" cancelInput (clock ())

        dispatch clock dispatcher mainRegistry subagentContract cancelAction |> ignore

        let cancellation =
            SubagentRecords.tryCommand subagentLimits agent cancelAction
            |> requireOk "open cancellation command"
            |> Option.defaultWith (fun () -> failtest "cancellation command is missing")

        Expect.equal
            (SubagentCommand.outcome cancellation)
            SubagentCommandOutcome.Inactive
            "cancelling a completed child reports only the observed inactive state"
    finally
        fence dispatcher

let ``cancellation closes a recorded child turn without starting a replacement`` () =
    let agent = createAgent ()
    let dispatcher = acquire agent
    let mutable tick = 1000L

    let clock () =
        tick <- tick + 1L
        Instant tick

    try
        let childRegistry =
            ToolRegistry.tryCreate publicationLimits 8 []
            |> requireOk "empty child registry"

        let mutable modelCalls = 0

        let childModel _ _ =
            task {
                modelCalls <- modelCalls + 1

                return
                    SubagentModelOutcome.create
                        (SubagentModelDecision.Complete(content "this replacement must not run"))
                        None
            }

        let subagentRegistration =
            Subagents.create
                subagentLimits
                childModelBinding
                (nonBlank "isolated-child-environment")
                (nonBlank "/scratch/subagent")
                []
                agent
                dispatcher
                clock
                attemptLimits
                actionResourceLimits
                reservation
            |> requireOk "subagent registration"

        let mainRegistry =
            ToolRegistry.tryCreate publicationLimits 8 [ subagentRegistration ]
            |> requireOk "main registry"

        allow agent Subagents.authority "subagent-policy" (clock ())

        let initial = admitInitial agent (clock ())

        let startAction =
            commitToolAction
                agent
                mainRegistry
                initial
                "subagent"
                """{"operation":"start","prompt":"review one boundary","tools":[],"maximum_turns":2,"maximum_actions_per_turn":0,"maximum_duration_ms":30000}"""
                (clock ())

        let subagentContract = toolContract "subagent" mainRegistry
        dispatch clock dispatcher mainRegistry subagentContract startAction |> ignore

        let child =
            SubagentRecords.tryOpenByStartAction subagentLimits agent startAction
            |> requireOk "open child by start action"
            |> Option.defaultWith (fun () -> failtest "start action has no child record")

        let runner: SubagentRunnerConfiguration =
            { agent = agent
              limits = subagentLimits
              stateLimits = stateLimits
              loopLimits = loopLimits
              workLimits = workLimits
              contextCapacity = contextCapacity
              decision = content "use only the isolated scratch context"
              proposalFormat = content "return one terminal report"
              tools = childRegistry
              model = childModel
              clock = clock }

        let blocked =
            Subagents.advance runner dispatcher (Subagent.id child) CancellationToken.None
            |> fun work -> work.GetAwaiter().GetResult()

        match blocked with
        | Error failure ->
            match failure.reason with
            | SubagentAdvanceFailure.Loop(LoopResult.RuntimeFailure(LoopFailure.Authority _)) -> ()
            | other -> failtestf "expected an unstarted recorded child turn, got %A" other
        | other -> failtestf "expected an unstarted recorded child turn, got %A" other

        Expect.equal modelCalls 0 "the denied model binding was never invoked"
        Expect.equal (recordedModelCallCount agent) 1L "the pre-authorization gap remains recoverable"

        let handle = Subagent.id child |> SubagentId.toText
        let parentEvent = nextPending agent (Agent.defaultThread agent)

        let cancelAction =
            commitToolAction
                agent
                mainRegistry
                parentEvent
                "subagent"
                (JsonSerializer.Serialize
                    {| operation = "cancel"
                       handle = handle |})
                (clock ())

        dispatch clock dispatcher mainRegistry subagentContract cancelAction |> ignore

        let cancelled =
            Subagents.advance runner dispatcher (Subagent.id child) CancellationToken.None
            |> fun work -> work.GetAwaiter().GetResult()
            |> requireOk "cancel child at turn boundary"

        match cancelled with
        | SubagentAdvanceResult.TerminalDelivered terminal ->
            Expect.equal (Subagent.status terminal) SubagentStatus.Cancelled "cancellation is terminal"
        | other -> failtestf "cancellation was not delivered: %A" other

        Expect.equal modelCalls 0 "cancellation does not start a replacement model call"
        Expect.equal (recordedModelCallCount agent) 0L "cancellation closes the recoverable model-call gap"
    finally
        fence dispatcher

let tests =
    testList
        "Galatea.App.SubagentTests"
        [ testList
              "e2e"
              [ testCase
                    "scratch model sees only explicit material and its child action survives terminal reporting"
                    ``scratch model sees only explicit material and its child action survives terminal reporting``
                testCase
                    "cancellation closes a recorded child turn without starting a replacement"
                    ``cancellation closes a recorded child turn without starting a replacement`` ] ]
