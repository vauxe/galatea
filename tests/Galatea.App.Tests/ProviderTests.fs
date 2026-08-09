module Galatea.App.ProviderTests

open System
open System.Collections.Concurrent
open System.IO
open System.Net
open System.Net.Sockets
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.App
open Galatea.Core
open Galatea.Runtime
open Galatea.App.ProviderProtocol

let private requireOk label =
    function
    | Ok value -> value
    | Error error -> failtestf "%s failed: %A" label error

let private contentLimits: ContentLimits =
    { maxParts = 16
      maxInlineUtf8Bytes = 32_768L
      maxReferencedBytes = 1024L * 1024L
      maxPreviewUtf8Bytes = 4096L }

let private stateLimits =
    StateLimits.tryCreate contentLimits { maxGoals = 8; maxMemoryItems = 8 } 16
    |> requireOk "state limits"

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
    ModelCallCapacity.tryCreate 10_000_000L modelResourceLimits
    |> requireOk "call capacity"

let private loopLimits =
    LoopLimits.tryCreate stateLimits callCapacity 1_000_000L 4096L
    |> requireOk "loop limits"

let private proposalLimits: ProposalLimits = { maxStateChanges = 8; maxActions = 8 }

let private exact maximum value =
    ExactText.tryCreate maximum value |> requireOk "exact text"

let private nonBlank value =
    exact 4096L value |> NonBlankText.tryCreate |> requireOk "non-blank text"

let private content value =
    [ AgentContent.Text(exact contentLimits.maxInlineUtf8Bytes value) ]
    |> StateContent.tryCreate contentLimits
    |> requireOk "state content"

let private digest value =
    ContentDigest.tryParse (String.replicate 64 value) |> requireOk "content digest"

let private createAgent () =
    let directory =
        Path.Combine(Path.GetTempPath(), "galatea-provider-test-" + Guid.NewGuid().ToString("N"))

    let creation: AgentCreation =
        { seed = exact 4096L "Be exact."
          seedSource = nonBlank "/agent/seed.md"
          defaultWorkingDirectory = nonBlank "/workspace"
          createdAt = Instant 1L
          contentLimits = contentLimits }

    Agent.create directory creation |> requireOk "agent creation"

let private source =
    let principal =
        AuthenticatedPrincipal.tryCreate "alice" "verified" |> requireOk "principal"

    EventSource.tryCreate "test-ingress" "messages" (Some principal)
    |> requireOk "event source"

let private admitAs upstreamIdentity input agent =
    let limits =
        AdmissionLimits.tryCreate contentLimits 8 8 10_000_000L 100_000L
        |> requireOk "admission limits"

    let occurrence: EventOccurrence =
        { upstreamIdentity = UpstreamIdentity.tryCreate upstreamIdentity |> requireOk "upstream identity"
          thread = Agent.defaultThread agent
          source = source
          kind = EventKind.Input
          content = [ AgentContent.Text(exact 4096L input) ]
          admittedAt = Instant 2L }

    Admission.admit limits agent occurrence
    |> requireOk "event admission"
    |> AdmissionResult.event

let private admit agent =
    admitAs "target-provider-input" "look up cats" agent

let private registry () =
    let publicationLimits =
        ToolPublicationLimits.tryCreate 1024L 4096L |> requireOk "publication limits"

    let actionBinding =
        ActionBinding.tryCreate "lookup-adapter" (digest "b") "lookup-authority" "lookup-credential"
        |> requireOk "tool binding"

    let attemptLimits =
        ActionAttemptLimits.tryCreate 4096L 4096L 1L 1L |> requireOk "tool limits"

    let reservation =
        ActionReservation.tryCreate 65_536L 16_384L 16_384L
        |> requireOk "tool reservation"

    let adapter =
        ToolAdapter.create (digest "b") (fun _ -> Error(content "not executed in provider test")) (fun _ _ ->
            Task.FromResult(ToolReconciliation.StillUnknown(None, Some ResourceUsage.zero)))

    let grant: ToolGrant =
        { binding = actionBinding
          limits = attemptLimits
          resources = actionResourceLimits
          reservation = reservation
          notificationRule = None
          safety =
            { effect = Some ActionEffectKind.ReadOnly
              repeatability = None
              conflicts = Some(ConflictScope.tryKnown 0 [] |> requireOk "empty conflict scope")
              recovery = Some RecoveryRule.ReconcileOnly } }

    ToolRegistry.tryCreate
        publicationLimits
        1
        [ { discovery =
              { name = "lookup"
                description = "Look up one subject."
                inputSchema = "{\"type\":\"object\",\"properties\":{\"q\":{\"type\":\"string\"}},\"required\":[\"q\"]}"
                adapter = adapter }
            grant = grant
            availability = ToolAvailability.Published } ]
    |> requireOk "tool registry"

let private targetBridge account registry client =
    ProviderBridge.tryCreate account contentLimits proposalLimits 1_000_000L (ToolRegistry.publications registry) client
    |> requireOk "target provider bridge"

let private targetSession account registry (client, close) =
    try
        targetBridge account registry client, close
    with _ ->
        close ()
        reraise ()

let private context agent event registry =
    let pending =
        State.readPending stateLimits agent (AgentEvent.id event)
        |> requireOk "pending state"

    let capabilities =
        ToolRegistry.capabilities registry
        |> ActionCapabilities.values
        |> fun values -> ActionCapability.Reply :: values
        |> ActionCapabilities.tryCreate 2
        |> requireOk "provider capabilities"
        |> ContextCapabilities.create Revision.initial

    let required =
        RequiredContextItem.create
            (RequiredContextRef.Limit(ProposalItemName.tryCreate "provider-limit" |> requireOk "limit name"))
            Revision.initial
            (content "provider work is bounded")

    let policy =
        SelectionPolicy.tryCreate
            (nonBlank "ordered current-state prefixes")
            [ CandidateKind.Goal; CandidateKind.History; CandidateKind.Memory ]
        |> requireOk "selection policy"

    let emptyPage kind =
        CandidatePage.tryCreate 0 kind [] None |> requireOk "empty page"

    let request =
        ContextRequest.tryCreate
            1
            (content "propose one transition")
            (content "return explicit state changes and unconditional actions")
            (PendingState.thread pending)
            (PendingState.views pending)
            event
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

let private freePort () =
    use listener = new TcpListener(IPAddress.Loopback, 0)
    listener.Start()
    let port = (listener.LocalEndpoint :?> IPEndPoint).Port
    listener.Stop()
    port

let private sse value = "data: " + value + "\n\n"

let private contractDigest tools =
    tools
    |> ToolRegistry.publications
    |> List.exactlyOne
    |> ToolPublication.contract
    |> ToolContractKey.digest
    |> ContentDigest.toText

let private toolTransition tools =
    sprintf
        """{"state_changes":[{"name":"cats-goal","type":"create_goal","content":[{"type":"text","text":"Find cats"}]}],"actions":[{"type":"tool","name":"lookup","digest":"%s","input":{"q":"cats"}}]}"""
        (contractDigest tools)

let private replyTransition text =
    sprintf
        """{"state_changes":[],"actions":[{"type":"reply","content":[{"type":"text","text":%s}]}]}"""
        (JsonSerializer.Serialize text)

let ``target reply rejects content the console cannot deliver`` () =
    let raw =
        """{"state_changes":[],"actions":[{"type":"reply","content":[{"type":"media","digest":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","media_type":"image/png","byte_length":1}]}]}"""

    match ProposalProjection.decode contentLimits proposalLimits [] raw with
    | Error failure ->
        Expect.stringContains failure "reply content must use text parts" "the decoder states the output capability"
    | Ok _ -> failtest "a console reply accepted content that its output adapter cannot deliver"

let private openAiWire tools =
    let arguments = toolTransition tools |> JsonSerializer.Serialize

    sse (
        sprintf
            """{"id":"chat_target","choices":[{"index":0,"delta":{"tool_calls":[{"index":0,"id":"call_target_native","type":"function","function":{"name":"galatea_transition","arguments":%s}}]},"finish_reason":"tool_calls"}],"usage":{"prompt_tokens":9,"completion_tokens":4,"prompt_tokens_details":{"cached_tokens":2,"cache_write_tokens":1}}}"""
            arguments
    )
    + sse "[DONE]"

let private anthropicWire tools =
    let arguments = toolTransition tools |> JsonSerializer.Serialize

    sse
        """{"type":"message_start","message":{"id":"msg_target","type":"message","role":"assistant","content":[],"stop_reason":null,"usage":{"input_tokens":10,"cache_read_input_tokens":2,"cache_creation_input_tokens":3}}}"""
    + sse
        """{"type":"content_block_start","index":0,"content_block":{"type":"thinking","thinking":"","signature":""}}"""
    + sse """{"type":"content_block_delta","index":0,"delta":{"type":"thinking_delta","thinking":"check"}}"""
    + sse """{"type":"content_block_delta","index":0,"delta":{"type":"signature_delta","signature":"SIG_TARGET"}}"""
    + sse """{"type":"content_block_stop","index":0}"""
    + sse
        """{"type":"content_block_start","index":1,"content_block":{"type":"tool_use","id":"toolu_target_native","name":"galatea_transition","input":{},"caller":{"type":"direct"}}}"""
    + sse (
        sprintf
            """{"type":"content_block_delta","index":1,"delta":{"type":"input_json_delta","partial_json":%s}}"""
            arguments
    )
    + sse """{"type":"content_block_stop","index":1}"""
    + sse """{"type":"message_delta","delta":{"stop_reason":"tool_use"},"usage":{"output_tokens":4}}"""
    + sse """{"type":"message_stop"}"""

let private withServer (response: string) (action: string -> ConcurrentQueue<string> -> unit) =
    let prefix = sprintf "http://localhost:%d/" (freePort ())
    use listener = new HttpListener()
    listener.Prefixes.Add prefix
    listener.Start()
    let requests = ConcurrentQueue<string>()

    let server =
        Task.Run(
            Func<Task>(fun () ->
                task {
                    let! context = listener.GetContextAsync()
                    use reader = new StreamReader(context.Request.InputStream)
                    requests.Enqueue(reader.ReadToEnd())
                    context.Response.StatusCode <- 200
                    context.Response.ContentType <- "text/event-stream"
                    let bytes = Encoding.UTF8.GetBytes response
                    do! context.Response.OutputStream.WriteAsync(bytes.AsMemory())
                    context.Response.OutputStream.Close()
                })
        )

    try
        action (prefix.TrimEnd '/') requests
        server.GetAwaiter().GetResult()
    finally
        listener.Stop()

type private ProviderReply =
    { body: string
      turnState: string option }

type private CapturedProviderRequest =
    { body: string
      authorization: string option
      turnState: string option
      lite: string option }

let private withProviderServer
    (replies: ProviderReply list)
    (action: string -> ConcurrentQueue<CapturedProviderRequest> -> unit)
    =
    let prefix = sprintf "http://localhost:%d/" (freePort ())
    use listener = new HttpListener()
    listener.Prefixes.Add prefix
    listener.Start()
    let requests = ConcurrentQueue<CapturedProviderRequest>()

    let server =
        Task.Run(
            Func<Task>(fun () ->
                task {
                    for reply in replies do
                        let! context = listener.GetContextAsync()
                        use buffer = new MemoryStream()
                        do! context.Request.InputStream.CopyToAsync buffer

                        let body =
                            match context.Request.Headers["Content-Encoding"] with
                            | null
                            | "" -> Encoding.UTF8.GetString(buffer.ToArray())
                            | _ -> "<compressed>"

                        requests.Enqueue
                            { body = body
                              authorization = context.Request.Headers["Authorization"] |> Option.ofObj
                              turnState = context.Request.Headers["x-codex-turn-state"] |> Option.ofObj
                              lite =
                                context.Request.Headers["x-openai-internal-codex-responses-lite"]
                                |> Option.ofObj }

                        reply.turnState
                        |> Option.iter (fun value -> context.Response.Headers["x-codex-turn-state"] <- value)

                        context.Response.StatusCode <- 200
                        context.Response.ContentType <- "text/event-stream"
                        let bytes = Encoding.UTF8.GetBytes reply.body
                        do! context.Response.OutputStream.WriteAsync(bytes.AsMemory())
                        context.Response.OutputStream.Close()
                })
        )

    try
        action (prefix.TrimEnd '/') requests
        server.GetAwaiter().GetResult()
    finally
        listener.Stop()

let private noOutput = OutputAdapter.create (fun _ _ -> Task.CompletedTask)

let private clock () =
    let mutable value = 10L

    fun () ->
        value <- value + 1L
        Instant value

let ``OpenAI Chat and Anthropic drive the validated target proposal path`` () =
    let publishedTools = registry ()

    let cases =
        [ ("openai-chat",
           openAiWire publishedTools,
           "call_target_native",
           { totalInputTokens = 9L
             outputTokens = 4L
             cacheReadTokens = 2L
             cacheWriteTokens = 1L })
          ("anthropic",
           anthropicWire publishedTools,
           "toolu_target_native",
           { totalInputTokens = 15L
             outputTokens = 4L
             cacheReadTokens = 2L
             cacheWriteTokens = 3L }) ]

    for provider, wire, nativeId, expectedUsage in cases do
        withServer wire (fun baseUrl requests ->
            let agent = createAgent ()
            let event = admit agent
            let tools = registry ()
            let modelContext = context agent event tools
            let account = provider + "-account"

            AuthorityGate.setRestriction agent account RestrictionDecision.Allowed (digest "c") (Instant 3L)
            |> requireOk "provider restriction"
            |> ignore

            let owner =
                DispatcherOwner.tryCreate (provider + "-dispatcher")
                |> requireOk "dispatcher owner"

            let dispatcher =
                Dispatcher.acquire agent owner CancellationToken.None
                |> fun work -> work.GetAwaiter().GetResult()
                |> requireOk "dispatcher acquisition"

            try
                let blobs = BlobStore.create contentLimits.maxReferencedBytes agent

                let client =
                    if String.Equals(provider, "openai-chat", StringComparison.Ordinal) then
                        OpenAiChat.create "model" baseUrl "key" 1_000_000 blobs None None
                    else
                        Anthropic.create "model" baseUrl "key" 1_000_000 blobs 512 None

                let bridge = targetBridge account tools client

                let mutable observation = None

                let decode callId bytes =
                    observation <-
                        ProviderBridge.observe callId bytes bridge
                        |> requireOk "provider observation"
                        |> Some

                    ProviderBridge.decode callId bytes bridge

                let result =
                    Loop.advance
                        loopLimits
                        (clock ())
                        decode
                        dispatcher
                        (ProviderBridge.adapter bridge)
                        noOutput
                        modelContext
                        CancellationToken.None
                    |> fun work -> work.GetAwaiter().GetResult()

                let transition =
                    match result with
                    | LoopResult.Committed(transition, ReplyDispatch.NoReply) -> transition
                    | other -> failtestf "%s did not commit its target tool proposal: %A" provider other

                let action = transition |> ValidatedTransition.actions |> List.exactlyOne

                match
                    transition
                    |> ValidatedTransition.changes
                    |> List.exactlyOne
                    |> AppliedStateChange.change
                with
                | AppliedChange.GoalCreated goal ->
                    Expect.equal
                        (goal |> Goal.content |> StateContent.content |> List.exactlyOne)
                        (AgentContent.Text(exact contentLimits.maxInlineUtf8Bytes "Find cats"))
                        (provider + " commits the explicit state change")
                | other -> failtestf "%s produced an unexpected target state change: %A" provider other

                match ValidatedAction.intent action with
                | ActionIntent.ToolCall request ->
                    let expectedContract =
                        ToolRegistry.publications tools |> List.exactlyOne |> ToolPublication.contract

                    Expect.equal
                        (ToolRequest.contract request)
                        expectedContract
                        (provider + " keeps the exact contract")

                    Expect.equal
                        (request |> ToolRequest.input |> StateContent.content |> List.exactlyOne)
                        (AgentContent.Text(exact contentLimits.maxInlineUtf8Bytes "{\"q\":\"cats\"}"))
                        (provider + " keeps exact tool JSON")
                | other -> failtestf "%s produced an unexpected target action: %A" provider other

                let recorded =
                    observation
                    |> Option.defaultWith (fun () -> failtest "target provider observation was not decoded")

                let response = ProviderObservation.response recorded
                Expect.equal response.termination ModelTermination.Complete (provider + " keeps termination")
                Expect.equal response.usage (Some expectedUsage) (provider + " keeps normalized usage")

                let artifact =
                    response.artifact
                    |> Option.defaultWith (fun () -> failtestf "%s lost its native artifact" provider)

                Expect.stringContains artifact nativeId (provider + " keeps its native tool id")

                if String.Equals(provider, "anthropic", StringComparison.Ordinal) then
                    Expect.stringContains artifact "SIG_TARGET" "Anthropic keeps opaque signed thinking"

                let requestBody = requests |> Seq.exactlyOne
                Expect.stringContains requestBody "alice" (provider + " receives authenticated source identity")
                Expect.stringContains requestBody "verified" (provider + " receives source assurance")
                Expect.stringContains requestBody "lookup" (provider + " receives the configured target tool")
            finally
                Dispatcher.fence dispatcher
                |> fun work -> work.GetAwaiter().GetResult()
                |> requireOk "dispatcher fence")

    let limitedAgent = createAgent ()
    let limitedEvent = admit limitedAgent
    let limitedTools = registry ()
    let limitedContext = context limitedAgent limitedEvent limitedTools
    let limitedAccount = "limited-account"

    AuthorityGate.setRestriction limitedAgent limitedAccount RestrictionDecision.Allowed (digest "d") (Instant 4L)
    |> requireOk "limited provider restriction"
    |> ignore

    let limitedOwner =
        DispatcherOwner.tryCreate "limited-dispatcher"
        |> requireOk "limited dispatcher owner"

    let limitedDispatcher =
        Dispatcher.acquire limitedAgent limitedOwner CancellationToken.None
        |> fun work -> work.GetAwaiter().GetResult()
        |> requireOk "limited dispatcher acquisition"

    try
        let wireBinding: ProviderBinding =
            { identity = ModelIdentity "limited-model"
              provider = "limited-provider"
              endpoint = "local"
              credentialPrincipal = "limited-credential"
              authorityRevision = AuthorityRevision "unused-by-target" }

        let partial =
            ModelResponse.ofParts
                [ ModelResponsePart.ModelContent(ContentPart.Text "partial result") ]
                (Some "opaque-partial-state")
            |> ModelResponse.withTermination ModelTermination.OutputLimit
            |> ModelResponse.withUsage
                { totalInputTokens = 7L
                  outputTokens = 8L
                  cacheReadTokens = 0L
                  cacheWriteTokens = 0L }

        let client: ModelClient =
            { binding = wireBinding
              respond = fun _ _ -> Task.FromResult partial }

        let bridge =
            ProviderBridge.tryCreate
                limitedAccount
                contentLimits
                proposalLimits
                1_000_000L
                (ToolRegistry.publications limitedTools)
                client
            |> requireOk "limited target provider"

        let mutable observedTermination = None

        let decode callId bytes =
            observedTermination <-
                ProviderBridge.observe callId bytes bridge
                |> requireOk "limited provider observation"
                |> ProviderObservation.response
                |> _.termination
                |> Some

            ProviderBridge.decode callId bytes bridge

        let result =
            Loop.advance
                loopLimits
                (clock ())
                decode
                limitedDispatcher
                (ProviderBridge.adapter bridge)
                noOutput
                limitedContext
                CancellationToken.None
            |> fun work -> work.GetAwaiter().GetResult()

        Expect.equal result LoopResult.InvalidProposal "output-limited text never becomes a target reply"

        Expect.equal
            observedTermination
            (Some ModelTermination.OutputLimit)
            "the rejected target response still retains exact termination evidence"
    finally
        Dispatcher.fence limitedDispatcher
        |> fun work -> work.GetAwaiter().GetResult()
        |> requireOk "limited dispatcher fence"

let private responsesReply responseId text =
    let arguments = replyTransition text |> JsonSerializer.Serialize

    let item =
        sprintf
            """{"id":"%s-call","type":"function_call","status":"completed","call_id":"%s-native","name":"galatea_transition","arguments":%s}"""
            responseId
            responseId
            arguments

    sse (sprintf """{"type":"response.created","response":{"id":"%s","status":"in_progress"}}""" responseId)
    + sse (
        sprintf
            """{"type":"response.completed","response":{"id":"%s","status":"completed","output":[%s],"usage":{"input_tokens":11,"input_tokens_details":{"cached_tokens":3,"cache_write_tokens":5},"output_tokens":7,"total_tokens":18}}}"""
            responseId
            item
    )

let private chatGptReply responseId text =
    let arguments = replyTransition text |> JsonSerializer.Serialize

    sse (
        sprintf
            """{"type":"response.output_item.done","item":{"type":"function_call","call_id":"%s-native","name":"galatea_transition","arguments":%s}}"""
            responseId
            arguments
    )
    + sse (
        sprintf
            """{"type":"response.completed","response":{"id":"%s","end_turn":true,"usage":{"input_tokens":5,"input_tokens_details":{"cached_tokens":1,"cache_write_tokens":0},"output_tokens":2,"total_tokens":7}}}"""
            responseId
    )

let private chatGptTextReply responseId text =
    sse (
        sprintf
            """{"type":"response.output_item.done","item":{"type":"message","role":"assistant","content":[{"type":"output_text","text":%s}]}}"""
            (JsonSerializer.Serialize text)
    )
    + sse (
        sprintf
            """{"type":"response.completed","response":{"id":"%s","end_turn":true,"usage":{"input_tokens":5,"input_tokens_details":{"cached_tokens":1,"cache_write_tokens":0},"output_tokens":2,"total_tokens":7}}}"""
            responseId
    )

let private withDispatcher agent account ownerName action =
    AuthorityGate.setRestriction agent account RestrictionDecision.Allowed (digest "e") (Instant 3L)
    |> requireOk "provider restriction"
    |> ignore

    let owner = DispatcherOwner.tryCreate ownerName |> requireOk "dispatcher owner"

    let dispatcher =
        Dispatcher.acquire agent owner CancellationToken.None
        |> fun work -> work.GetAwaiter().GetResult()
        |> requireOk "dispatcher acquisition"

    try
        action dispatcher
    finally
        Dispatcher.fence dispatcher
        |> fun work -> work.GetAwaiter().GetResult()
        |> requireOk "dispatcher fence"

let private advanceTarget now dispatcher bridge modelContext =
    let mutable observation = None

    let decode callId bytes =
        observation <-
            ProviderBridge.observe callId bytes bridge
            |> requireOk "provider observation"
            |> Some

        ProviderBridge.decode callId bytes bridge

    let result =
        Loop.advance
            loopLimits
            now
            decode
            dispatcher
            (ProviderBridge.adapter bridge)
            noOutput
            modelContext
            CancellationToken.None
        |> fun work -> work.GetAwaiter().GetResult()

    let response =
        observation
        |> Option.defaultWith (fun () -> failtest "target provider observation was not decoded")
        |> ProviderObservation.response

    result, response

let private expectDelivered provider (result, response) =
    match result with
    | LoopResult.Committed(_, ReplyDispatch.Delivered _) -> ()
    | other -> failtestf "%s did not deliver its target reply: %A" provider other

    Expect.equal response.termination ModelTermination.Complete (provider + " keeps completion")

let ``Codex authentication refuses an oversized credential file`` () =
    let directory =
        Path.Combine(Path.GetTempPath(), "galatea-codex-auth-limit-" + Guid.NewGuid().ToString("N"))

    Directory.CreateDirectory directory |> ignore

    try
        let path = Path.Combine(directory, "auth.json")

        use stream =
            new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None)

        stream.SetLength(1024L * 1024L + 1L)
        stream.Flush true
        stream.Close()

        Expect.isNone
            (CodexAuth.createSource 4096 path "galatea")
            "credential discovery stays within the fixed input bound"
    finally
        Directory.Delete(directory, true)

let ``ChatGPT turn changes clear all transport continuation state`` () =
    let state = ChatGptTransport.createChatGptSessionState (Some 1000L)

    try
        let first = ModelTurnId.fromIdentity "first"
        let second = ModelTurnId.fromIdentity "second"

        ChatGptTransport.selectChatGptTurn state (Some first)
        ChatGptTransport.captureChatGptTurnState state "turn-state"
        state.previous <- Some("request", "response", [])
        ChatGptTransport.selectChatGptTurn state (Some second)

        Expect.isNone state.turnState "provider turn state cannot cross the logical turn boundary"
        Expect.isNone state.previous "response continuation cannot cross the logical turn boundary"

        ChatGptTransport.captureChatGptTurnState state "unbound-turn-state"
        state.previous <- Some("unbound-request", "unbound-response", [])
        ChatGptTransport.selectChatGptTurn state None

        Expect.isNone state.turnState "an unbound frame cannot inherit provider turn state"
        Expect.isNone state.previous "an unbound frame cannot inherit response continuation"
    finally
        ChatGptTransport.closeChatGptSessionState state

let ``Responses and explicit ChatGPT dialects drive target replies without transport state leakage`` () =
    withProviderServer
        [ { body = responsesReply "responses-target" "responses reply"
            turnState = None } ]
        (fun baseUrl requests ->
            let agent = createAgent ()
            let event = admit agent
            let tools = registry ()
            let account = "responses-account"

            withDispatcher agent account "responses-dispatcher" (fun dispatcher ->
                let bridge =
                    OpenAiResponses.create
                        "responses-model"
                        baseUrl
                        "responses-key"
                        1_000_000
                        (BlobStore.create contentLimits.maxReferencedBytes agent)
                        None
                        None
                    |> targetBridge account tools

                let binding = bridge |> ProviderBridge.adapter |> ModelAdapter.binding
                Expect.equal (ModelBinding.provider binding) "openai-responses" "Responses stays explicit"

                advanceTarget (clock ()) dispatcher bridge (context agent event tools)
                |> expectDelivered "OpenAI Responses"

                let request = requests |> Seq.exactlyOne
                Expect.equal request.authorization (Some "Bearer responses-key") "Responses uses its API credential"
                Expect.stringContains request.body "\"store\":false" "Responses replay remains provider-local"))

    withProviderServer
        [ { body = chatGptTextReply "standard-rejected" "not a transition"
            turnState = Some "transport-only-turn" }
          { body = chatGptReply "standard-one" "standard first"
            turnState = None }
          { body = chatGptReply "standard-two" "standard second"
            turnState = None } ]
        (fun baseUrl requests ->
            let agent = createAgent ()
            let firstEvent = admit agent
            let tools = registry ()
            let account = "chatgpt-standard-account"
            let mutable bearer = "first-bearer"
            let now = clock ()

            let rec source: CodexAuth.Source =
                { authorize =
                    fun cancellation ->
                        cancellation.ThrowIfCancellationRequested()

                        Task.FromResult
                            { headers = [ "Authorization", "Bearer " + bearer ]
                              onUnauthorized = None }
                  bindingKey = "stable-chatgpt-principal"
                  sessionId = "target-standard-session"
                  newSession = fun () -> source }

            withDispatcher agent account "chatgpt-standard-dispatcher" (fun dispatcher ->
                let bridge, close =
                    OpenAiResponses.createChatGptSessionAt
                        baseUrl
                        "standard-model"
                        1_000_000
                        (TimeSpan.FromMinutes 60.0)
                        source
                        (BlobStore.create contentLimits.maxReferencedBytes agent)
                        None
                    |> targetSession account tools

                try
                    let binding = bridge |> ProviderBridge.adapter |> ModelAdapter.binding
                    Expect.equal (ModelBinding.provider binding) "openai-chatgpt" "standard stays explicit"

                    Expect.equal
                        (ModelBinding.credentialBinding binding)
                        (ModelCommon.credFingerprint baseUrl source.bindingKey)
                        "the target attempt binds the stable principal, not the rotating bearer"

                    let rejected, _ =
                        advanceTarget now dispatcher bridge (context agent firstEvent tools)

                    Expect.equal
                        rejected
                        LoopResult.InvalidProposal
                        "a rejected reply leaves the durable event pending"

                    advanceTarget (clock ()) dispatcher bridge (context agent firstEvent tools)
                    |> expectDelivered "ChatGPT standard first turn"

                    bearer <- "second-bearer"

                    let secondEvent = admitAs "target-provider-input-2" "follow up" agent

                    advanceTarget now dispatcher bridge (context agent secondEvent tools)
                    |> expectDelivered "ChatGPT standard second turn"
                finally
                    close ())

            let captured = requests |> Seq.toArray
            Expect.equal captured.Length 3 "standard retries the same event before starting another"
            Expect.equal captured[0].authorization (Some "Bearer first-bearer") "the first bearer is resolved at send"

            Expect.equal
                captured[1].turnState
                (Some "transport-only-turn")
                "provider continuation remains inside one durable event across model-call retries"

            Expect.equal
                captured[2].authorization
                (Some "Bearer second-bearer")
                "the rotated bearer is resolved at send"

            Expect.equal captured[0].lite None "standard does not carry the Lite selector"

            Expect.equal captured[2].turnState None "provider turn state is reset before the next durable target event")

    withProviderServer
        [ { body = chatGptReply "lite-target" "lite reply"
            turnState = None } ]
        (fun baseUrl requests ->
            let agent = createAgent ()
            let event = admit agent
            let tools = registry ()
            let account = "chatgpt-lite-account"

            let rec source: CodexAuth.Source =
                { authorize =
                    fun cancellation ->
                        cancellation.ThrowIfCancellationRequested()

                        Task.FromResult
                            { headers = [ "Authorization", "Bearer lite-bearer" ]
                              onUnauthorized = None }
                  bindingKey = "stable-lite-principal"
                  sessionId = "target-lite-session"
                  newSession = fun () -> source }

            withDispatcher agent account "chatgpt-lite-dispatcher" (fun dispatcher ->
                let bridge, close =
                    OpenAiResponses.createChatGptLiteSessionAt
                        baseUrl
                        "lite-model"
                        1_000_000
                        (TimeSpan.FromMinutes 60.0)
                        source
                        (BlobStore.create contentLimits.maxReferencedBytes agent)
                        None
                    |> targetSession account tools

                try
                    let binding = bridge |> ProviderBridge.adapter |> ModelAdapter.binding
                    Expect.equal (ModelBinding.provider binding) "openai-chatgpt-lite" "Lite stays explicit"

                    advanceTarget (clock ()) dispatcher bridge (context agent event tools)
                    |> expectDelivered "ChatGPT Lite"
                finally
                    close ())

            let request = requests |> Seq.exactlyOne
            Expect.equal request.lite (Some "true") "Lite carries only its explicit protocol selector")

let tests =
    testList
        "Galatea.App.ProviderTests"
        [ testList
              "unit"
              [ testCase
                    "target reply rejects content the console cannot deliver"
                    ``target reply rejects content the console cannot deliver``
                testCase
                    "Codex authentication refuses an oversized credential file"
                    ``Codex authentication refuses an oversized credential file``
                testCase
                    "ChatGPT turn changes clear all transport continuation state"
                    ``ChatGPT turn changes clear all transport continuation state`` ]
          testList
              "integration"
              [ testCase
                    "OpenAI Chat and Anthropic drive the validated target proposal path"
                    ``OpenAI Chat and Anthropic drive the validated target proposal path``
                testCase
                    "Responses and explicit ChatGPT dialects drive target replies without transport state leakage"
                    ``Responses and explicit ChatGPT dialects drive target replies without transport state leakage`` ] ]
