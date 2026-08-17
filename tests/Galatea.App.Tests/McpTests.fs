module Galatea.App.McpTests

open System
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

let private exact maximum value =
    ExactText.tryCreate maximum value |> requireOk "exact text"

let private nonBlank value =
    exact 4096L value |> NonBlankText.tryCreate |> requireOk "non-blank text"

let private contentLimits: ContentLimits =
    { maxParts = 8
      maxInlineUtf8Bytes = 16_384L
      maxReferencedBytes = 65_536L
      maxPreviewUtf8Bytes = 1024L }

let private stateLimits =
    StateLimits.tryCreate contentLimits { maxGoals = 8; maxMemoryItems = 8 } 8
    |> requireOk "state limits"

let private admissionLimits =
    AdmissionLimits.tryCreate contentLimits 32 16 10_000_000L 100_000L
    |> requireOk "admission limits"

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

let private attemptLimits =
    ActionAttemptLimits.tryCreate 8192L 0L 0L 1L
    |> requireOk "action attempt limits"

let private reservation =
    ActionReservation.tryCreate 65_536L 16_384L 16_384L
    |> requireOk "action reservation"

let private publicationLimits =
    ToolPublicationLimits.tryCreate 2048L 16_384L |> requireOk "publication limits"

let private content value =
    [ AgentContent.Text(exact contentLimits.maxInlineUtf8Bytes value) ]
    |> StateContent.tryCreate contentLimits
    |> requireOk "state content"

let private createAgent directory workingDirectory =
    let creation: AgentCreation =
        { seed = exact 4096L "Be exact."
          seedSource = nonBlank "/agent/seed.md"
          defaultWorkingDirectory = nonBlank workingDirectory
          createdAt = Instant 1L
          contentLimits = contentLimits }

    Agent.create directory creation |> requireOk "agent creation"

let private inputSource =
    EventSource.tryCreate "test-ingress" "mcp" None |> requireOk "event source"

let private admitInput agent =
    let occurrence: EventOccurrence =
        { upstreamIdentity =
            UpstreamIdentity.tryCreate ("mcp-input-" + Guid.NewGuid().ToString("N"))
            |> requireOk "upstream identity"
          thread = Agent.defaultThread agent
          source = inputSource
          kind = EventKind.Input
          content = [ AgentContent.Text(exact 4096L "call the mounted tool") ]
          admittedAt = Instant 10L }

    Admission.admit admissionLimits agent occurrence
    |> requireOk "event admission"
    |> AdmissionResult.event

let private onlyContract registry =
    ToolRegistry.publications registry
    |> List.exactlyOne
    |> ToolPublication.contract

let private context agent registry event =
    let pending =
        State.readPending stateLimits agent (AgentEvent.id event)
        |> requireOk "pending state"

    let capabilities =
        ToolRegistry.capabilities registry
        |> ContextCapabilities.create Revision.initial

    let required =
        RequiredContextItem.create
            (RequiredContextRef.Limit(ProposalItemName.tryCreate "mcp-limit" |> requireOk "limit name"))
            Revision.initial
            (content "MCP work is bounded")

    let policy =
        SelectionPolicy.tryCreate
            (nonBlank "ordered MCP context")
            [ CandidateKind.Goal; CandidateKind.History; CandidateKind.Memory ]
        |> requireOk "selection policy"

    let emptyPage kind =
        CandidatePage.tryCreate 0 kind [] None |> requireOk "empty page"

    let request =
        ContextRequest.tryCreate
            1
            (content "call one MCP endpoint")
            (content "return bounded tool actions")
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

let private commitActions agent registry event inputs =
    let call =
        ModelCall.record
            stateLimits
            (ModelCallCapacity.tryCreate 10_000_000L modelResources
             |> requireOk "model-call capacity")
            agent
            (Instant 11L)
            (context agent registry event)
        |> requireOk "model call"
        |> ModelCallRecord.call

    let proposal =
        Proposal.tryCreate
            { maxStateChanges = 0
              maxActions = List.length inputs }
            []
            (inputs
             |> List.map (fun input ->
                 ToolRequest.create (onlyContract registry) (content input)
                 |> ActionIntent.ToolCall))
        |> requireOk "proposal"

    TransitionCommit.commit stateLimits (Instant 12L) call proposal
    |> requireOk "transition commit"
    |> ValidatedTransition.actions
    |> List.map ValidatedAction.id

let private actionResult agent action =
    let builder = SqliteConnectionStringBuilder()
    builder.DataSource <- Store.databasePath (Agent.store agent)
    builder.Mode <- SqliteOpenMode.ReadOnly
    builder.Pooling <- false
    use connection = new SqliteConnection(builder.ToString())
    connection.Open()
    use command = connection.CreateCommand()
    command.CommandText <- "SELECT event_id FROM action_changes WHERE action_id = @action_id AND kind = 'invocation';"
    command.Parameters.AddWithValue("@action_id", ActionId.toText action) |> ignore

    let eventId =
        match command.ExecuteScalar() with
        | :? string as value -> EventId.tryParse value |> requireOk "operation event identity"
        | _ -> failtest "MCP action has no invocation event"

    State.readPending stateLimits agent eventId
    |> requireOk "operation event"
    |> PendingState.event
    |> AgentEvent.content

let private json (raw: string) : JsonElement =
    use document = JsonDocument.Parse raw
    document.RootElement.Clone()

let ``MCP pagination rejects a repeated cursor without spinning`` () =
    let mutable calls = 0

    let client: Mcp.Client =
        { call =
            fun method _ ->
                calls <- calls + 1
                Expect.equal method "tools/list" "pagination keeps the requested method"
                Task.FromResult(json """{"tools":[],"nextCursor":"same"}""")
          notify = fun _ _ -> Task.FromResult()
          dispose = ignore }

    let failure =
        try
            McpDiscovery.listAll client "tools/list" "tools"
            |> fun pending -> pending.GetAwaiter().GetResult()
            |> ignore

            failtest "repeated MCP pagination unexpectedly completed"
        with failure ->
            failure.GetBaseException()

    Expect.isFalse (failure :? TimeoutException) "the repeated cursor fails as protocol data, not elapsed time"
    Expect.stringContains failure.Message "repeated cursor" "the failure identifies the pagination invariant"
    Expect.equal calls 2 "the repeated cursor stops at the first cycle"

let ``MCP call timeout closes the transport and fails later calls`` () =
    let received =
        TaskCompletionSource<string option>(TaskCreationOptions.RunContinuationsAsynchronously)

    let mutable disposals = 0

    let transport: McpTransport =
        { send = fun _ -> Task.FromResult()
          receive = fun () -> received.Task
          dispose =
            fun () ->
                disposals <- disposals + 1
                received.TrySetResult None |> ignore }

    let client = Mcp.connect (TimeSpan.FromMilliseconds 50.0) transport

    let firstFailure =
        try
            client.call "tools/list" (dict [])
            |> fun pending -> pending.GetAwaiter().GetResult()
            |> ignore

            failtest "an unanswered MCP call unexpectedly completed"
        with failure ->
            failure.GetBaseException()

    Expect.isTrue (firstFailure :? TimeoutException) "the unanswered call retains its timeout cause"
    Expect.equal disposals 1 "timeout closes the physical transport before reporting failure"

    let secondFailure =
        try
            client.call "tools/list" (dict [])
            |> fun pending -> pending.GetAwaiter().GetResult()
            |> ignore

            failtest "a closed MCP client accepted another call"
        with failure ->
            failure.GetBaseException()

    Expect.isTrue (secondFailure :? TimeoutException) "later calls fail with the established close reason"
    Expect.equal disposals 1 "later calls do not repeat transport cleanup"

let private sessionClient () =
    let mutable toolCalls = 0
    let mutable disposed = false

    let client: Mcp.Client =
        { call =
            fun method _ ->
                task {
                    match method with
                    | "initialize" ->
                        return
                            json
                                """{"protocolVersion":"2025-11-25","capabilities":{"tools":{}},"serverInfo":{"name":"mounted","version":"1"}}"""
                    | "tools/list" ->
                        return
                            json
                                """{"tools":[{"name":"echo","description":"Return one bounded value.","inputSchema":{"type":"object"}}]}"""
                    | "tools/call" ->
                        toolCalls <- toolCalls + 1

                        if toolCalls = 1 then
                            return raise (Mcp.SessionExpiredException "mcp HTTP 404: expired")
                        else
                            return json """{"content":[{"type":"text","text":"mounted-ok"}]}"""
                    | value -> return failwithf "unexpected MCP method %s" value
                }
          notify = fun _ _ -> Task.FromResult()
          dispose = fun () -> disposed <- true }

    client, (fun () -> toolCalls), (fun () -> disposed)

let ``mounted MCP discovery and calls use one conservative action lifecycle`` () =
    let root =
        Path.Combine(Path.GetTempPath(), "galatea-mcp-test-" + Guid.NewGuid().ToString("N"))

    let work = Path.Combine(root, "work")
    let agentDirectory = Path.Combine(root, "agent")
    Directory.CreateDirectory work |> ignore
    let agent = createAgent agentDirectory work
    let client, toolCalls, disposed = sessionClient ()

    let options: Mcp.MountOptions =
        { prefix = "remote"
          discoveryTimeout = TimeSpan.FromSeconds 2.0
          callTimeout = TimeSpan.FromSeconds 2.0
          authority = "galatea.mcp.http"
          credential = "test-account"
          transport = Mcp.MountTransport.Http(4096, "https://mcp.example.test") }

    let registrations, mounted =
        Mcp.mountClient stateLimits publicationLimits 1 agent attemptLimits actionResources reservation options client
        |> _.GetAwaiter().GetResult()

    let registry =
        ToolRegistry.tryCreate publicationLimits 1 registrations
        |> requireOk "mounted MCP registry"

    let binding =
        ToolRegistry.resolve (onlyContract registry) registry
        |> Option.defaultWith (fun () -> failtest "mounted MCP tool has no binding")

    let policy = binding |> ToolBinding.contract |> ToolContract.policy

    Expect.equal (ToolRegistry.publications registry |> List.length) 1 "complete discovery publishes once"
    Expect.equal (ToolPolicy.effect policy) ActionEffectKind.Mutating "remote effects are conservative"

    Expect.equal
        (Repeatability.kind (ToolPolicy.repeatability policy))
        RepeatabilityKind.Unsafe
        "MCP calls are not repeated"

    Expect.equal (ToolPolicy.recovery policy) RecoveryRule.ReconcileOnly "recovery never invokes again"

    AuthorityGate.setRestriction
        agent
        options.authority
        RestrictionDecision.Allowed
        (ContentDigest.compute 256L (Utf8.encode "mcp-policy")
         |> requireOk "policy digest")
        (Instant 20L)
    |> requireOk "MCP authority restriction"
    |> ignore

    let dispatcher =
        Dispatcher.acquire
            agent
            (DispatcherOwner.tryCreate "mounted-mcp-test" |> requireOk "dispatcher owner")
            CancellationToken.None
        |> _.GetAwaiter().GetResult()
        |> requireOk "dispatcher acquisition"

    let mutable timestamp = 20L

    let clock () =
        timestamp <- timestamp + 1L
        Instant timestamp

    let dispatch action =
        ToolDispatch.execute contentLimits clock dispatcher binding action CancellationToken.None
        |> _.GetAwaiter().GetResult()
        |> requireOk "MCP dispatch"

    try
        let actions = commitActions agent registry (admitInput agent) [ "{}"; "{}"; "{}" ]
        let expired = dispatch actions[0] |> ToolDispatchResult.state

        Expect.equal
            (ActionState.invocation expired)
            (Some InvocationOutcome.Refused)
            "an expired HTTP session proves this call was refused"

        Expect.equal
            (ActionState.settlement expired)
            (Some EffectSettlement.ProvenStopped)
            "session expiry leaves no hidden invocation"

        Expect.equal (toolCalls ()) 1 "the expired call is not replayed"

        let completed = dispatch actions[1] |> ToolDispatchResult.state

        Expect.equal
            (ActionState.invocation completed)
            (Some InvocationOutcome.Returned)
            "the later runtime-owned call may use the mounted endpoint"

        Expect.equal
            (ActionState.settlement completed)
            (Some EffectSettlement.ProvenStopped)
            "a complete JSON-RPC response settles the invocation"

        Expect.equal (toolCalls ()) 2 "only the two committed calls reached the endpoint"

        match actionResult agent actions[1] with
        | [ AgentContent.Text metadata; AgentContent.Text body ] ->
            use document = JsonDocument.Parse(ExactText.value metadata)
            Expect.equal (document.RootElement.GetProperty("status").GetString()) "ok" "mapping is explicit"
            Expect.equal (document.RootElement.GetProperty("transport").GetString()) "http" "transport is explicit"
            Expect.equal (document.RootElement.GetProperty("mode").GetString()) "remote" "boundary mode is explicit"
            Expect.equal (ExactText.value body) "mounted-ok" "the returned MCP text remains exact"
        | value -> failtestf "unexpected mounted MCP result: %A" value

        AuthorityGate.authorizeAction contentLimits dispatcher actions[2] (ToolPolicy.attemptSpec (clock ()) policy)
        |> requireOk "crash-gap authorization"
        |> ignore

        match dispatch actions[2] with
        | ToolDispatchResult.RecoveryRequired _ -> ()
        | value -> failtestf "authorized MCP gap did not require recovery: %A" value

        Expect.equal (toolCalls ()) 2 "reopening an authorized attempt never invokes MCP"

        let recovered =
            ToolDispatch.recover contentLimits clock dispatcher binding actions[2] CancellationToken.None
            |> _.GetAwaiter().GetResult()
            |> requireOk "MCP recovery"
            |> ToolDispatchResult.state

        Expect.isTrue (ActionState.recoveryExhausted recovered) "unknown MCP work remains explicit"
        Expect.equal (toolCalls ()) 2 "reconciliation never repeats the remote call"
    finally
        Dispatcher.fence dispatcher
        |> _.GetAwaiter().GetResult()
        |> requireOk "dispatcher fence"

        mounted.dispose ()
        Expect.isTrue (disposed ()) "the mounted client is owner-disposed"

        try
            Directory.Delete(root, true)
        with _ ->
            ()

let tests =
    testList
        "Galatea.App.McpTests"
        [ testList
              "unit"
              [ testCase
                    "MCP pagination rejects a repeated cursor without spinning"
                    ``MCP pagination rejects a repeated cursor without spinning``
                testCase
                    "MCP call timeout closes the transport and fails later calls"
                    ``MCP call timeout closes the transport and fails later calls`` ]
          testList
              "e2e"
              [ testCase
                    "mounted MCP discovery and calls use one conservative action lifecycle"
                    ``mounted MCP discovery and calls use one conservative action lifecycle`` ] ]
