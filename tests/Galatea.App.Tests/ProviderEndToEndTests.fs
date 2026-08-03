module Galatea.App.ProviderEndToEndTests

open System
open System.Collections.Concurrent
open System.IO
open System.Net
open System.Net.Sockets
open System.Net.WebSockets
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.Core
open Galatea.Runtime
open Galatea.App
open Galatea.App.UnitTestSupport

let private freePort () =
    use listener = new TcpListener(IPAddress.Loopback, 0)
    listener.Start()
    let port = (listener.LocalEndpoint :?> IPEndPoint).Port
    listener.Stop()
    port

let private sse json = "data: " + json + "\n\n"
let private jsonString value = JsonSerializer.Serialize value
let private responseLimit = 16 * 1024 * 1024

let private responseText (response: ModelResponse) =
    response.parts
    |> List.choose (function
        | ModelContent(Text text) -> Some text
        | ModelContent(Referenced reference) -> Some(ContentRef.render reference)
        | ModelContent(Image _) -> None
        | ModelToolCall _ -> None)
    |> String.concat ""

let private responseCalls (response: ModelResponse) =
    response.parts
    |> List.choose (function
        | ModelContent _ -> None
        | ModelToolCall call -> Some call)

let private chatText text =
    sse (
        sprintf
            """{"id":"chatcmpl_text","choices":[{"index":0,"delta":{"reasoning_content":"not replayable on this wire","content":%s},"finish_reason":"stop"}],"usage":null}"""
            (jsonString text)
    )
    + sse
        """{"id":"chatcmpl_text","choices":[],"usage":{"prompt_tokens":11,"completion_tokens":7,"prompt_tokens_details":{"cached_tokens":3,"cache_write_tokens":5}}}"""
    + sse "[DONE]"

let private chatValidationFailure =
    """{"error":{"message":"Invalid request.","type":"invalid_request_error","code":"invalid_request"}}"""

let private chatRefusal text =
    sse (
        sprintf
            """{"id":"chatcmpl_refusal","choices":[{"index":0,"delta":{"role":"assistant","refusal":%s},"finish_reason":"stop"}]}"""
            (jsonString text)
    )
    + sse "[DONE]"

let private chatToolWithId providerId name args =
    sse (
        sprintf
            """{"id":"chatcmpl_tool","choices":[{"index":0,"delta":{"tool_calls":[{"index":0,"id":%s,"type":"function","function":{"name":%s,"arguments":%s}}]},"finish_reason":"tool_calls"}],"usage":null}"""
            (jsonString providerId)
            (jsonString name)
            (jsonString args)
    )
    + sse "[DONE]"

let private chatTool name args = chatToolWithId "call_tool" name args

let private chatLegacyFunctionCall =
    sse
        """{"id":"chatcmpl_legacy","choices":[{"index":0,"delta":{"function_call":{"name":"remember","arguments":"{\"content\":\"must not run\"}"}},"finish_reason":"stop"}],"usage":null}"""
    + sse "[DONE]"

let private chatOutputLimit text =
    sse (
        sprintf
            """{"id":"chatcmpl_limit","choices":[{"index":0,"delta":{"content":%s},"finish_reason":"length"}],"usage":null}"""
            (jsonString text)
    )
    + sse "[DONE]"

let private responsesCreated responseId =
    sse (sprintf """{"type":"response.created","response":{"id":%s,"status":"in_progress"}}""" (jsonString responseId))

let private responsesMessageItem itemId outputIndex text status =
    let part =
        sprintf """{"type":"output_text","text":%s,"annotations":[]}""" (jsonString text)

    let item =
        sprintf
            """{"id":%s,"type":"message","status":%s,"role":"assistant","content":[%s]}"""
            (jsonString itemId)
            (jsonString status)
            part

    let wire =
        sse (
            sprintf
                """{"type":"response.output_item.added","output_index":%d,"item":{"id":%s,"type":"message","status":"in_progress","role":"assistant","content":[]}}"""
                outputIndex
                (jsonString itemId)
        )
        + sse (
            sprintf
                """{"type":"response.content_part.added","item_id":%s,"output_index":%d,"content_index":0,"part":{"type":"output_text","text":"","annotations":[]}}"""
                (jsonString itemId)
                outputIndex
        )
        + sse (
            sprintf
                """{"type":"response.output_text.delta","item_id":%s,"output_index":%d,"content_index":0,"delta":%s}"""
                (jsonString itemId)
                outputIndex
                (jsonString text)
        )
        + sse (
            sprintf
                """{"type":"response.output_text.done","item_id":%s,"output_index":%d,"content_index":0,"text":%s,"logprobs":[]}"""
                (jsonString itemId)
                outputIndex
                (jsonString text)
        )
        + sse (
            sprintf
                """{"type":"response.content_part.done","item_id":%s,"output_index":%d,"content_index":0,"part":%s}"""
                (jsonString itemId)
                outputIndex
                part
        )
        + sse (sprintf """{"type":"response.output_item.done","output_index":%d,"item":%s}""" outputIndex item)

    wire, item

let private responsesFunctionItem itemId outputIndex callId name arguments attribution =
    let item =
        sprintf
            """{"id":%s,"type":"function_call","status":"completed","call_id":%s,"name":%s,"arguments":%s%s}"""
            (jsonString itemId)
            (jsonString callId)
            (jsonString name)
            (jsonString arguments)
            attribution

    let wire =
        sse (
            sprintf
                """{"type":"response.output_item.added","output_index":%d,"item":{"id":%s,"type":"function_call","status":"in_progress","call_id":%s,"name":%s,"arguments":""%s}}"""
                outputIndex
                (jsonString itemId)
                (jsonString callId)
                (jsonString name)
                attribution
        )
        + sse (
            sprintf
                """{"type":"response.function_call_arguments.delta","item_id":%s,"output_index":%d,"delta":%s}"""
                (jsonString itemId)
                outputIndex
                (jsonString arguments)
        )
        + sse (
            sprintf
                """{"type":"response.function_call_arguments.done","item_id":%s,"output_index":%d,"name":%s,"arguments":%s}"""
                (jsonString itemId)
                outputIndex
                (jsonString name)
                (jsonString arguments)
        )
        + sse (sprintf """{"type":"response.output_item.done","output_index":%d,"item":%s}""" outputIndex item)

    wire, item

let private responsesTerminal eventType responseId status items tail =
    sse (
        sprintf
            """{"type":%s,"response":{"id":%s,"status":%s,"output":[%s]%s}}"""
            (jsonString eventType)
            (jsonString responseId)
            (jsonString status)
            (String.concat "," items)
            tail
    )

let private responsesText text =
    let itemWire, item = responsesMessageItem "msg_1" 0 text "completed"

    responsesCreated "resp_1"
    + itemWire
    + responsesTerminal
        "response.completed"
        "resp_1"
        "completed"
        [ item ]
        ",\"usage\":{\"input_tokens\":11,\"input_tokens_details\":{\"cached_tokens\":3,\"cache_write_tokens\":5},\"output_tokens\":7,\"total_tokens\":18}"

let private incompleteResponsesStream text =
    let item =
        sprintf
            """{"id":"msg_partial","type":"message","status":"completed","role":"assistant","content":[{"type":"output_text","text":%s,"annotations":[]}]}"""
            (jsonString text)

    sse """{"type":"response.created","response":{"id":"resp_partial","status":"in_progress"}}"""
    + sse
        """{"type":"response.output_item.added","output_index":0,"item":{"id":"msg_partial","type":"message","status":"in_progress","role":"assistant","content":[]}}"""
    + sse (
        sprintf
            """{"type":"response.output_text.delta","item_id":"msg_partial","output_index":0,"delta":%s}"""
            (jsonString text)
    )
    + sse (
        sprintf
            """{"type":"response.completed","response":{"id":"resp_partial","status":"completed","output":[%s]}}"""
            item
    )

let private anthropicText text =
    sse
        """{"type":"message_start","message":{"id":"msg_text","type":"message","role":"assistant","content":[],"stop_reason":null,"usage":{"input_tokens":11,"cache_read_input_tokens":13}}}"""
    + sse """{"type":"content_block_start","index":0,"content_block":{"type":"text","text":""}}"""
    + sse (
        sprintf """{"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":%s}}""" (jsonString text)
    )
    + sse """{"type":"content_block_stop","index":0}"""
    + sse
        """{"type":"message_delta","delta":{"stop_reason":"end_turn"},"usage":{"input_tokens":0,"output_tokens":7,"cache_read_input_tokens":0,"cache_creation_input_tokens":17}}"""
    + sse """{"type":"message_stop"}"""

let private anthropicOverflowUsage text =
    sse
        """{"type":"message_start","message":{"id":"msg_usage_overflow","type":"message","role":"assistant","content":[],"stop_reason":null,"usage":{"input_tokens":9223372036854775807,"cache_read_input_tokens":1}}}"""
    + sse """{"type":"content_block_start","index":0,"content_block":{"type":"text","text":""}}"""
    + sse (
        sprintf """{"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":%s}}""" (jsonString text)
    )
    + sse """{"type":"content_block_stop","index":0}"""
    + sse """{"type":"message_delta","delta":{"stop_reason":"end_turn"},"usage":{"output_tokens":1}}"""
    + sse """{"type":"message_stop"}"""

let private anthropicMalformedUsage text =
    sse
        """{"type":"message_start","message":{"id":"msg_usage_malformed","type":"message","role":"assistant","content":[],"stop_reason":null,"usage":{"input_tokens":11,"cache_read_input_tokens":"invalid"}}}"""
    + sse """{"type":"content_block_start","index":0,"content_block":{"type":"text","text":""}}"""
    + sse (
        sprintf """{"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":%s}}""" (jsonString text)
    )
    + sse """{"type":"content_block_stop","index":0}"""
    + sse """{"type":"message_delta","delta":{"stop_reason":"end_turn"},"usage":{"output_tokens":1}}"""
    + sse """{"type":"message_stop"}"""

let private responsesOutputLimit text =
    let itemWire, item = responsesMessageItem "msg_limit" 0 text "incomplete"

    responsesCreated "resp_limit"
    + itemWire
    + responsesTerminal
        "response.incomplete"
        "resp_limit"
        "incomplete"
        [ item ]
        ",\"incomplete_details\":{\"reason\":\"max_output_tokens\"}"

let private anthropicTruncated reason text =
    sse
        """{"type":"message_start","message":{"id":"msg_truncated","type":"message","role":"assistant","content":[],"stop_reason":null,"usage":{"input_tokens":11}}}"""
    + sse """{"type":"content_block_start","index":0,"content_block":{"type":"text","text":""}}"""
    + sse (
        sprintf """{"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":%s}}""" (jsonString text)
    )
    + sse """{"type":"content_block_stop","index":0}"""
    + sse (
        sprintf
            """{"type":"message_delta","delta":{"stop_reason":%s},"usage":{"output_tokens":7}}"""
            (jsonString reason)
    )
    + sse """{"type":"message_stop"}"""

let private anthropicThinkingTool =
    sse
        """{"type":"message_start","message":{"id":"msg_tool","type":"message","role":"assistant","content":[],"stop_reason":null,"usage":{"input_tokens":11}}}"""
    + sse
        """{"type":"content_block_start","index":0,"content_block":{"type":"thinking","thinking":"","signature":""}}"""
    + sse """{"type":"content_block_delta","index":0,"delta":{"type":"thinking_delta","thinking":"consider"}}"""
    + sse """{"type":"content_block_delta","index":0,"delta":{"type":"signature_delta","signature":"SIG_STREAM"}}"""
    + sse """{"type":"content_block_stop","index":0}"""
    + sse
        """{"type":"content_block_start","index":1,"content_block":{"type":"tool_use","id":"toolu_stream","name":"lookup","input":{},"caller":{"type":"direct"}}}"""
    + sse
        """{"type":"content_block_delta","index":1,"delta":{"type":"input_json_delta","partial_json":"{\"q\":\"cats\"}"}}"""
    + sse """{"type":"content_block_stop","index":1}"""
    + sse """{"type":"message_delta","delta":{"stop_reason":"tool_use"},"usage":{"output_tokens":7}}"""
    + sse """{"type":"message_stop"}"""

let private anthropicRefusal =
    sse
        """{"type":"message_start","message":{"id":"msg_refusal","type":"message","role":"assistant","content":[],"stop_reason":null,"usage":{"input_tokens":11}}}"""
    + sse
        """{"type":"message_delta","delta":{"stop_reason":"refusal","stop_details":{"type":"refusal","category":"cyber","explanation":"declined by classifier"}},"usage":{"output_tokens":0}}"""
    + sse """{"type":"message_stop"}"""

let private anthropicPartialRefusal =
    sse
        """{"type":"message_start","message":{"id":"msg_partial_refusal","type":"message","role":"assistant","content":[],"stop_reason":null,"usage":{"input_tokens":11}}}"""
    + sse """{"type":"content_block_start","index":0,"content_block":{"type":"text","text":""}}"""
    + sse """{"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"discard me"}}"""
    + sse """{"type":"content_block_stop","index":0}"""
    + sse
        """{"type":"message_delta","delta":{"stop_reason":"refusal","stop_details":{"type":"refusal","category":"cyber","explanation":"declined by classifier"}},"usage":{"output_tokens":2}}"""
    + sse """{"type":"message_stop"}"""

let private anthropicBlockAfterMessageDelta =
    sse
        """{"type":"message_start","message":{"id":"msg_bad_phase","type":"message","role":"assistant","content":[],"stop_reason":null,"usage":{"input_tokens":11}}}"""
    + sse """{"type":"message_delta","delta":{"stop_reason":null},"usage":{"output_tokens":0}}"""
    + sse """{"type":"content_block_start","index":0,"content_block":{"type":"text","text":""}}"""
    + sse """{"type":"content_block_stop","index":0}"""
    + sse """{"type":"message_delta","delta":{"stop_reason":"end_turn"},"usage":{"output_tokens":0}}"""
    + sse """{"type":"message_stop"}"""

let private anthropicDeltaWithoutStart =
    sse
        """{"type":"message_start","message":{"id":"msg_bad","type":"message","role":"assistant","content":[],"stop_reason":null,"usage":{"input_tokens":11}}}"""
    + sse """{"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"orphan"}}"""
    + sse """{"type":"content_block_stop","index":0}"""
    + sse """{"type":"message_delta","delta":{"stop_reason":"end_turn"},"usage":{"output_tokens":1}}"""
    + sse """{"type":"message_stop"}"""

let private anthropicStream messageId contentEvents terminalDelta =
    sse (
        sprintf
            """{"type":"message_start","message":{"id":%s,"type":"message","role":"assistant","content":[],"stop_reason":null,"usage":{"input_tokens":1}}}"""
            (jsonString messageId)
    )
    + contentEvents
    + sse (sprintf """{"type":"message_delta","delta":%s,"usage":{"output_tokens":1}}""" terminalDelta)
    + sse """{"type":"message_stop"}"""

let private anthropicSignedThinking messageId lateDelta =
    anthropicStream
        messageId
        (sse
            """{"type":"content_block_start","index":0,"content_block":{"type":"thinking","thinking":"","signature":""}}"""
         + sse """{"type":"content_block_delta","index":0,"delta":{"type":"thinking_delta","thinking":"consider"}}"""
         + sse """{"type":"content_block_delta","index":0,"delta":{"type":"signature_delta","signature":"SIG"}}"""
         + lateDelta
         + sse """{"type":"content_block_stop","index":0}""")
        """{"stop_reason":"end_turn"}"""

let private withCapturedServer
    (script: (int * string) list)
    (action: string -> ConcurrentQueue<string> -> ConcurrentQueue<string> -> ConcurrentQueue<string> -> unit)
    =
    let prefix = sprintf "http://localhost:%d/" (freePort ())
    use listener = new HttpListener()
    listener.Prefixes.Add prefix
    listener.Start()
    let requests = ConcurrentQueue<string>()
    let authorizations = ConcurrentQueue<string>()
    let turnStates = ConcurrentQueue<string>()
    let responses = ConcurrentQueue<int * string> script

    let thread =
        Thread(
            ThreadStart(fun () ->
                try
                    while listener.IsListening do
                        let context = listener.GetContext()
                        use reader = new StreamReader(context.Request.InputStream)
                        requests.Enqueue(reader.ReadToEnd())

                        authorizations.Enqueue(
                            context.Request.Headers["Authorization"]
                            |> Option.ofObj
                            |> Option.defaultValue ""
                        )

                        turnStates.Enqueue(
                            context.Request.Headers["x-codex-turn-state"]
                            |> Option.ofObj
                            |> Option.defaultValue ""
                        )

                        let status, body =
                            match responses.TryDequeue() with
                            | true, response -> response
                            | _ -> 500, "{\"error\":\"unexpected request\"}"

                        context.Response.StatusCode <- status

                        context.Response.ContentType <-
                            if status = 200 then
                                "text/event-stream"
                            else
                                "application/json"

                        let bytes = Encoding.UTF8.GetBytes body
                        context.Response.OutputStream.Write(bytes, 0, bytes.Length)
                        context.Response.OutputStream.Close()
                with _ ->
                    ()),
            IsBackground = true
        )

    thread.Start()

    try
        action (prefix.TrimEnd '/') requests authorizations turnStates
    finally
        listener.Stop()

let private withServer (script: (int * string) list) (action: string -> ConcurrentQueue<string> -> unit) =
    withCapturedServer script (fun baseUrl requests _ _ -> action baseUrl requests)

let private receiveWebSocketText (socket: WebSocket) =
    try
        use message = new MemoryStream()
        let buffer = Array.zeroCreate<byte> 1024
        let mutable complete = false
        let mutable closed = false

        while not complete && not closed do
            let part =
                socket.ReceiveAsync(ArraySegment<byte>(buffer), CancellationToken.None)
                |> _.GetAwaiter().GetResult()

            match part.MessageType with
            | WebSocketMessageType.Text ->
                message.Write(buffer, 0, part.Count)
                complete <- part.EndOfMessage
            | WebSocketMessageType.Close -> closed <- true
            | _ -> failwith "expected a text WebSocket request"

        if closed then
            None
        else
            Some(Encoding.UTF8.GetString(message.ToArray()))
    with :? WebSocketException ->
        None

let private sendWebSocketText (socket: WebSocket) (payload: string) =
    let bytes = Encoding.UTF8.GetBytes payload

    socket.SendAsync(ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, CancellationToken.None)
    |> _.GetAwaiter().GetResult()

let private withWebSocketServer
    (script: string list list)
    (action: string -> ConcurrentQueue<string> -> ConcurrentQueue<string> -> ConcurrentQueue<string> -> unit)
    =
    let prefix = sprintf "http://localhost:%d/" (freePort ())
    use listener = new HttpListener()
    listener.Prefixes.Add prefix
    listener.Start()
    let requests = ConcurrentQueue<string>()
    let betaHeaders = ConcurrentQueue<string>()
    let authorizations = ConcurrentQueue<string>()
    let serverError: exn option ref = ref None

    let thread =
        Thread(
            ThreadStart(fun () ->
                try
                    let context = listener.GetContext()

                    betaHeaders.Enqueue(
                        context.Request.Headers["OpenAI-Beta"] |> Option.ofObj |> Option.defaultValue ""
                    )

                    authorizations.Enqueue(
                        context.Request.Headers["Authorization"]
                        |> Option.ofObj
                        |> Option.defaultValue ""
                    )

                    let webSocket = context.AcceptWebSocketAsync(null).GetAwaiter().GetResult()
                    use socket = webSocket.WebSocket
                    let mutable receiving = true

                    for response in script do
                        if receiving then
                            match receiveWebSocketText socket with
                            | Some request ->
                                requests.Enqueue request

                                for event in response do
                                    sendWebSocketText socket event
                            | None -> receiving <- false
                with error ->
                    serverError.Value <- Some error),
            IsBackground = true
        )

    thread.Start()

    try
        action (prefix.TrimEnd '/') requests betaHeaders authorizations
    finally
        listener.Stop()
        thread.Join(TimeSpan.FromSeconds 5.0) |> ignore

    match serverError.Value with
    | Some error -> raise error
    | None -> ()

let private codexWebSocketBody input =
    sprintf
        """{"model":"gpt-5","instructions":"be exact","input":%s,"store":false,"stream":true,"include":["reasoning.encrypted_content"],"prompt_cache_key":"session","tool_choice":"auto","parallel_tool_calls":true}"""
        input

let private subscriptionAuthorize _ : Task<ModelCommon.RequestAuthorization> =
    Task.FromResult
        { headers = [ "Authorization", "Bearer subscription" ]
          onUnauthorized = None }

let private prompt =
    { system = [ Text "be concise" ]
      elision = None
      recent =
        [ { source = Some(SemanticSeq 1L)
            role = User(Principal "tester")
            content = [ MessagePart.Content(Text "hello") ]
            artifact = None } ]
      catalog = ToolCatalog.create []
      basedOn = SemanticSeq 1L
      frameDigest = Digest "frame" }

let private run (model: ModelClient) : ModelResponse =
    model.respond prompt CancellationToken.None |> _.GetAwaiter().GetResult()

let private runWith (frame: ModelFrame) (model: ModelClient) : ModelResponse =
    model.respond frame CancellationToken.None |> _.GetAwaiter().GetResult()

let private withWiredChatUsing createModel script assertion =
    withCapturedServer script (fun baseUrl requests authorizations _ ->
        let dir = tmpDir ()
        Store.init dir

        Store.createGenesis
            dir
            { roleIdentity = "e2e"
              projectIdentity = "e2e"
              constitutionSource = "e2e"
              constitution = "be exact"
              profileSource = None
              profile = None
              createdAt = now0 }

        let blobs = FileBlobStore.create dir
        let memory = FileMemory.create dir clock
        let rawModel, authority, authorityPayload = createModel baseUrl blobs
        Store.registerAuthority dir authority authorityPayload

        let model = rawModel |> ModelRegistry.authorize authority

        let tools =
            Wiring.buildTools
                { settings =
                    { blobs = blobs
                      clock = clock
                      admissionCapacity = { units = 16000 }
                      contextTarget = Some 16000
                      modelTimeout = TimeSpan.FromSeconds 5.0
                      reconcileTimeout = TimeSpan.FromSeconds 5.0
                      maxCadenceSteps = 100
                      authorities =
                        { providerRevision = authority
                          providerPayload = authorityPayload
                          toolRevision = authority
                          toolPayload = authorityPayload } }
                  memory = memory
                  spawnModel = fun () -> new ModelRegistry.ModelSession(model, ignore)
                  genesis = { constitution = [ Text "be exact" ] }
                  externalTools = Map.empty
                  skillsDir = None
                  status = None
                  recall = None }

        Store.registerCatalogBindings dir tools.activation tools.catalog (ToolRegistry.bindings tools)
        let delivered = ConcurrentQueue<SemanticSeq * string>()

        let env: LoopEnv =
            { storeDir = dir
              model = model
              tools = tools
              output =
                { deliver =
                    fun sequence text ->
                        delivered.Enqueue(sequence, text)
                        Task.FromResult()
                  notify = fun _ -> Task.FromResult() }
              clock = clock
              admissionCapacity = { units = 16000 }
              preferredCapacity = fun () -> { units = 16000 }
              observeUsage = fun _ _ -> ()
              genesis = { constitution = [ Text "be exact" ] }
              standing =
                fun () ->
                    memory.readAll().GetAwaiter().GetResult()
                    |> FileMemory.pinnedParts
                    |> StandingMaterial
              providerAuthorityRevision = authority
              toolAuthorityRevision = authority
              modelTimeout = TimeSpan.FromSeconds 5.0
              reconcileTimeout = TimeSpan.FromSeconds 5.0
              maxCadenceSteps = 100
              admitContent = Oversized.admitParts blobs
              admitResponse = Oversized.admitResponse blobs
              admitOutcome = Oversized.admitOutcome blobs
              responseReservation = Oversized.reservedContent
              outcomeReservation = Oversized.reservedOutcome
              outcomeProjection =
                { previewStanding = FileMemory.previewResolvedStanding memory
                  apply = FileMemory.projectResolved memory }
              report = ignore }

        let live =
            Loop.drive
                env
                [ { inputId = InputId "e2e:1"
                    principal = Principal "tester"
                    content = [ Text "remember this" ] } ]
            |> _.Result

        assertion dir memory delivered requests authorizations live)

let private withWiredChat script assertion =
    let createModel baseUrl blobs =
        OpenAiChat.create "model" baseUrl "key" responseLimit blobs None None,
        AuthorityRevision "provider-e2e-authority",
        "provider-e2e-authority"

    withWiredChatUsing createModel script (fun dir memory delivered requests _ live ->
        assertion dir memory delivered requests live)

let private withWiredAnthropic script assertion =
    let createModel baseUrl blobs =
        Anthropic.create "model" baseUrl "key" responseLimit blobs 512 None,
        AuthorityRevision "provider-e2e-authority",
        "provider-e2e-authority"

    withWiredChatUsing createModel script (fun dir memory delivered requests _ live ->
        assertion dir memory delivered requests live)

let ``OpenAI Chat crosses the real HTTP and SSE boundary`` () =
    let keyEnv = "GALATEA_E2E_CHAT_DEFAULT_KEY"
    let previous = Environment.GetEnvironmentVariable keyEnv

    try
        Environment.SetEnvironmentVariable(keyEnv, "key")

        withServer [ 200, chatText "hello from chat" ] (fun baseUrl requests ->
            let cfg =
                Config.parse (
                    sprintf
                        """{"model":{"active":"chat","providers":{"chat":{"kind":"openai","model":"model","baseUrl":%s,"keyEnv":"%s","contextWindow":16000}}}}"""
                        (jsonString baseUrl)
                        keyEnv
                )

            use modelSession = modelSessionFromConfig (blobsIn ()) cfg
            let response = run modelSession.Model
            Expect.equal (responseText response) "hello from chat" "streamed text is assembled"
            Expect.isEmpty (responseCalls response) "no tool call was emitted"
            Expect.equal response.artifact None "Chat reasoning is not replayable on this wire and is not persisted"
            Expect.equal response.termination ModelTermination.Complete "the provider reported a complete response"

            Expect.equal
                response.usage
                (Some
                    { totalInputTokens = 11L
                      outputTokens = 7L
                      cacheReadTokens = 3L
                      cacheWriteTokens = 5L })
                "provider usage preserves total input and cache breakdowns"

            use request = JsonDocument.Parse(requests |> Seq.exactlyOne)

            Expect.isTrue
                (request.RootElement.TryGetProperty("messages") |> fst)
                "the native request body crossed HTTP"

            Expect.isFalse
                (request.RootElement.TryGetProperty("store") |> fst)
                "the generic wire omits optional provider storage controls"

            Expect.isFalse
                (request.RootElement.TryGetProperty("stream_options") |> fst)
                "the generic wire omits optional stream metadata"

            Expect.isFalse
                (request.RootElement.EnumerateObject()
                 |> Seq.exists (fun field -> field.Name = "reasoning_effort"))
                "an absent override leaves the provider/model default untouched")
    finally
        Environment.SetEnvironmentVariable(keyEnv, previous)

let ``OpenAI Chat sends the configured reasoning effort`` () =
    let keyEnv = "GALATEA_E2E_CHAT_REASONING_KEY"
    let previous = Environment.GetEnvironmentVariable keyEnv

    try
        Environment.SetEnvironmentVariable(keyEnv, "key")

        withServer [ 200, chatText "reasoned" ] (fun baseUrl requests ->
            let cfg =
                Config.parse (
                    sprintf
                        """{"model":{"active":"chat","providers":{"chat":{"kind":"openai","model":"model","baseUrl":%s,"keyEnv":"%s","contextWindow":16000,"reasoningEffort":"low"}}}}"""
                        (jsonString baseUrl)
                        keyEnv
                )

            use modelSession = modelSessionFromConfig (blobsIn ()) cfg
            let model = modelSession.Model
            run model |> ignore

            use request = JsonDocument.Parse(requests |> Seq.exactlyOne)

            Expect.equal
                (request.RootElement.GetProperty("reasoning_effort").GetString())
                "low"
                "the Chat Completions wire receives the owner's reasoning effort override")
    finally
        Environment.SetEnvironmentVariable(keyEnv, previous)

let ``OpenAI Chat preserves refusal attribution across turns`` () =
    withServer [ 200, chatRefusal "policy refusal"; 200, chatText "after refusal" ] (fun baseUrl requests ->
        let model =
            OpenAiChat.create "model" baseUrl "key" responseLimit (blobsIn ()) None None

        let first = run model

        let continuation =
            { prompt with
                recent =
                    prompt.recent
                    @ [ { source = Some(SemanticSeq 2L)
                          role = Agent
                          content = [ MessagePart.Content(Text(responseText first)) ]
                          artifact = first.artifact }
                        { source = Some(SemanticSeq 3L)
                          role = User(Principal "tester")
                          content = [ MessagePart.Content(Text "continue") ]
                          artifact = None } ]
                basedOn = SemanticSeq 3L }

        model.respond continuation CancellationToken.None |> _.Result |> ignore

        let secondRequest = requests |> Seq.toArray |> Array.item 1
        use document = JsonDocument.Parse secondRequest

        let assistant =
            document.RootElement.GetProperty("messages").EnumerateArray()
            |> Seq.find (fun message -> message.GetProperty("role").GetString() = "assistant")

        Expect.equal
            (assistant.GetProperty("refusal").GetString())
            "policy refusal"
            "the next request retains the official refusal field"

        Expect.equal
            (assistant.GetProperty("content").ValueKind)
            JsonValueKind.Null
            "refusal-only replay carries the required null content without reattributing it as text")

let ``OpenAI Chat uses native content-before-calls order independent of SSE chunk arrival`` () =
    let wire =
        sse
            """{"id":"chatcmpl_order","choices":[{"index":0,"delta":{"tool_calls":[{"index":0,"id":"call_order","type":"function","function":{"name":"run","arguments":"{}"}}]}}],"usage":null}"""
        + sse
            """{"id":"chatcmpl_order","choices":[{"index":0,"delta":{"content":"content"},"finish_reason":"tool_calls"}],"usage":null}"""
        + sse "[DONE]"

    withServer [ 200, wire ] (fun baseUrl _ ->
        let model =
            OpenAiChat.create "model" baseUrl "key" responseLimit (blobsIn ()) None None

        match (run model).parts with
        | [ ModelContent(Text "content"); ModelToolCall call ] ->
            Expect.equal call.tool (ToolName "run") "Chat's separate tool_calls field follows assistant content"
        | parts -> failtestf "unexpected OpenAI Chat logical order: %A" parts)

let ``OpenAI Chat rejects sparse tool-call indexes`` () =
    let wire =
        sse
            """{"id":"chatcmpl_sparse","choices":[{"index":0,"delta":{"tool_calls":[{"index":1,"id":"call_sparse","type":"function","function":{"name":"run","arguments":"{}"}}]},"finish_reason":"tool_calls"}],"usage":null}"""
        + sse "[DONE]"

    withServer [ 200, wire ] (fun baseUrl _ ->
        let model =
            OpenAiChat.create "model" baseUrl "key" responseLimit (blobsIn ()) None None

        Expect.throws
            (fun () -> run model |> ignore)
            "a missing tool call at index zero cannot be compacted into a different logical response")

    let wrongChoice =
        sse
            """{"id":"chatcmpl_choice","choices":[{"index":1,"delta":{"content":"wrong choice"},"finish_reason":"stop"}],"usage":null}"""
        + sse "[DONE]"

    withServer [ 200, wrongChoice ] (fun baseUrl _ ->
        let model =
            OpenAiChat.create "model" baseUrl "key" responseLimit (blobsIn ()) None None

        Expect.throws (fun () -> run model |> ignore) "the only requested choice must retain index zero")

let ``OpenAI Chat rejects mixed completion ids and malformed semantic deltas`` () =
    let mixedIds =
        sse
            """{"id":"chatcmpl_a","choices":[{"index":0,"delta":{"content":"first"},"finish_reason":null}],"usage":null}"""
        + sse
            """{"id":"chatcmpl_b","choices":[{"index":0,"delta":{"content":"second"},"finish_reason":"stop"}],"usage":null}"""
        + sse "[DONE]"

    let malformedContent =
        sse
            """{"id":"chatcmpl_bad","choices":[{"index":0,"delta":{"content":42},"finish_reason":"stop"}],"usage":null}"""
        + sse "[DONE]"

    let malformedToolType =
        sse
            """{"id":"chatcmpl_bad_tool","choices":[{"index":0,"delta":{"tool_calls":[{"index":0,"id":"call_custom","type":"custom","function":{"name":"run","arguments":"{}"}}]},"finish_reason":"tool_calls"}],"usage":null}"""
        + sse "[DONE]"

    let wrongRole =
        sse
            """{"id":"chatcmpl_role","choices":[{"index":0,"delta":{"role":"user","content":"misattributed"},"finish_reason":"stop"}],"usage":null}"""
        + sse "[DONE]"

    let conflictingToolIds =
        sse
            """{"id":"chatcmpl_call_ids","choices":[{"index":0,"delta":{"tool_calls":[{"index":0,"id":"call_a","type":"function","function":{"name":"run","arguments":"{"}}]}},"finish_reason":null}],"usage":null}"""
        + sse
            """{"id":"chatcmpl_call_ids","choices":[{"index":0,"delta":{"tool_calls":[{"index":0,"id":"call_b","function":{"arguments":"}"}}]},"finish_reason":"tool_calls"}],"usage":null}"""
        + sse "[DONE]"

    let blankToolId = chatToolWithId "   " "run" "{}"

    for wire in
        [ mixedIds
          malformedContent
          malformedToolType
          wrongRole
          conflictingToolIds
          chatLegacyFunctionCall
          blankToolId ] do
        withServer [ 200, wire ] (fun baseUrl _ ->
            let model =
                OpenAiChat.create "model" baseUrl "key" responseLimit (blobsIn ()) None None

            Expect.throws
                (fun () -> run model |> ignore)
                "one stream cannot merge completions or coerce malformed semantic fields")

let ``OpenAI Responses crosses the real HTTP and SSE boundary`` () =
    withServer [ 200, responsesText "hello from responses" ] (fun baseUrl requests ->
        let model =
            OpenAiResponses.create "model" baseUrl "key" responseLimit (blobsIn ()) None None

        let response = run model
        Expect.equal (responseText response) "hello from responses" "the completed response item is accepted"
        Expect.equal response.termination ModelTermination.Complete "the terminal event reported completion"

        Expect.equal
            response.usage
            (Some
                { totalInputTokens = 11L
                  outputTokens = 7L
                  cacheReadTokens = 3L
                  cacheWriteTokens = 5L })
            "cached input remains a breakdown of the provider's total input count"

        Expect.stringContains (requests |> Seq.exactlyOne) "\"store\":false" "provider storage remains disabled")

let ``ChatGPT subscription accepts the lean Codex Responses stream`` () =
    let wire =
        sse
            """{"type":"response.output_item.done","item":{"type":"message","role":"assistant","content":[{"type":"output_text","text":"before"}]}}"""
        + sse
            """{"type":"response.output_item.done","item":{"type":"function_call","call_id":"call_lean","name":"lookup","arguments":"{\"q\":\"cats\"}"}}"""
        + sse
            """{"type":"response.output_item.done","item":{"type":"message","role":"assistant","content":[{"type":"output_text","text":"after"}]}}"""
        + sse """{"type":"response.completed","response":{"id":"resp_lean","end_turn":true}}"""

    withServer [ 200, wire ] (fun baseUrl _ ->
        let response =
            OpenAiResponses.codexStreamReply
                responseLimit
                (baseUrl + "/responses")
                (fun _ ->
                    Task.FromResult
                        { headers = [ "Authorization", "Bearer subscription" ]
                          onUnauthorized = None })
                "{}"
                false
                CancellationToken.None
            |> _.GetAwaiter().GetResult()

        Expect.equal (responseText response) "beforeafter" "completed items retain event order"
        Expect.equal (responseCalls response).Length 1 "the lean function call remains dispatchable"

        let artifact =
            response.artifact
            |> Option.defaultWith (fun () -> failtest "expected a continuation artifact")

        Expect.stringContains artifact "call_lean" "the exact lean output items remain replayable")

let ``ChatGPT WebSocket decodes metadata headers and sends only the completed suffix`` () =
    let firstItem =
        """{"id":"msg_1","type":"message","role":"assistant","content":[{"type":"output_text","text":"first"}]}"""

    let secondItem =
        """{"id":"msg_2","type":"message","role":"assistant","content":[{"type":"output_text","text":"second"}]}"""

    let thirdItem =
        """{"id":"msg_3","type":"message","role":"assistant","content":[{"type":"output_text","text":"third"}]}"""

    let events turnState responseId item =
        [ match turnState with
          | Some value ->
              yield
                  sprintf
                      """{"type":"response.metadata","headers":{"X-CODEX-TURN-STATE":[[%s]],"x-codex-turn-state":"later-turn-state"}}"""
                      (jsonString value)
          | None -> ()
          yield sprintf """{"type":"response.created","response":{"id":%s}}""" (jsonString responseId)
          yield sprintf """{"type":"response.output_item.done","item":%s}""" item
          yield sprintf """{"type":"response.completed","response":{"id":%s,"end_turn":true}}""" (jsonString responseId) ]

    withWebSocketServer
        [ events (Some "turn-state-1") "resp_1" firstItem
          events None "resp_2" secondItem
          events None "resp_3" thirdItem ]
        (fun baseUrl requests beta auth ->
            let firstBody =
                codexWebSocketBody "[{\"type\":\"message\",\"role\":\"user\",\"content\":[]}]"

            let secondBody =
                codexWebSocketBody
                    """[{"type":"message","role":"user","content":[]},{"type":"message","role":"assistant","content":[{"type":"output_text","text":"first"}]},{"type":"message","role":"user","content":[{"type":"input_text","text":"continue"}]}]"""

            let thirdBody =
                codexWebSocketBody
                    """[{"type":"message","role":"user","content":[]},{"type":"message","role":"assistant","content":[{"type":"output_text","text":"first"}]},{"type":"message","role":"user","content":[{"type":"input_text","text":"continue"}]},{"type":"message","role":"assistant","content":[{"type":"output_text","text":"second"}]},{"type":"message","role":"user","content":[{"type":"input_text","text":"new turn"}]}]"""

            let state = OpenAiResponses.createChatGptSessionState (Some 2_940_000L)
            use timeout = new CancellationTokenSource(TimeSpan.FromSeconds 10.0)

            let run turn body =
                OpenAiResponses.chatGptWebSocketReply
                    state
                    turn
                    false
                    responseLimit
                    (baseUrl + "/responses")
                    subscriptionAuthorize
                    body
                    timeout.Token
                |> _.GetAwaiter().GetResult()
                |> Option.defaultWith (fun () -> failtest "the local endpoint completed the WebSocket handshake")

            Expect.equal
                (run (Some(SemanticSeq 1L)) firstBody |> responseText)
                "first"
                "the first WebSocket response is accepted"

            Expect.equal
                (run None secondBody |> responseText)
                "second"
                "a tool continuation whose retained frame has no User keeps the current turn"

            Expect.equal
                (run (Some(SemanticSeq 2L)) thirdBody |> responseText)
                "third"
                "the connection remains reusable for a new user turn"

            Expect.equal
                (beta |> Seq.exactlyOne)
                "responses_websockets=2026-02-06"
                "the pinned Codex beta is negotiated"

            Expect.equal
                (auth |> Seq.exactlyOne)
                "Bearer subscription"
                "the subscription bearer is attached to the handshake"

            let sent = requests |> Seq.toArray
            Expect.equal sent.Length 3 "all logical requests use one upgraded connection"
            use firstRequest = JsonDocument.Parse sent.[0]
            use secondRequest = JsonDocument.Parse sent.[1]
            use thirdRequest = JsonDocument.Parse sent.[2]

            Expect.isFalse
                (firstRequest.RootElement.TryGetProperty("previous_response_id") |> fst)
                "the first request is full"

            Expect.equal
                (secondRequest.RootElement.GetProperty("previous_response_id").GetString())
                "resp_1"
                "the second request links the cached response"

            Expect.equal
                (secondRequest.RootElement.GetProperty("client_metadata").GetProperty("x-codex-turn-state").GetString())
                "turn-state-1"
                "the same logical turn replays the backend's serialized header value"

            let delta = secondRequest.RootElement.GetProperty("input")
            Expect.equal (delta.GetArrayLength()) 1 "only the new suffix crosses the reused connection"

            Expect.equal
                (delta.EnumerateArray() |> Seq.exactlyOne |> _.GetRawText())
                """{"type":"message","role":"user","content":[{"type":"input_text","text":"continue"}]}"""
                "the suffix is exact"

            Expect.equal
                (thirdRequest.RootElement.GetProperty("previous_response_id").GetString())
                "resp_2"
                "response-id compression can continue across user turns"

            Expect.isFalse
                (thirdRequest.RootElement.GetProperty("client_metadata").TryGetProperty("x-codex-turn-state")
                 |> fst)
                "backend turn state is cleared for a new user turn")

let ``ChatGPT session cancellation stops an idle WebSocket before its lease is released`` () =
    let events =
        [ """{"type":"response.created","response":{"id":"resp_1"}}"""
          """{"type":"response.completed","response":{"id":"resp_1","end_turn":true}}""" ]

    // The unused second response keeps the server waiting for another request, so the receive pump is known active.
    withWebSocketServer [ events; [] ] (fun baseUrl requests _ _ ->
        let state = OpenAiResponses.createChatGptSessionState (Some 2_940_000L)

        OpenAiResponses.chatGptWebSocketReply
            state
            (Some(SemanticSeq 1L))
            false
            responseLimit
            (baseUrl + "/responses")
            subscriptionAuthorize
            (codexWebSocketBody "[]")
            CancellationToken.None
        |> _.GetAwaiter().GetResult()
        |> Option.defaultWith (fun () -> failtest "the local endpoint completed the WebSocket handshake")
        |> ignore

        let connection =
            state.connection
            |> Option.defaultWith (fun () -> failtest "the completed request keeps its reusable connection")

        state.gate.Wait()

        try
            OpenAiResponses.closeChatGptSessionState state

            Expect.isTrue
                (connection.pump.Wait(TimeSpan.FromSeconds 2.0))
                "session cancellation owns the receive pump even while final disposal waits for the lease"
        finally
            state.gate.Release() |> ignore

        Expect.equal requests.Count 1 "session close never creates another inference request")

let ``ChatGPT HTTP replays turn state only within the current user turn`` () =
    let events turnState responseId text =
        (match turnState with
         | Some value ->
             sse (sprintf """{"type":"response.metadata","headers":{"x-codex-turn-state":%s}}""" (jsonString value))
         | None -> "")
        + sse (
            sprintf
                """{"type":"response.output_item.done","item":{"type":"message","role":"assistant","content":[{"type":"output_text","text":%s}]}}"""
                (jsonString text)
        )
        + sse (sprintf """{"type":"response.completed","response":{"id":%s,"end_turn":true}}""" (jsonString responseId))

    withCapturedServer
        [ 200, events (Some "turn-http-1") "resp_http_1" "first"
          200, events None "resp_http_2" "second"
          200, events None "resp_http_3" "third" ]
        (fun baseUrl _ _ turnStates ->
            let state = OpenAiResponses.createChatGptSessionState None

            let run turn =
                OpenAiResponses.chatGptHttpReply
                    state
                    turn
                    responseLimit
                    (baseUrl + "/responses")
                    subscriptionAuthorize
                    "{}"
                    false
                    CancellationToken.None
                |> _.GetAwaiter().GetResult()
                |> responseText

            Expect.equal (run (Some(SemanticSeq 1L))) "first" "the first HTTP response is accepted"
            Expect.equal (run None) "second" "an elided continuation keeps the current turn"
            Expect.equal (run (Some(SemanticSeq 2L))) "third" "a new user turn is accepted"

            Expect.sequenceEqual
                turnStates
                [ ""; "turn-http-1"; "" ]
                "the sticky-routing token is replayed only inside the turn that produced it")

let ``ChatGPT WebSocket stops when 401 credential recovery fails`` () =
    withCapturedServer [ 401, "{}" ] (fun baseUrl _ _ _ ->
        let authorizationCalls = ref 0
        let recoveryFailed = ref false

        let authorize _ : Task<ModelCommon.RequestAuthorization> =
            authorizationCalls.Value <- authorizationCalls.Value + 1

            if recoveryFailed.Value then
                Task.FromException<ModelCommon.RequestAuthorization>(
                    ModelCommon.ProviderUnauthorized "credential recovery already failed"
                )
            else
                Task.FromResult
                    { headers = [ "Authorization", "Bearer rejected" ]
                      onUnauthorized =
                        Some (function
                            | ModelCommon.RecoverRejection ->
                                recoveryFailed.Value <- true
                                Task.FromResult None
                            | ModelCommon.RecordRejection ->
                                failtest "the first rejected handshake must be offered recovery") }

        let state = OpenAiResponses.createChatGptSessionState (Some 2_940_000L)

        Expect.throwsT<ModelCommon.ProviderUnauthorized>
            (fun () ->
                OpenAiResponses.chatGptWebSocketReply
                    state
                    (Some(SemanticSeq 1L))
                    false
                    responseLimit
                    (baseUrl + "/responses")
                    authorize
                    (codexWebSocketBody "[]")
                    CancellationToken.None
                |> _.GetAwaiter().GetResult()
                |> ignore)
            "failed credential recovery ends the current model attempt"

        Expect.isTrue recoveryFailed.Value "the rejected captured bearer is offered one recovery"
        Expect.equal authorizationCalls.Value 1 "the same attempt cannot authorize and refresh a second time")

let ``ChatGPT WebSocket records a replacement bearer rejected by its retry`` () =
    withCapturedServer [ 401, "{}"; 401, "{}" ] (fun baseUrl requests _ _ ->
        let recovered = ref false
        let replacementRejected = ref false

        let replacement: ModelCommon.RequestAuthorization =
            { headers = [ "Authorization", "Bearer replacement" ]
              onUnauthorized =
                Some (function
                    | ModelCommon.RecordRejection ->
                        replacementRejected.Value <- true
                        Task.FromResult None
                    | ModelCommon.RecoverRejection ->
                        failtest "the retry's rejected bearer must not trigger a second recovery") }

        let authorize _ =
            Task.FromResult<ModelCommon.RequestAuthorization>
                { headers = [ "Authorization", "Bearer rejected" ]
                  onUnauthorized =
                    Some (function
                        | ModelCommon.RecoverRejection ->
                            recovered.Value <- true
                            Task.FromResult(Some replacement)
                        | ModelCommon.RecordRejection ->
                            failtest "the first rejected bearer must be recovered before it is retried") }

        let state = OpenAiResponses.createChatGptSessionState (Some 2_940_000L)

        Expect.throwsT<ModelCommon.ProviderUnauthorized>
            (fun () ->
                OpenAiResponses.chatGptWebSocketReply
                    state
                    (Some(SemanticSeq 1L))
                    false
                    responseLimit
                    (baseUrl + "/responses")
                    authorize
                    (codexWebSocketBody "[]")
                    CancellationToken.None
                |> _.GetAwaiter().GetResult()
                |> ignore)
            "the second rejected handshake ends the current attempt"

        Expect.isTrue recovered.Value "the original bearer is recovered once"
        Expect.isTrue replacementRejected.Value "the retry's rejected bearer is fenced for the next Runtime attempt"
        Expect.equal requests.Count 2 "only the original and one replacement handshake are sent")

let ``ChatGPT WebSocket records a bearer rejected after upgrade`` () =
    let rejected = ref false

    let authorize _ =
        Task.FromResult<ModelCommon.RequestAuthorization>
            { headers = [ "Authorization", "Bearer accepted-at-upgrade" ]
              onUnauthorized =
                Some (function
                    | ModelCommon.RecordRejection ->
                        rejected.Value <- true
                        Task.FromResult None
                    | ModelCommon.RecoverRejection ->
                        failtest "an inference frame already sent must never trigger credential recovery") }

    withWebSocketServer
        [ [ """{"type":"error","status":401,"error":{"message":"expired"}}""" ] ]
        (fun baseUrl requests _ _ ->
            let state = OpenAiResponses.createChatGptSessionState (Some 2_940_000L)

            Expect.throwsT<ModelCommon.ProviderUnauthorized>
                (fun () ->
                    OpenAiResponses.chatGptWebSocketReply
                        state
                        (Some(SemanticSeq 1L))
                        false
                        responseLimit
                        (baseUrl + "/responses")
                        authorize
                        (codexWebSocketBody "[]")
                        CancellationToken.None
                    |> _.GetAwaiter().GetResult()
                    |> ignore)
                "a post-upgrade 401 rejects the exact connection credential without replaying the inference"

            Expect.isTrue rejected.Value "the bearer captured by the successful handshake is fenced"
            Expect.equal requests.Count 1 "the rejected inference frame is never redispatched")

let ``ChatGPT WebSocket retries upgrade after a transient handshake rejection`` () =
    withCapturedServer [ 500, "{}"; 426, "{}" ] (fun baseUrl requests _ _ ->
        let state = OpenAiResponses.createChatGptSessionState (Some 2_940_000L)

        let call () =
            OpenAiResponses.chatGptWebSocketReply
                state
                (Some(SemanticSeq 1L))
                false
                responseLimit
                (baseUrl + "/responses")
                subscriptionAuthorize
                (codexWebSocketBody "[]")
                CancellationToken.None
            |> _.GetAwaiter().GetResult()

        Expect.isNone (call ()) "the current call can use HTTP before any inference frame was sent"
        Expect.isNone (call ()) "the next call can probe WebSocket support again"
        Expect.equal requests.Count 2 "only an explicit 426 makes HTTP fallback sticky")

let ``ChatGPT WebSocket falls back only before an inference frame is sent`` () =
    let body = codexWebSocketBody "[]"

    withCapturedServer [ 426, "{}" ] (fun baseUrl requests _ _ ->
        let state = OpenAiResponses.createChatGptSessionState (Some 2_940_000L)

        let call () =
            OpenAiResponses.chatGptWebSocketReply
                state
                (Some(SemanticSeq 1L))
                false
                responseLimit
                (baseUrl + "/responses")
                subscriptionAuthorize
                body
                CancellationToken.None
            |> _.GetAwaiter().GetResult()

        Expect.isNone (call ()) "an unsupported upgrade safely selects the existing HTTP path"
        Expect.isNone (call ()) "the fallback is sticky for this client"
        Expect.equal requests.Count 1 "the unsupported endpoint is probed only once")

    withWebSocketServer
        [ [ """{"type":"response.failed","response":{"error":{"message":"synthetic failure"}}}""" ] ]
        (fun baseUrl requests _ _ ->
            let state = OpenAiResponses.createChatGptSessionState (Some 2_940_000L)

            Expect.throws
                (fun () ->
                    OpenAiResponses.chatGptWebSocketReply
                        state
                        (Some(SemanticSeq 1L))
                        false
                        responseLimit
                        (baseUrl + "/responses")
                        subscriptionAuthorize
                        body
                        CancellationToken.None
                    |> _.GetAwaiter().GetResult()
                    |> ignore)
                "a provider failure after response.create must fail instead of switching transports"

            Expect.equal requests.Count 1 "the failed inference frame is never redispatched")

let ``ChatGPT subscription never commits a response that requests a follow-up turn`` () =
    let wire endTurn =
        sse
            """{"type":"response.output_item.done","item":{"type":"message","role":"assistant","content":[{"type":"output_text","text":"not terminal"}]}}"""
        + sse (sprintf """{"type":"response.completed","response":{"id":"resp_more","end_turn":%s}}""" endTurn)

    for endTurn in [ "false"; "\"false\"" ] do
        withServer [ 200, wire endTurn ] (fun baseUrl _ ->
            Expect.throws
                (fun () ->
                    OpenAiResponses.codexStreamReply
                        responseLimit
                        (baseUrl + "/responses")
                        (fun _ ->
                            Task.FromResult
                                { headers = [ "Authorization", "Bearer subscription" ]
                                  onUnauthorized = None })
                        "{}"
                        false
                        CancellationToken.None
                    |> _.GetAwaiter().GetResult()
                    |> ignore)
                "Galatea has no hidden follow-up dispatch, so false or malformed end_turn must fail the attempt")

let ``Responses sends standing images natively instead of flattening them into instructions`` () =
    withServer [ 200, responsesText "seen" ] (fun baseUrl requests ->
        let blobs = blobsIn ()
        let image = (blobs.put "image/png" [| 1uy; 2uy; 3uy |]).Result

        let frame =
            { prompt with
                system = [ Text "inspect this"; Image image ] }

        let model =
            OpenAiResponses.create "model" baseUrl "key" responseLimit blobs None None

        Expect.equal (runWith frame model |> responseText) "seen" "the native standing image reaches the provider"

        use document = JsonDocument.Parse(requests |> Seq.exactlyOne)
        let root = document.RootElement
        Expect.isFalse (root.TryGetProperty("instructions") |> fst) "the image is not flattened into a text-only field"

        let systemMessage = root.GetProperty("input").EnumerateArray() |> Seq.head

        Expect.equal
            (systemMessage.GetProperty("role").GetString())
            "developer"
            "standing material stays authoritative"

        let content = systemMessage.GetProperty("content").GetRawText()
        Expect.stringContains content "\"type\":\"input_image\"" "the image uses the native Responses content part"
        Expect.stringContains content "data:image/png;base64" "the exact bytes are carried as a data URL")

let ``OpenAI Responses projects terminal message content in authored order`` () =
    let item =
        """{"id":"msg_mixed_content","type":"message","status":"completed","role":"assistant","content":[{"type":"output_text","text":"answer","annotations":[]},{"type":"refusal","refusal":"refusal"}]}"""

    let wire =
        responsesCreated "resp_mixed_content"
        + responsesTerminal "response.completed" "resp_mixed_content" "completed" [ item ] ""

    withServer [ 200, wire ] (fun baseUrl _ ->
        let model =
            OpenAiResponses.create "model" baseUrl "key" responseLimit (blobsIn ()) None None

        Expect.equal
            (run model |> responseText)
            "answerrefusal"
            "all supported terminal message parts retain their authored order")

let ``OpenAI Responses treats terminal output as authoritative without redundant finalizers`` () =
    withServer [ 200, incompleteResponsesStream "terminal value" ] (fun baseUrl _ ->
        let model =
            OpenAiResponses.create "model" baseUrl "key" responseLimit (blobsIn ()) None None

        let response = run model

        Expect.equal
            (responseText response)
            "terminal value"
            "a complete terminal response does not depend on redundant output_item.done events")

let ``OpenAI Responses rejects malformed terminal state`` () =
    let validItem =
        """{"id":"msg_terminal","type":"message","status":"completed","role":"assistant","content":[{"type":"output_text","text":"ok","annotations":[]}]}"""

    let missingResponseId =
        responsesCreated "resp_missing_id"
        + sse (sprintf """{"type":"response.completed","response":{"status":"completed","output":[%s]}}""" validItem)

    let mixedResponseIds =
        responsesCreated "resp_a"
        + responsesTerminal "response.completed" "resp_b" "completed" [ validItem ] ""

    let contradictoryResponseStatus =
        responsesCreated "resp_status"
        + responsesTerminal "response.completed" "resp_status" "incomplete" [ validItem ] ""

    let missingResponseStatus =
        responsesCreated "resp_missing_status"
        + sse (
            sprintf """{"type":"response.completed","response":{"id":"resp_missing_status","output":[%s]}}""" validItem
        )

    let nullResponseStatus =
        responsesCreated "resp_null_status"
        + sse (
            sprintf
                """{"type":"response.completed","response":{"id":"resp_null_status","status":null,"output":[%s]}}"""
                validItem
        )

    let inProgressItem =
        validItem.Replace("\"status\":\"completed\"", "\"status\":\"in_progress\"")

    let contradictoryItemStatus =
        responsesCreated "resp_item_status"
        + responsesTerminal "response.completed" "resp_item_status" "completed" [ inProgressItem ] ""

    let missingOutput =
        responsesCreated "resp_missing_output"
        + sse """{"type":"response.completed","response":{"id":"resp_missing_output","status":"completed"}}"""

    let missingItemStatus = validItem.Replace("\"status\":\"completed\",", "")

    let incompleteItemShape =
        responsesCreated "resp_item_shape"
        + responsesTerminal "response.completed" "resp_item_shape" "completed" [ missingItemStatus ] ""

    let duplicateItemIds =
        responsesCreated "resp_duplicate_ids"
        + responsesTerminal "response.completed" "resp_duplicate_ids" "completed" [ validItem; validItem ] ""

    let _, toolItem = responsesFunctionItem "fc_error" 0 "call_error" "run" "{}" ""

    let completedWithError =
        responsesCreated "resp_error"
        + responsesTerminal
            "response.completed"
            "resp_error"
            "completed"
            [ toolItem ]
            ",\"error\":{\"code\":\"generation_failed\",\"message\":\"failed\"}"

    let completedWithIncompleteDetails =
        responsesCreated "resp_incomplete_details"
        + responsesTerminal
            "response.completed"
            "resp_incomplete_details"
            "completed"
            [ validItem ]
            ",\"incomplete_details\":{\"reason\":\"max_output_tokens\"}"

    for name, wire in
        [ "missing response id", missingResponseId
          "mixed response ids", mixedResponseIds
          "contradictory response status", contradictoryResponseStatus
          "missing response status", missingResponseStatus
          "null response status", nullResponseStatus
          "contradictory item status", contradictoryItemStatus
          "missing terminal output", missingOutput
          "missing required item status", incompleteItemShape
          "duplicate output item ids", duplicateItemIds
          "completed response with an error", completedWithError
          "completed response with incomplete details", completedWithIncompleteDetails ] do
        withServer [ 200, wire ] (fun baseUrl _ ->
            let model =
                OpenAiResponses.create "model" baseUrl "key" responseLimit (blobsIn ()) None None

            Expect.throws (fun () -> run model |> ignore) ("malformed terminal Responses state cannot commit: " + name))

let ``OpenAI Responses preserves the authoritative terminal item instead of an intermediate snapshot`` () =
    let added =
        """{"id":"msg_authority","type":"message","status":"in_progress","role":"assistant","content":[{"type":"output_text","text":"populated added snapshot","annotations":[]}]}"""

    let doneItem =
        """{"id":"msg_authority","type":"message","status":"completed","role":"assistant","content":[{"type":"output_text","text":"done snapshot","annotations":[]}]}"""

    let terminalItem =
        """{"id":"msg_authority","type":"message","status":"completed","role":"assistant","phase":"final_answer","content":[{"type":"output_text","text":"terminal authority","annotations":[],"logprobs":[]}]}"""

    let wire =
        responsesCreated "resp_authority"
        + sse (sprintf """{"type":"response.output_item.added","output_index":0,"item":%s}""" added)
        + sse (sprintf """{"type":"response.output_item.done","output_index":0,"item":%s}""" doneItem)
        + responsesTerminal "response.completed" "resp_authority" "completed" [ terminalItem ] ""

    withServer [ 200, wire ] (fun baseUrl _ ->
        let model =
            OpenAiResponses.create "model" baseUrl "key" responseLimit (blobsIn ()) None None

        let response = run model

        Expect.equal
            (responseText response)
            "terminal authority"
            "the terminal response, not an earlier snapshot, defines accepted semantics"

        let artifact =
            response.artifact
            |> Option.defaultWith (fun () -> failtest "expected terminal artifact")

        Expect.stringContains artifact "\"phase\":\"final_answer\"" "terminal-only phase metadata is preserved"
        Expect.stringContains artifact "\"logprobs\":[]" "terminal-only optional output fields are preserved")

let ``OpenAI Responses rejects unsupported terminal function attribution`` () =
    let _, namespaced =
        responsesFunctionItem
            "fc_namespace"
            0
            "call_namespace"
            "run"
            "{}"
            ",\"namespace\":\"tools\",\"caller\":{\"type\":\"direct\"}"

    let _, programmatic =
        responsesFunctionItem
            "fc_program"
            0
            "call_program"
            "run"
            "{}"
            ",\"caller\":{\"type\":\"program\",\"caller_id\":\"prog_1\"}"

    for responseId, item in [ "resp_namespace", namespaced; "resp_program", programmatic ] do
        let wire =
            responsesCreated responseId
            + responsesTerminal "response.completed" responseId "completed" [ item ] ""

        withServer [ 200, wire ] (fun baseUrl _ ->
            let model =
                OpenAiResponses.create "model" baseUrl "key" responseLimit (blobsIn ()) None None

            Expect.throws
                (fun () -> run model |> ignore)
                "the adapter cannot erase namespace or program-caller attribution before dispatch")

let ``Anthropic crosses the real HTTP and SSE boundary`` () =
    withServer [ 200, anthropicText "hello from anthropic" ] (fun baseUrl requests ->
        let model =
            Anthropic.create "model" baseUrl "key" responseLimit (blobsIn ()) 512 None

        let response = run model
        Expect.equal (responseText response) "hello from anthropic" "content block deltas are assembled"
        Expect.equal response.termination ModelTermination.Complete "the stop reason reported completion"

        Expect.equal
            response.usage
            (Some
                { totalInputTokens = 41L
                  outputTokens = 7L
                  cacheReadTokens = 13L
                  cacheWriteTokens = 17L })
            "the normalized input total includes cumulative cache reads and writes"

        let request = requests |> Seq.exactlyOne
        Expect.stringContains request "\"max_tokens\":512" "the native request body crossed HTTP"

        Expect.isFalse
            (request.Contains "\"cache_control\"")
            "the adapter does not silently opt the owner into billed prompt caching")

let ``Anthropic invalid accounting does not invalidate semantic content`` () =
    for name, wire, expected in
        [ "overflow", anthropicOverflowUsage "overflow-safe", "overflow-safe"
          "malformed field", anthropicMalformedUsage "malformed-safe", "malformed-safe" ] do
        withServer [ 200, wire ] (fun baseUrl _ ->
            let model =
                Anthropic.create "model" baseUrl "key" responseLimit (blobsIn ()) 512 None

            let response = run model
            Expect.equal (responseText response) expected (name + " semantic content remains authoritative")
            Expect.equal response.termination ModelTermination.Complete (name + " stop reason remains authoritative")
            Expect.isNone response.usage (name + " accounting metadata is ignored as advisory evidence"))

let ``Anthropic preserves native continuation blocks with direct tool attribution`` () =
    withServer [ 200, anthropicThinkingTool ] (fun baseUrl _ ->
        let model =
            Anthropic.create "model" baseUrl "key" responseLimit (blobsIn ()) 512 None

        let response = run model

        let artifact =
            response.artifact
            |> Option.defaultWith (fun () -> failtest "expected native content blocks")

        Expect.equal
            (responseCalls response |> List.map (fun call -> call.tool, call.args))
            [ ToolName "lookup", ToolArgs "{\"q\":\"cats\"}" ]
            "tool semantics are projected from the completed native block"

        Expect.stringContains artifact "SIG_STREAM" "the complete thinking block is continuation state"
        Expect.stringContains artifact "toolu_stream" "the provider tool id is continuation state"

        Expect.stringContains
            artifact
            "\"caller\":{\"type\":\"direct\"}"
            "public tool_use fields survive stream assembly and continuation persistence")

let ``Anthropic accepts an optional caller and a complete initial tool input`` () =
    let wire =
        anthropicStream
            "msg_initial_input"
            (sse
                """{"type":"content_block_start","index":0,"content_block":{"type":"tool_use","id":"toolu_initial","name":"lookup","input":{"safe":true}}}"""
             + sse """{"type":"content_block_stop","index":0}""")
            """{"stop_reason":"tool_use"}"""

    withServer [ 200, wire ] (fun baseUrl _ ->
        let model =
            Anthropic.create "model" baseUrl "key" responseLimit (blobsIn ()) 512 None

        let response = run model

        Expect.equal
            (responseCalls response |> List.map (fun call -> call.tool, call.args))
            [ ToolName "lookup", ToolArgs "{\"safe\":true}" ]
            "the public optional caller and complete start snapshot retain the provider's exact arguments"

        Expect.stringContains
            (response.artifact
             |> Option.defaultWith (fun () -> failtest "expected native tool block"))
            "\"input\":{\"safe\":true}"
            "the authoritative native tool block remains replayable")

let ``Anthropic rejects unsupported callers and contradictory tool input snapshots`` () =
    let unsupportedCaller =
        anthropicStream
            "msg_program_caller"
            (sse
                """{"type":"content_block_start","index":0,"content_block":{"type":"tool_use","id":"toolu_program","name":"lookup","input":{},"caller":{"type":"code_execution_20250825","tool_id":"srvtoolu_1"}}}"""
             + sse """{"type":"content_block_stop","index":0}""")
            """{"stop_reason":"tool_use"}"""

    let contradictoryInput =
        anthropicStream
            "msg_conflicting_input"
            (sse
                """{"type":"content_block_start","index":0,"content_block":{"type":"tool_use","id":"toolu_conflict","name":"lookup","input":{"safe":true}}}"""
             + sse
                 """{"type":"content_block_delta","index":0,"delta":{"type":"input_json_delta","partial_json":"{\"safe\":false}"}}"""
             + sse """{"type":"content_block_stop","index":0}""")
            """{"stop_reason":"tool_use"}"""

    for name, wire in
        [ "non-direct caller", unsupportedCaller
          "conflicting input snapshots", contradictoryInput ] do
        withServer [ 200, wire ] (fun baseUrl _ ->
            let model =
                Anthropic.create "model" baseUrl "key" responseLimit (blobsIn ()) 512 None

            Expect.throws
                (fun () -> run model |> ignore)
                ("unsupported Anthropic tool attribution cannot be flattened: " + name))

let ``Anthropic thinking signatures seal the thinking stream`` () =
    let lateThinking =
        anthropicSignedThinking
            "msg_late_thinking"
            (sse
                """{"type":"content_block_delta","index":0,"delta":{"type":"thinking_delta","thinking":" after signature"}}""")

    let duplicateSignature =
        anthropicSignedThinking
            "msg_duplicate_signature"
            (sse
                """{"type":"content_block_delta","index":0,"delta":{"type":"signature_delta","signature":"SIG_AGAIN"}}""")

    for wire in [ lateThinking; duplicateSignature ] do
        withServer [ 200, wire ] (fun baseUrl _ ->
            let model =
                Anthropic.create "model" baseUrl "key" responseLimit (blobsIn ()) 512 None

            Expect.throws
                (fun () -> run model |> ignore)
                "thinking or a second signature cannot mutate a provider-signed thinking block")

let ``Anthropic attribution and signature failures commit no Reply or tool effect`` () =
    let programCaller =
        anthropicStream
            "msg_program_effect"
            (sse
                """{"type":"content_block_start","index":0,"content_block":{"type":"tool_use","id":"toolu_program_effect","name":"remember","input":{"content":"must not run"},"caller":{"type":"code_execution_20250825","tool_id":"srvtoolu_1"}}}"""
             + sse """{"type":"content_block_stop","index":0}""")
            """{"stop_reason":"tool_use"}"""

    let lateThinking =
        anthropicSignedThinking
            "msg_late_effect"
            (sse """{"type":"content_block_delta","index":0,"delta":{"type":"thinking_delta","thinking":"late"}}""")

    let duplicateSignature =
        anthropicSignedThinking
            "msg_duplicate_effect"
            (sse
                """{"type":"content_block_delta","index":0,"delta":{"type":"signature_delta","signature":"SIG_AGAIN"}}""")

    for name, wire in
        [ "program caller", programCaller
          "thinking after signature", lateThinking
          "duplicate signature", duplicateSignature ] do
        withWiredAnthropic [ 200, wire ] (fun dir memory delivered requests live ->
            Expect.equal requests.Count 1 (name + " is rejected in its original model attempt")
            Expect.isEmpty (memory.readAll().Result) (name + " executes no tool effect")
            Expect.isEmpty delivered (name + " delivers no output")
            Expect.equal live.block OperationalBlock.ModelPaused "the still-due step is paused"

            Expect.equal
                (semanticRecordsAfter dir (SemanticSeq 0L) |> List.map _.event)
                [ Input(Principal "tester", [ Text "remember this" ]) ]
                (name + " commits no Reply")

            match (modelAttemptRecords dir |> List.exactlyOne).progress with
            | ModelAttemptProgress.Failed _ -> ()
            | progress -> failwithf "expected an operational model failure, got %A" progress)

let ``Anthropic validates stop reason as a discriminated union`` () =
    let populatedStart =
        sse
            """{"type":"message_start","message":{"id":"msg_populated_stop","type":"message","role":"assistant","content":[],"stop_reason":"end_turn","usage":{"input_tokens":1}}}"""
        + sse """{"type":"message_delta","delta":{"stop_reason":"end_turn"},"usage":{"output_tokens":1}}"""
        + sse """{"type":"message_stop"}"""

    let toolReasonWithRefusalDetails =
        anthropicStream
            "msg_tool_with_details"
            ""
            """{"stop_reason":"tool_use","stop_details":{"type":"refusal","category":"policy"}}"""

    let stopSequenceWithoutSequence =
        anthropicStream "msg_missing_sequence" "" """{"stop_reason":"stop_sequence"}"""

    for name, wire in
        [ "populated message_start stop", populatedStart
          "tool reason with refusal details", toolReasonWithRefusalDetails
          "stop_sequence without sequence", stopSequenceWithoutSequence ] do
        withServer [ 200, wire ] (fun baseUrl _ ->
            let model =
                Anthropic.create "model" baseUrl "key" responseLimit (blobsIn ()) 512 None

            Expect.throws
                (fun () -> run model |> ignore)
                ("contradictory Anthropic stop fields cannot be accepted: " + name))

let ``Anthropic surfaces refusal details and never returns partial output`` () =
    for wire in [ anthropicRefusal; anthropicPartialRefusal ] do
        withServer [ 200, wire ] (fun baseUrl _ ->
            let model =
                Anthropic.create "model" baseUrl "key" responseLimit (blobsIn ()) 512 None

            let error =
                try
                    run model |> ignore
                    failtest "a refusal cannot become a successful empty reply"
                with error ->
                    error

            Expect.stringContains error.Message "category=cyber" "the stable refusal category remains diagnostic"

            Expect.stringContains
                error.Message
                "declined by classifier"
                "the human-readable refusal explanation is surfaced without parsing")

let ``Anthropic rejects a content delta without a matching started block`` () =
    withServer [ 200, anthropicDeltaWithoutStart ] (fun baseUrl _ ->
        let model =
            Anthropic.create "model" baseUrl "key" responseLimit (blobsIn ()) 512 None

        Expect.throws (fun () -> run model |> ignore) "the stream cannot invent a content block around an orphan delta")

let ``Anthropic rejects content blocks after the message delta phase starts`` () =
    withServer [ 200, anthropicBlockAfterMessageDelta ] (fun baseUrl _ ->
        let model =
            Anthropic.create "model" baseUrl "key" responseLimit (blobsIn ()) 512 None

        Expect.throws
            (fun () -> run model |> ignore)
            "content blocks cannot resume after top-level message deltas begin")

let ``Anthropic stop reason must agree with client tool blocks`` () =
    let toolWithEndTurn =
        sse
            """{"type":"message_start","message":{"id":"msg_wrong_stop","type":"message","role":"assistant","content":[],"stop_reason":null,"usage":{"input_tokens":1}}}"""
        + sse
            """{"type":"content_block_start","index":0,"content_block":{"type":"tool_use","id":"toolu_wrong_stop","name":"run","input":{}}}"""
        + sse """{"type":"content_block_stop","index":0}"""
        + sse """{"type":"message_delta","delta":{"stop_reason":"end_turn"},"usage":{"output_tokens":1}}"""
        + sse """{"type":"message_stop"}"""

    let toolStopWithoutTool =
        sse
            """{"type":"message_start","message":{"id":"msg_missing_tool","type":"message","role":"assistant","content":[],"stop_reason":null,"usage":{"input_tokens":1}}}"""
        + sse """{"type":"message_delta","delta":{"stop_reason":"tool_use"},"usage":{"output_tokens":1}}"""
        + sse """{"type":"message_stop"}"""

    for wire in [ toolWithEndTurn; toolStopWithoutTool ] do
        withServer [ 200, wire ] (fun baseUrl _ ->
            let model =
                Anthropic.create "model" baseUrl "key" responseLimit (blobsIn ()) 512 None

            Expect.throws
                (fun () -> run model |> ignore)
                "tool_use blocks and the terminal stop reason must describe the same response")

let ``OpenAI Chat preserves length termination evidence`` () =
    withServer [ 200, chatOutputLimit "partial chat answer" ] (fun baseUrl _ ->
        let model =
            OpenAiChat.create "model" baseUrl "key" responseLimit (blobsIn ()) None None

        Expect.equal (run model).termination ModelTermination.OutputLimit "length is not stop")

let ``Responses preserves max-output termination evidence`` () =
    withServer [ 200, responsesOutputLimit "partial responses answer" ] (fun baseUrl _ ->
        let model =
            OpenAiResponses.create "model" baseUrl "key" responseLimit (blobsIn ()) None None

        Expect.equal (run model).termination ModelTermination.OutputLimit "incomplete is not completed")

let ``Anthropic preserves max-token termination evidence`` () =
    withServer [ 200, anthropicTruncated "max_tokens" "partial anthropic answer" ] (fun baseUrl _ ->
        let model =
            Anthropic.create "model" baseUrl "key" responseLimit (blobsIn ()) 512 None

        Expect.equal (run model).termination ModelTermination.OutputLimit "max_tokens is not end_turn")

let ``Anthropic preserves context-window termination evidence`` () =
    withServer [ 200, anthropicTruncated "model_context_window_exceeded" "partial anthropic answer" ] (fun baseUrl _ ->
        let model =
            Anthropic.create "model" baseUrl "key" responseLimit (blobsIn ()) 512 None

        Expect.equal
            (run model).termination
            ModelTermination.OutputLimit
            "a context-window cut is a truncated reply, not completion")

let ``provider SSE fails when the configured HTTP byte budget is crossed`` () =
    withServer [ 200, chatText (String.replicate 512 "x") ] (fun baseUrl _ ->
        let model = OpenAiChat.create "model" baseUrl "key" 128 (blobsIn ()) None None

        let error =
            try
                run model |> ignore
                failtest "an oversized provider stream must not be accepted or truncated"
            with error ->
                error

        Expect.isTrue (error :? InvalidDataException) "the byte-boundary cause remains visible")

let ``a transient provider failure does not redispatch an unproven-idempotent request`` () =
    withServer [ 503, "{\"error\":\"overloaded\"}"; 200, chatText "after retry" ] (fun baseUrl requests ->
        let model =
            OpenAiChat.create "model" baseUrl "key" responseLimit (blobsIn ()) None None

        Expect.throws
            (fun () -> run model |> ignore)
            "an ambiguous provider failure must return to the runtime attempt policy"

        Expect.equal requests.Count 1 "the adapter must not redispatch without provider idempotency proof")

let ``OpenAI Chat request validation failure is never redispatched`` () =
    withServer [ 400, chatValidationFailure; 200, chatText "must not retry" ] (fun baseUrl requests ->
        let model =
            OpenAiChat.create "model" baseUrl "key" responseLimit (blobsIn ()) None None

        Expect.throws
            (fun () -> run model |> ignore)
            "request validation failure returns to Runtime instead of starting another inference"

        Expect.equal requests.Count 1 "one model invocation sends exactly one inference request")

let ``OpenAI Chat request validation failure pauses one durable attempt`` () =
    withWiredChat [ 400, chatValidationFailure; 200, chatText "must not retry" ] (fun dir _ delivered requests live ->
        Expect.equal requests.Count 1 "one durable attempt sends exactly one inference request"
        Expect.isEmpty delivered "a rejected request commits and delivers no reply"
        Expect.equal live.block OperationalBlock.ModelPaused "the still-due model step is visibly paused"

        Expect.equal
            (semanticRecordsAfter dir (SemanticSeq 0L) |> List.map _.event)
            [ Input(Principal "tester", [ Text "remember this" ]) ]
            "request rejection creates no semantic Reply"

        match (modelAttemptRecords dir |> List.exactlyOne).progress with
        | ModelAttemptProgress.Failed _ -> ()
        | progress -> failwithf "expected one failed model attempt, got %A" progress)

let ``provider HTTP errors preserve status and bounded provider details without guessing semantics`` () =
    for status, body in
        [ 400, "{\"error\":{\"message\":\"context window is mentioned but this is provider-defined\"}}"
          400,
          "{\"error\":{\"message\":\"messages are invalid\",\"type\":\"invalid_request_error\",\"param\":\"messages\",\"code\":\"invalid_value\"}}"
          429, "{\"error\":{\"message\":\"limit\",\"plan_type\":\"pro\",\"resets_at\":0}}" ] do
        withServer [ status, body; 200, chatText "must not retry" ] (fun baseUrl requests ->
            let model =
                OpenAiChat.create "model" baseUrl "key" responseLimit (blobsIn ()) None None

            let error =
                try
                    run model |> ignore
                    failtest "a rejected provider request cannot produce a model response"
                with error ->
                    error

            Expect.equal
                error.Message
                (sprintf "provider HTTP %d: %s" status body)
                "the common HTTP boundary reports facts without applying one provider's error taxonomy to another"

            Expect.equal requests.Count 1 "a request rejection never authorizes another inference dispatch")

let ``a 401 marks its request credential even when the diagnostic body is oversized`` () =
    withServer [ 401, String.replicate 512 "x" ] (fun baseUrl _ ->
        let marked = ref false

        let authorize _ =
            let authorization: ModelCommon.RequestAuthorization =
                { headers = []
                  onUnauthorized =
                    Some (function
                        | ModelCommon.RecoverRejection ->
                            marked.Value <- true
                            Task.FromResult None
                        | ModelCommon.RecordRejection ->
                            failtest "an HTTP 401 must offer request-scoped credential recovery") }

            Task.FromResult authorization

        Expect.throwsT<InvalidDataException>
            (fun () ->
                ModelCommon.readSse
                    32
                    (baseUrl + "/responses")
                    authorize
                    "{}"
                    false
                    (fun _ -> true)
                    CancellationToken.None
                |> _.GetAwaiter().GetResult())
            "the oversized body remains a bounded diagnostic failure"

        Expect.isTrue marked.Value "the response status, not optional body decoding, rejects the bearer")

let ``key rotation after client construction cannot split authority attempt and dispatch lineage`` () =
    let keyEnv = "GALATEA_E2E_ROTATING_KEY"
    let previous = Environment.GetEnvironmentVariable keyEnv
    let expectedAuthority = ref None

    try
        Environment.SetEnvironmentVariable(keyEnv, "first-key")

        let createModel baseUrl blobs =
            let cfg =
                Config.parse (
                    sprintf
                        """{"model":{"active":"rotating","providers":{"rotating":{"kind":"openai","model":"model","baseUrl":%s,"keyEnv":"%s","contextWindow":16000}}}}"""
                        (jsonString baseUrl)
                        keyEnv
                )

            use modelSession = modelSessionFromConfig blobs cfg
            let raw = modelSession.Model

            let authorities =
                Authority.derive cfg.active (Config.activeProvider cfg) raw.binding None []

            expectedAuthority.Value <- Some authorities.providerRevision
            Environment.SetEnvironmentVariable(keyEnv, "second-key")
            raw, authorities.providerRevision, authorities.providerPayload

        withWiredChatUsing
            createModel
            [ 200, chatTool "remember" "{\"content\":\"wire fact\"}"; 200, chatText "done" ]
            (fun dir memory delivered requests authorizations live ->
                Expect.equal requests.Count 2 "the tool continuation performs two model dispatches"

                Expect.sequenceEqual
                    authorizations
                    [ "Bearer first-key"; "Bearer first-key" ]
                    "every dispatch uses the credential captured when the immutable client was constructed"

                Expect.equal (memory.readAll().Result |> List.length) 1 "the continuation completed"
                Expect.sequenceEqual (delivered |> Seq.map snd) [ "done" ] "the final reply committed"
                Expect.equal live.block OperationalBlock.Ready "the cadence reached rest"

                let attempts = modelAttemptRecords dir
                Expect.hasLength attempts 2 "each physical dispatch has one durable attempt"

                for attempt in attempts do
                    Expect.equal
                        attempt.binding.credentialPrincipal
                        (ModelCommon.credFingerprint attempt.binding.endpoint "first-key")
                        "attempt lineage names the credential actually sent"

                    Expect.equal
                        attempt.binding.authorityRevision
                        expectedAuthority.Value.Value
                        "the same captured principal derived the registered provider authority")
    finally
        Environment.SetEnvironmentVariable(keyEnv, previous)

let ``real provider wire drives a native tool continuation through atomic runtime commits`` () =
    withWiredChat
        [ 200, chatTool "remember" "{\"content\":\"wire fact\"}"
          200, chatText "done after tool" ]
        (fun dir memory delivered requests live ->
            Expect.equal requests.Count 2 "the tool result caused one provider continuation"
            Expect.equal (memory.readAll().Result |> List.length) 1 "the native tool call executed"
            Expect.sequenceEqual (delivered |> Seq.map snd) [ "done after tool" ] "only committed text was delivered"
            Expect.equal live.block OperationalBlock.Ready "the complete continuation reached rest"

            let continuationRequest = requests |> Seq.toArray |> Array.item 1

            Expect.equal
                (continuationRequest.Split("call_tool").Length - 1)
                2
                "the next request pairs the exact provider tool id with its result"

            Expect.equal
                (semanticRecordsAfter dir (SemanticSeq 0L) |> List.map _.event |> List.length)
                4
                "Input, calling Reply, ToolResolved, and final Reply committed")

let ``malformed provider tool stream leaves only the input semantic and the model attempt failed`` () =
    let malformed =
        sse
            """{"id":"chatcmpl_incomplete","choices":[{"index":0,"delta":{"tool_calls":[{"index":0,"id":"call_incomplete","type":"function","function":{"arguments":"{}"}}]},"finish_reason":"tool_calls"}],"usage":null}"""
        + sse "[DONE]"

    for name, wire in
        [ "missing tool name", malformed
          "legacy function_call", chatLegacyFunctionCall
          "blank provider tool id", chatToolWithId "   " "remember" "{\"content\":\"must not run\"}" ] do
        withWiredChat [ 200, wire ] (fun dir memory delivered requests live ->
            Expect.equal requests.Count 1 (name + " is not retried as a transport failure")
            Expect.isEmpty (memory.readAll().Result) (name + " executes no tool effect")
            Expect.isEmpty delivered (name + " delivers no uncommitted provider text")
            Expect.equal live.block OperationalBlock.ModelPaused "the still-due step is operationally paused"

            Expect.equal
                (semanticRecordsAfter dir (SemanticSeq 0L) |> List.map _.event)
                [ Input(Principal "tester", [ Text "remember this" ]) ]
                (name + " creates no Reply")

            match (modelAttemptRecords dir |> List.exactlyOne).progress with
            | ModelAttemptProgress.Failed _ -> ()
            | progress -> failwithf "expected an operational model failure, got %A" progress)

let ``an output-limited provider response leaves the semantic step due`` () =
    withWiredChat [ 200, chatOutputLimit "partial answer" ] (fun dir memory delivered requests live ->
        Expect.equal requests.Count 1 "the incomplete response is not silently redispatched"
        Expect.isEmpty (memory.readAll().Result) "no tool projection ran"
        Expect.isEmpty delivered "partial provider text is never delivered as a completed reply"
        Expect.equal live.block OperationalBlock.ModelPaused "the still-due step is operationally paused"

        Expect.equal
            (semanticRecordsAfter dir (SemanticSeq 0L) |> List.map _.event)
            [ Input(Principal "tester", [ Text "remember this" ]) ]
            "output-limit termination creates no Reply"

        match (modelAttemptRecords dir |> List.exactlyOne).progress with
        | ModelAttemptProgress.Failed _ -> ()
        | progress -> failwithf "expected an operational model failure, got %A" progress)

let tests =
    testList
        "Galatea.App.ProviderEndToEndTests"
        [ testList
              "integration"
              [ testCase
                    "OpenAI Chat crosses the real HTTP and SSE boundary"
                    ``OpenAI Chat crosses the real HTTP and SSE boundary``
                testCase
                    "OpenAI Chat sends the configured reasoning effort"
                    ``OpenAI Chat sends the configured reasoning effort``
                testCase
                    "OpenAI Chat preserves refusal attribution across turns"
                    ``OpenAI Chat preserves refusal attribution across turns``
                testCase
                    "OpenAI Chat uses native content-before-calls order independent of SSE chunk arrival"
                    ``OpenAI Chat uses native content-before-calls order independent of SSE chunk arrival``
                testCase "OpenAI Chat rejects sparse tool-call indexes" ``OpenAI Chat rejects sparse tool-call indexes``
                testCase
                    "OpenAI Chat rejects mixed completion ids and malformed semantic deltas"
                    ``OpenAI Chat rejects mixed completion ids and malformed semantic deltas``
                testCase
                    "OpenAI Responses crosses the real HTTP and SSE boundary"
                    ``OpenAI Responses crosses the real HTTP and SSE boundary``
                testCase
                    "ChatGPT subscription accepts the lean Codex Responses stream"
                    ``ChatGPT subscription accepts the lean Codex Responses stream``
                testCase
                    "ChatGPT WebSocket decodes metadata headers and sends only the completed suffix"
                    ``ChatGPT WebSocket decodes metadata headers and sends only the completed suffix``
                testCase
                    "ChatGPT session cancellation stops an idle WebSocket before its lease is released"
                    ``ChatGPT session cancellation stops an idle WebSocket before its lease is released``
                testCase
                    "ChatGPT HTTP replays turn state only within the current user turn"
                    ``ChatGPT HTTP replays turn state only within the current user turn``
                testCase
                    "ChatGPT WebSocket stops when 401 credential recovery fails"
                    ``ChatGPT WebSocket stops when 401 credential recovery fails``
                testCase
                    "ChatGPT WebSocket records a replacement bearer rejected by its retry"
                    ``ChatGPT WebSocket records a replacement bearer rejected by its retry``
                testCase
                    "ChatGPT WebSocket records a bearer rejected after upgrade"
                    ``ChatGPT WebSocket records a bearer rejected after upgrade``
                testCase
                    "ChatGPT WebSocket retries upgrade after a transient handshake rejection"
                    ``ChatGPT WebSocket retries upgrade after a transient handshake rejection``
                testCase
                    "ChatGPT WebSocket falls back only before an inference frame is sent"
                    ``ChatGPT WebSocket falls back only before an inference frame is sent``
                testCase
                    "ChatGPT subscription never commits a response that requests a follow-up turn"
                    ``ChatGPT subscription never commits a response that requests a follow-up turn``
                testCase
                    "Responses sends standing images natively instead of flattening them into instructions"
                    ``Responses sends standing images natively instead of flattening them into instructions``
                testCase
                    "OpenAI Responses projects terminal message content in authored order"
                    ``OpenAI Responses projects terminal message content in authored order``
                testCase
                    "OpenAI Responses treats terminal output as authoritative without redundant finalizers"
                    ``OpenAI Responses treats terminal output as authoritative without redundant finalizers``
                testCase
                    "OpenAI Responses rejects malformed terminal state"
                    ``OpenAI Responses rejects malformed terminal state``
                testCase
                    "OpenAI Responses preserves the authoritative terminal item instead of an intermediate snapshot"
                    ``OpenAI Responses preserves the authoritative terminal item instead of an intermediate snapshot``
                testCase
                    "OpenAI Responses rejects unsupported terminal function attribution"
                    ``OpenAI Responses rejects unsupported terminal function attribution``
                testCase
                    "Anthropic crosses the real HTTP and SSE boundary"
                    ``Anthropic crosses the real HTTP and SSE boundary``
                testCase
                    "Anthropic invalid accounting does not invalidate semantic content"
                    ``Anthropic invalid accounting does not invalidate semantic content``
                testCase
                    "Anthropic preserves native continuation blocks with direct tool attribution"
                    ``Anthropic preserves native continuation blocks with direct tool attribution``
                testCase
                    "Anthropic accepts an optional caller and a complete initial tool input"
                    ``Anthropic accepts an optional caller and a complete initial tool input``
                testCase
                    "Anthropic rejects unsupported callers and contradictory tool input snapshots"
                    ``Anthropic rejects unsupported callers and contradictory tool input snapshots``
                testCase
                    "Anthropic thinking signatures seal the thinking stream"
                    ``Anthropic thinking signatures seal the thinking stream``
                testCase
                    "Anthropic validates stop reason as a discriminated union"
                    ``Anthropic validates stop reason as a discriminated union``
                testCase
                    "Anthropic surfaces refusal details and never returns partial output"
                    ``Anthropic surfaces refusal details and never returns partial output``
                testCase
                    "Anthropic rejects a content delta without a matching started block"
                    ``Anthropic rejects a content delta without a matching started block``
                testCase
                    "Anthropic rejects content blocks after the message delta phase starts"
                    ``Anthropic rejects content blocks after the message delta phase starts``
                testCase
                    "Anthropic stop reason must agree with client tool blocks"
                    ``Anthropic stop reason must agree with client tool blocks``
                testCase
                    "OpenAI Chat preserves length termination evidence"
                    ``OpenAI Chat preserves length termination evidence``
                testCase
                    "Responses preserves max-output termination evidence"
                    ``Responses preserves max-output termination evidence``
                testCase
                    "Anthropic preserves max-token termination evidence"
                    ``Anthropic preserves max-token termination evidence``
                testCase
                    "Anthropic preserves context-window termination evidence"
                    ``Anthropic preserves context-window termination evidence``
                testCase
                    "provider SSE fails when the configured HTTP byte budget is crossed"
                    ``provider SSE fails when the configured HTTP byte budget is crossed``
                testCase
                    "a transient provider failure does not redispatch an unproven-idempotent request"
                    ``a transient provider failure does not redispatch an unproven-idempotent request``
                testCase
                    "OpenAI Chat request validation failure is never redispatched"
                    ``OpenAI Chat request validation failure is never redispatched``
                testCase
                    "OpenAI Chat request validation failure pauses one durable attempt"
                    ``OpenAI Chat request validation failure pauses one durable attempt``
                testCase
                    "provider HTTP errors preserve status and bounded provider details without guessing semantics"
                    ``provider HTTP errors preserve status and bounded provider details without guessing semantics``
                testCase
                    "a 401 marks its request credential even when the diagnostic body is oversized"
                    ``a 401 marks its request credential even when the diagnostic body is oversized`` ]
          testList
              "e2e"
              [ testCase
                    "Anthropic attribution and signature failures commit no Reply or tool effect"
                    ``Anthropic attribution and signature failures commit no Reply or tool effect``
                testCase
                    "key rotation after client construction cannot split authority attempt and dispatch lineage"
                    ``key rotation after client construction cannot split authority attempt and dispatch lineage``
                testCase
                    "real provider wire drives a native tool continuation through atomic runtime commits"
                    ``real provider wire drives a native tool continuation through atomic runtime commits``
                testCase
                    "malformed provider tool stream leaves only the input semantic and the model attempt failed"
                    ``malformed provider tool stream leaves only the input semantic and the model attempt failed``
                testCase
                    "an output-limited provider response leaves the semantic step due"
                    ``an output-limited provider response leaves the semantic step due`` ] ]
