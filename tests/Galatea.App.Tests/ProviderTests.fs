module Galatea.App.ProviderTests

open System
open System.IO
open System.Net
open System.Net.Sockets
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.Core
open Galatea.Runtime

let private ok =
    function
    | Ok value -> value
    | Error error -> failtestf "%A" error

let private noMedia (_: SessionId) (_: ExactContentRef) : Result<byte[], string> = Error "No media in this fixture."

let private limits =
    { maxParts = 32
      maxInlineUtf8Bytes = 16_384L
      maxReferencedBytes = 65_536L
      maxPreviewUtf8Bytes = 1024L }

let private body value = Content.text limits value |> ok

let private exact value =
    ExactText.tryCreate limits.maxInlineUtf8Bytes value |> ok

let private json value =
    use document = JsonDocument.Parse(value: string) in document.RootElement.Clone()

let private configuration kind =
    Config.parse (
        JsonSerializer.Serialize
            {| model =
                {| kind = kind
                   model = "fixture-model"
                   key_env = "GALATEA_PROVIDER_TEST_KEY" |} |}
    )
    |> ok
    |> _.model

let private session = SessionId.derive [ "fixture" ] |> ok

let private source =
    { principal = "alice"
      channel = "local"
      origin = InputOrigin.Principal }

let private declaration =
    BuiltinTools.declaration
        "sum"
        "Add numbers"
        "{\"type\":\"object\",\"properties\":{\"value\":{\"type\":\"integer\"},\"note\":{\"type\":\"string\"}},\"required\":[\"value\"]}"

let private request kind =
    { session = session
      binding =
        { model = "fixture-model"
          dialect = kind
          reasoningEffort = None
          workingDirectory = "/tmp"
          tools = set [ "sum" ]
          readScope = []
          writeScope = [] }
      prefix = body "instructions"
      purpose = ModelPurpose.Respond
      prefixDigest = "stable-prefix"
      tools = [ declaration ]
      conversation = [ TranscriptItem.UserInput(source, body "calculate") ]
      envelopes = []
      inputs = [] }

let private context stream observe =
    { session = session
      binding = (request "test").binding
      callId = CallId.derive [ "fixture" ] |> ok
      attemptId = AttemptId.derive [ "fixture" ] |> ok
      kind = AttemptKind.Execute
      deadline = Instant Int64.MaxValue
      stream = stream
      observeUsage = observe }

let private next request response =
    { request with
        conversation =
            request.conversation
            @ (Admission.items limits request.tools response |> Transcript.response)
            @ [ TranscriptItem.ToolResult("native-call", body "42")
                TranscriptItem.UserInput(source, body "explain") ]
        envelopes = response.envelope |> Option.toList }

let private responseJson =
    """{"status":"completed","output":[{"type":"reasoning","id":"r1","encrypted_content":"cipher","summary":[]},{"type":"message","content":[{"type":"output_text","text":"Checking"}]},{"type":"function_call","id":"f1","call_id":"native-call","name":"sum","arguments":"{\"value\":42}","status":"completed"}],"usage":{"input_tokens":20,"output_tokens":8,"input_tokens_details":{"cached_tokens":10}}}"""

let private messageJson =
    """{"type":"message","content":[{"type":"thinking","thinking":"brief","signature":"signed"},{"type":"text","text":"Checking"},{"type":"tool_use","id":"native-call","name":"sum","input":{"value":42}}],"stop_reason":"tool_use","usage":{"input_tokens":5,"output_tokens":8,"cache_read_input_tokens":10,"cache_creation_input_tokens":5}}"""

let private serve status (headers: (string * string) list) contentType responseBody action =
    use port = new TcpListener(IPAddress.Loopback, 0)
    port.Start()
    let number = (port.LocalEndpoint :?> IPEndPoint).Port
    port.Stop()
    let endpoint = $"http://127.0.0.1:{number}"
    use listener = new HttpListener()
    listener.Prefixes.Add(endpoint + "/")
    listener.Start()
    use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 5.0)

    let server =
        task {
            let! incoming = listener.GetContextAsync().WaitAsync deadline.Token
            use reader = new StreamReader(incoming.Request.InputStream, Encoding.UTF8)
            let! payload = reader.ReadToEndAsync(deadline.Token)
            incoming.Response.StatusCode <- status
            incoming.Response.ContentType <- contentType

            for key, value in headers do
                incoming.Response.Headers[key] <- value

            let bytes = Encoding.UTF8.GetBytes(responseBody: string)
            incoming.Response.ContentLength64 <- int64 bytes.Length
            do! incoming.Response.OutputStream.WriteAsync(bytes.AsMemory(), deadline.Token)
            incoming.Response.Close()
            return payload, incoming.Request.RawUrl
        }

    let value = action endpoint deadline.Token
    let sent = server.GetAwaiter().GetResult()
    value, sent

let tests =
    testList
        "providers"
        [ testList
              "unit"
              [ testCase "all dialects send retained image bytes and preserve tool result ordering"
                <| fun _ ->
                    let bytes =
                        Convert.FromBase64String
                            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAIAAACQd1PeAAAADElEQVR4nGP4z8AAAAMBAQDJ/pLvAAAAAElFTkSuQmCC"

                    let digest = ContentDigest.compute 65536L bytes |> ok

                    let reference =
                        ExactContentRef.tryCreate digest "image/png" bytes.LongLength None |> ok

                    let content =
                        AgentContent.tryCreate limits [ ContentPart.Text(exact "inspect"); ContentPart.Media reference ]
                        |> ok

                    let resolve received =
                        Expect.equal received reference "exact reference requested"
                        Ok bytes

                    let input dialect =
                        { request dialect with
                            conversation = [ TranscriptItem.UserInput(source, content) ] }

                    let responses =
                        ResponsesCodec.render (configuration "openai-responses") resolve (input "responses")
                        |> json

                    let image = responses.GetProperty("input").[0].GetProperty("content").[3]
                    Expect.equal (image.GetProperty("type").GetString()) "input_image" "native image input"

                    Expect.equal
                        (image.GetProperty("image_url").GetString())
                        ("data:image/png;base64," + Convert.ToBase64String bytes)
                        "exact bytes"

                    let messages =
                        MessagesCodec.render (configuration "anthropic") resolve (input "messages")
                        |> json

                    let image = messages.GetProperty("messages").[0].GetProperty("content").[3]

                    Expect.equal
                        (image.GetProperty("source").GetProperty("data").GetString())
                        (Convert.ToBase64String bytes)
                        "Messages bytes"

                    let chat =
                        ChatCodec.render (configuration "openai-chat") resolve (input "chat") |> json

                    Expect.equal
                        (chat.GetProperty("messages").[1].GetProperty("content").[3].GetProperty("type").GetString())
                        "image_url"
                        "Chat image"

                    let call id =
                        { providerCallId = id
                          name = "image"
                          arguments = exact "{}" }

                    let tools =
                        { request "chat" with
                            conversation =
                                [ TranscriptItem.ToolCall(call "a")
                                  TranscriptItem.ToolCall(call "b")
                                  TranscriptItem.ToolResult("a", content)
                                  TranscriptItem.ToolResult("b", body "done") ] }

                    let chat = ChatCodec.render (configuration "openai-chat") resolve tools |> json

                    let roles =
                        chat.GetProperty("messages").EnumerateArray()
                        |> Seq.map (fun message -> message.GetProperty("role").GetString())
                        |> Seq.toList

                    Expect.equal
                        roles
                        [ "system"; "assistant"; "tool"; "tool"; "user" ]
                        "all native results precede sourced tool images"

                    Expect.throws
                        (fun () ->
                            ResponsesCodec.render
                                (configuration "openai-responses")
                                (fun _ -> Ok [| 0uy |])
                                (input "responses")
                            |> ignore)
                        "corrupt bytes rejected"

                    Expect.throws
                        (fun () ->
                            ResponsesCodec.render
                                (configuration "openai-responses")
                                (ProviderMedia.bounded 1L resolve)
                                (input "responses")
                            |> ignore)
                        "aggregate media bound"

                    Expect.isGreaterThan
                        (Context.estimate (input "responses"))
                        (Context.estimate (request "responses"))
                        "image allowance participates in reservation"
                testCase "all dialects enforce envelope replay rules without changing neutral tool pairs"
                <| fun () ->
                    let chat =
                        """{"choices":[{"message":{"role":"assistant","content":"Checking","reasoning_content":"continuity-marker","tool_calls":[{"id":"native-call","type":"function","function":{"name":"sum","arguments":"{\"value\":42}"}}]},"finish_reason":"tool_calls"}],"usage":{"prompt_tokens":20,"completion_tokens":8}}"""

                    for kind, dialect, raw, decode, render, marker in
                        [ "openai-responses",
                          "responses",
                          responseJson,
                          ResponsesCodec.decode,
                          ResponsesCodec.render,
                          "cipher"
                          "anthropic", "messages", messageJson, MessagesCodec.decode, MessagesCodec.render, "signed"
                          "openai-chat", "chat", chat, ChatCodec.decode, ChatCodec.render, "continuity-marker" ] do
                        let baseConfig = configuration kind

                        let config =
                            { baseConfig with
                                capabilities =
                                    { baseConfig.capabilities with
                                        reasoningReplay = ReasoningReplay.SameModel
                                        reasoningField = Some "reasoning_content" } }

                        let first = request dialect
                        let decoded = decode limits config first (json raw)
                        let following = next first decoded
                        let renderText cfg (req: TurnRequest) = render cfg (noMedia req.session) req
                        let original = renderText config following
                        Expect.stringContains original marker (kind + " retains native continuity")

                        Expect.equal
                            (renderText config following)
                            original
                            "identical requests serialize deterministically"

                        for modified in
                            [ { following with
                                  prefixDigest = "changed" }
                              { following with envelopes = [] }
                              { following with
                                  envelopes =
                                      following.envelopes
                                      |> List.map (fun envelope -> { envelope with dialect = "foreign" }) } ] do
                            let rendered = renderText config modified

                            Expect.isFalse
                                (rendered.Contains(marker, StringComparison.Ordinal))
                                (kind + " discards invalid continuity")

                            Expect.stringContains rendered "native-call" "neutral tool identity survives invalidation"
                            Expect.stringContains rendered "explain" "new guidance survives invalidation"

                        let other = { config with model = "another-model" }

                        Expect.isFalse
                            ((renderText other following).Contains(marker, StringComparison.Ordinal))
                            "same_model rejects another model"

                        let always =
                            { other with
                                capabilities =
                                    { other.capabilities with
                                        reasoningReplay = ReasoningReplay.Always } }

                        Expect.stringContains
                            (renderText always following)
                            marker
                            "always allows another model in the same dialect"

                        let never =
                            { config with
                                capabilities =
                                    { config.capabilities with
                                        reasoningReplay = ReasoningReplay.None } }

                        Expect.isFalse
                            ((renderText never following).Contains(marker, StringComparison.Ordinal))
                            "none disables replay"
                testCase "all dialects preserve valid siblings and reject conflicting native identities"
                <| fun () ->
                    let responses =
                        """{"status":"completed","output":[{"type":"message","content":[{"type":"output_text","text":"progress"}]},{"type":"function_call","call_id":"same","name":"sum","arguments":"{\"value\":1}","status":"completed"},{"type":"function_call","call_id":"same","name":"sum","arguments":"{\"value\":2}","status":"completed"},{"type":"function_call","call_id":"good","name":"sum","arguments":"{\"value\":3}","status":"completed"},{"type":"function_call","name":"sum","arguments":"{"}]}"""

                    let messages =
                        """{"content":[{"type":"text","text":"progress"},{"type":"tool_use","id":"same","name":"sum","input":{"value":1}},{"type":"tool_use","id":"same","name":"sum","input":{"value":2}},{"type":"tool_use","id":"good","name":"sum","input":{"value":3}},{"type":"tool_use","name":"sum","input":{}}],"stop_reason":"tool_use"}"""

                    let chat =
                        """{"choices":[{"message":{"content":"progress","tool_calls":[{"type":"function","id":"same","function":{"name":"sum","arguments":"{\"value\":1}"}},{"type":"function","id":"same","function":{"name":"sum","arguments":"{\"value\":2}"}},{"type":"function","id":"good","function":{"name":"sum","arguments":"{\"value\":3}"}},{"type":"function","function":{"name":"sum","arguments":"{"}}]},"finish_reason":"tool_calls"}]}"""

                    for kind, dialect, raw, decode in
                        [ "openai-responses", "responses", responses, ResponsesCodec.decode
                          "anthropic", "messages", messages, MessagesCodec.decode
                          "openai-chat", "chat", chat, ChatCodec.decode ] do
                        let decoded = decode limits (configuration kind) (request dialect) (json raw)
                        let admitted = Admission.items limits [ declaration ] decoded

                        let calls =
                            admitted
                            |> List.choose (function
                                | ItemAdmission.Tool(_, call) -> Some call.providerCallId
                                | _ -> None)

                        Expect.equal calls [ "good" ] (kind + " admits only the unambiguous complete call")

                        Expect.equal
                            (admitted
                             |> List.filter (function
                                 | ItemAdmission.Reply _ -> true
                                 | _ -> false)
                             |> List.length)
                            1
                            "text survives malformed siblings"

                        Expect.equal
                            (admitted
                             |> List.filter (function
                                 | ItemAdmission.Diagnostic _ -> true
                                 | _ -> false)
                             |> List.length)
                            2
                            "both problems return as sourced diagnostics"

                        Expect.equal decoded.usage ModelUsage.unknown "missing usage is never invented"
                testCase "capabilities control strict publication and optional parallel fields"
                <| fun () ->
                    let strictTool =
                        BuiltinTools.declaration
                            "sum"
                            "Add numbers"
                            """{"type":"object","properties":{"value":{"type":"integer"}},"required":["value"],"additionalProperties":false}"""

                    for enabled in [ false; true ] do
                        for kind, dialect, render in
                            [ "openai-responses", "responses", ResponsesCodec.render
                              "anthropic", "messages", MessagesCodec.render
                              "openai-chat", "chat", ChatCodec.render ] do
                            let config = configuration kind

                            let config =
                                { config with
                                    capabilities =
                                        { config.capabilities with
                                            parallelTools = enabled
                                            strictSchema = enabled } }

                            let req =
                                { request dialect with
                                    tools = [ strictTool ] }

                            let rendered = render config (noMedia req.session) req |> json
                            let published = rendered.GetProperty("tools").[0]

                            let definition =
                                if dialect = "chat" then
                                    published.GetProperty("function")
                                else
                                    published

                            let strict =
                                match definition.TryGetProperty "strict" with
                                | true, value -> value.GetBoolean()
                                | _ -> false

                            Expect.equal strict enabled "strict mode is applied only when enabled and schema-preserving"

                            match dialect with
                            | "responses" ->
                                Expect.equal
                                    (rendered.GetProperty("parallel_tool_calls").GetBoolean())
                                    enabled
                                    "Responses parallel preference"
                            | "messages" ->
                                if not enabled then
                                    Expect.isTrue
                                        (rendered
                                            .GetProperty("tool_choice")
                                            .GetProperty("disable_parallel_tool_use")
                                            .GetBoolean())
                                        "Messages disables parallel tool use"
                            | _ ->
                                Expect.equal
                                    (fst (rendered.TryGetProperty "parallel_tool_calls"))
                                    enabled
                                    "Chat only sends an optional capability when declared supported"
                testCase "local context capacity changes do not invalidate the provider binding"
                <| fun () ->
                    let config = configuration "openai-responses"

                    let fingerprint value =
                        (ProviderFactory.create limits noMedia value).adapter

                    Expect.equal
                        (fingerprint
                            { config with
                                contextWindow = config.contextWindow * 2L })
                        (fingerprint config)
                        "context fit is Runtime policy"

                    Expect.notEqual
                        (fingerprint { config with model = "another-model" })
                        (fingerprint config)
                        "changing the actual model changes the binding"
                testCase "a changed model binding is refused before credential lookup or network access"
                <| fun () ->
                    let config = configuration "openai-responses"
                    let model = ProviderFactory.create limits noMedia config
                    let original = request "responses"

                    for binding in
                        [ { original.binding with
                              model = "different-model" }
                          { original.binding with
                              dialect = "messages" } ] do
                        match
                            model.turn
                                (context ignore ignore)
                                { original with binding = binding }
                                CancellationToken.None
                            |> fun work -> work.GetAwaiter().GetResult()
                        with
                        | CallOutcome.Refused problem ->
                            Expect.stringContains
                                (Content.preview (Problem.detail problem))
                                "binding"
                                "mismatch is explicit"
                        | outcome -> failtestf "Unexpected outcome %A" outcome
                testCase "Responses preserves native tool pairs and encrypted reasoning"
                <| fun () ->
                    let configuration = configuration "openai-responses"
                    let request = request "responses"

                    let response =
                        ResponsesCodec.decode limits configuration request (json responseJson)

                    Expect.equal response.usage.inputTokens (Some 20L) "total prompt usage is retained"
                    Expect.equal response.usage.cacheReadTokens (Some 10L) "cache use is explicit"

                    let rendered =
                        ResponsesCodec.render configuration (noMedia request.session) (next request response)
                        |> json

                    let input = rendered.GetProperty("input").EnumerateArray() |> Seq.toArray

                    Expect.equal
                        (input[1].GetProperty("encrypted_content").GetString())
                        "cipher"
                        "reasoning is replayed intact"

                    Expect.equal
                        (input[3].GetProperty("call_id").GetString())
                        "native-call"
                        "original native tool identity is replayed"

                    Expect.equal (input[4].GetProperty("call_id").GetString()) "native-call" "result is paired"

                    Expect.stringContains
                        (input[5].GetProperty("content").GetString() |> nonNull)
                        "explain"
                        "new guidance follows tool results"

                    let strict = rendered.GetProperty("tools").[0].GetProperty("parameters")
                    Expect.equal (strict.GetProperty("required").GetArrayLength()) 1 "optional fields remain optional"

                    Expect.equal
                        (strict.GetProperty("properties").GetProperty("note").GetProperty("type").GetString())
                        "string"
                        "external schemas do not gain null semantics"

                    Expect.isFalse
                        (rendered.GetProperty("tools").[0].GetProperty("strict").GetBoolean())
                        "strict mode is disabled when it would change the contract"
                testCase "Messages keeps signed thinking and groups tool results before guidance"
                <| fun () ->
                    let configuration = configuration "anthropic"
                    let request = request "messages"
                    let response = MessagesCodec.decode limits configuration request (json messageJson)
                    Expect.equal response.usage.inputTokens (Some 20L) "input includes cached and cache creation tokens"
                    let following = next request response

                    let rendered =
                        MessagesCodec.render configuration (noMedia request.session) following |> json

                    let messages = rendered.GetProperty("messages").EnumerateArray() |> Seq.toArray

                    Expect.equal
                        (messages[1].GetProperty("content").[0].GetProperty("signature").GetString())
                        "signed"
                        "thinking signature is preserved"

                    let trailing = messages[2].GetProperty("content")

                    Expect.equal
                        (trailing[0].GetProperty("type").GetString())
                        "tool_result"
                        "native results precede guidance in one user message"

                    Expect.equal (trailing[1].GetProperty("type").GetString()) "text" "guidance is the next block"

                    let changed =
                        MessagesCodec.render
                            configuration
                            (noMedia request.session)
                            { following with
                                prefixDigest = "changed" }
                        |> json

                    Expect.isFalse
                        (changed.GetRawText().Contains("signed", StringComparison.Ordinal))
                        "prefix changes drop bound reasoning"

                    Expect.stringContains
                        (changed.GetRawText())
                        "native-call"
                        "neutral calls remain after envelope invalidation"
                testCase "Chat assembles partial native arguments and retains final usage"
                <| fun () ->
                    let configuration = configuration "openai-chat"

                    let configuration =
                        { configuration with
                            capabilities =
                                { configuration.capabilities with
                                    reasoningReplay = ReasoningReplay.SameModel
                                    reasoningField = Some "reasoning_content"
                                    reasoningSummary = Some "reasoning_content" } }

                    let request = request "chat"
                    let deltas = ResizeArray<TextDelta>()
                    let usage = ResizeArray<ModelUsage>()

                    let stream =
                        ChatCodec.Stream(limits, configuration, request, context deltas.Add usage.Add)

                    stream.Receive
                        """{"choices":[{"index":0,"delta":{"content":"Checking","reasoning_content":"brief","tool_calls":[{"index":0,"id":"native-call","function":{"name":"sum","arguments":"{\"value\":"}}]},"finish_reason":null}]}"""
                    |> ignore

                    stream.Receive
                        """{"choices":[{"index":0,"delta":{"tool_calls":[{"index":0,"function":{"arguments":"42}"}}]},"finish_reason":"tool_calls"}]}"""
                    |> ignore

                    stream.Receive """{"choices":[],"usage":{"prompt_tokens":20,"completion_tokens":8}}"""
                    |> ignore

                    Expect.isFalse (stream.Receive "[DONE]") "done ends the stream"
                    let response = stream.Finish()

                    match response.items with
                    | [ ModelItem.Text _; ModelItem.ToolCall call ] ->
                        Expect.equal
                            (ExactText.value call.arguments)
                            "{\"value\":42}"
                            "tool arguments are assembled before admission"
                    | _ -> failtestf "Unexpected items %A" response.items

                    Expect.equal response.usage.outputTokens (Some 8L) "trailing usage survives"
                    Expect.equal usage.Count 1 "usage reaches the Attempt sink"
                    Expect.equal deltas.Count 2 "text and reasoning have separate deltas"

                    let rendered =
                        ChatCodec.render configuration (noMedia request.session) (next request response)
                        |> json

                    Expect.stringContains
                        (rendered.GetRawText())
                        "reasoning_content"
                        "declared reasoning field is replayed"
                testCase "Messages context-limit stops retain completed work and usage"
                <| fun () ->
                    let config = configuration "anthropic"

                    let result =
                        MessagesCodec.decode
                            limits
                            config
                            (request "messages")
                            (json (
                                messageJson.Replace(
                                    "\"stop_reason\":\"tool_use\"",
                                    "\"stop_reason\":\"model_context_window_exceeded\""
                                )
                            ))

                    Expect.equal result.stopReason StopReason.ContextLimit "generation reached context capacity"
                    Expect.equal result.usage.outputTokens (Some 8L) "work was generated and charged"

                    Expect.isTrue
                        (result.items
                         |> List.exists (function
                             | ModelItem.ToolCall _ -> true
                             | _ -> false))
                        "complete native calls remain admissible"
                testCase "incomplete items do not discard complete siblings"
                <| fun () ->
                    let configuration = configuration "openai-responses"

                    let response =
                        ResponsesCodec.decode
                            limits
                            configuration
                            (request "responses")
                            (json
                                """{"status":"incomplete","incomplete_details":{"reason":"max_output_tokens"},"output":[{"type":"message","content":[{"type":"output_text","text":"progress"}]},{"type":"function_call","call_id":"good","name":"sum","arguments":"{}","status":"completed"},{"type":"function_call","call_id":"bad","name":"sum","arguments":"{","status":"incomplete"}]}""")

                    Expect.equal response.stopReason StopReason.OutputLimit "output limit is distinct from natural stop"
                    let admitted = Admission.items limits [ declaration ] response
                    Expect.equal admitted.Length 3 "text, complete tool, and repair diagnostic all survive"

                    Expect.isTrue
                        (admitted
                         |> List.exists (function
                             | ItemAdmission.Diagnostic _ -> true
                             | _ -> false))
                        "incomplete item becomes visible feedback"
                testCase "Messages streaming assembles tool input at block stop"
                <| fun () ->
                    let stream =
                        MessagesCodec.Stream(
                            limits,
                            configuration "anthropic",
                            request "messages",
                            context ignore ignore
                        )

                    [ """{"type":"message_start","message":{"type":"message","content":[],"stop_reason":null,"usage":{"input_tokens":10,"output_tokens":0}}}"""
                      """{"type":"content_block_start","index":0,"content_block":{"type":"tool_use","id":"native-call","name":"sum","input":{}}}"""
                      """{"type":"content_block_delta","index":0,"delta":{"type":"input_json_delta","partial_json":"{\"value\":"}}"""
                      """{"type":"content_block_delta","index":0,"delta":{"type":"input_json_delta","partial_json":"42}"}}"""
                      """{"type":"content_block_stop","index":0}"""
                      """{"type":"message_delta","delta":{"stop_reason":"tool_use"},"usage":{"output_tokens":8}}"""
                      """{"type":"message_stop"}""" ]
                    |> List.iter (fun value -> stream.Receive value |> ignore)

                    match (stream.Finish()).items with
                    | [ ModelItem.ToolCall call ] ->
                        Expect.equal
                            (ExactText.value call.arguments)
                            "{\"value\":42}"
                            "the initial empty object was only a placeholder"
                    | _ -> failtest "Expected one native tool call" ]
          testList
              "integration"
              [ testCase "native adapters send real HTTP requests and decode SSE or JSON"
                <| fun () ->
                    let prior = Environment.GetEnvironmentVariable "GALATEA_PROVIDER_TEST_KEY"
                    Environment.SetEnvironmentVariable("GALATEA_PROVIDER_TEST_KEY", "fixture-token")

                    try
                        for kind, payload in
                            [ "openai-responses", responseJson
                              "anthropic", messageJson
                              "openai-chat",
                              """{"object":"chat.completion","choices":[{"message":{"content":"Checking","tool_calls":[{"id":"native-call","type":"function","function":{"name":"sum","arguments":"{}"}}]},"finish_reason":"tool_calls"}],"usage":{"prompt_tokens":20,"completion_tokens":8}}""" ] do
                            let outcome, (sent, _) =
                                serve 200 [] "application/json" payload (fun endpoint token ->
                                    let model =
                                        ProviderFactory.create
                                            limits
                                            noMedia
                                            { configuration kind with
                                                baseUrl = endpoint }

                                    model.turn
                                        (context ignore ignore)
                                        (request (ProviderJson.dialect (configuration kind)))
                                        token
                                    |> fun task -> task.GetAwaiter().GetResult())

                            match outcome with
                            | CallOutcome.Returned response ->
                                Expect.isTrue
                                    (response.items
                                     |> List.exists (function
                                         | ModelItem.ToolCall _ -> true
                                         | _ -> false))
                                    "native call reaches Runtime"
                            | _ -> failtestf "Unexpected provider outcome %A" outcome

                            Expect.stringContains sent "sum" "native declarations are sent"

                            Expect.isFalse
                                (sent.Contains("Decision", StringComparison.Ordinal))
                                "no Decision prompt remains"

                        let event =
                            "data: {\"type\":\"response.completed\",\"response\":" + responseJson + "}\n\n"

                        let outcome, _ =
                            serve 200 [] "text/event-stream" event (fun endpoint token ->
                                let model =
                                    ProviderFactory.create
                                        limits
                                        noMedia
                                        { configuration "openai-responses" with
                                            baseUrl = endpoint }

                                model.turn (context ignore ignore) (request "responses") token
                                |> fun task -> task.GetAwaiter().GetResult())

                        match outcome with
                        | CallOutcome.Returned _ -> ()
                        | _ -> failtestf "SSE failed: %A" outcome
                    finally
                        Environment.SetEnvironmentVariable("GALATEA_PROVIDER_TEST_KEY", prior)
                testCase "model family renders the selected model while retaining provider authority"
                <| fun () ->
                    let prior = Environment.GetEnvironmentVariable "GALATEA_PROVIDER_TEST_KEY"
                    Environment.SetEnvironmentVariable("GALATEA_PROVIDER_TEST_KEY", "fixture-token")

                    try
                        let outcome, (sent, _) =
                            serve 200 [] "application/json" responseJson (fun endpoint token ->
                                let family =
                                    ProviderFactory.family
                                        limits
                                        noMedia
                                        { configuration "openai-responses" with
                                            baseUrl = endpoint }

                                let original = request "responses"

                                let binding =
                                    { original.binding with
                                        model = "review-model"
                                        reasoningEffort = Some "high" }

                                let selected = family binding

                                Expect.notEqual
                                    selected.adapter
                                    (family original.binding).adapter
                                    "model changes the durable fingerprint"

                                selected.turn (context ignore ignore) { original with binding = binding } token
                                |> fun work -> work.GetAwaiter().GetResult())

                        Expect.equal
                            ((json sent).GetProperty("model").GetString())
                            "review-model"
                            "actual wire model matches the Session"

                        Expect.equal
                            ((json sent).GetProperty("reasoning").GetProperty("effort").GetString())
                            "high"
                            "wire reasoning effort follows the saved binding"

                        match outcome with
                        | CallOutcome.Returned _ -> ()
                        | other -> failtestf "Unexpected outcome %A" other
                    finally
                        Environment.SetEnvironmentVariable("GALATEA_PROVIDER_TEST_KEY", prior)
                testCase "native context-limit HTTP errors are distinct from other invalid requests"
                <| fun () ->
                    let prior = Environment.GetEnvironmentVariable "GALATEA_PROVIDER_TEST_KEY"
                    Environment.SetEnvironmentVariable("GALATEA_PROVIDER_TEST_KEY", "fixture-token")

                    try
                        for kind, payload, tooLarge in
                            [ "openai-responses",
                              """{"error":{"code":"context_length_exceeded","message":"Input exceeds the window."}}""",
                              true
                              "anthropic",
                              """{"type":"error","error":{"type":"invalid_request_error","message":"prompt is too long: 210000 tokens > 200000 maximum"}}""",
                              true
                              "openai-chat",
                              """{"error":{"code":"invalid_argument","message":"Tool description says context_length_exceeded."}}""",
                              false
                              "anthropic",
                              """{"error":{"type":"invalid_request_error","message":"tool name is too long"}}""",
                              false
                              "openai-chat", "not JSON", false ] do
                            let outcome, _ =
                                serve 400 [] "application/json" payload (fun endpoint token ->
                                    let config =
                                        { configuration kind with
                                            baseUrl = endpoint }

                                    let model = ProviderFactory.create limits noMedia config

                                    model.turn (context ignore ignore) (request (ProviderJson.dialect config)) token
                                    |> fun work -> work.GetAwaiter().GetResult())

                            match outcome with
                            | CallOutcome.Refused problem ->
                                Expect.equal
                                    (Problem.kind problem = ProblemKind.TooLarge)
                                    tooLarge
                                    "only native context errors ask Runtime to compact"
                            | other -> failtestf "Unexpected outcome %A" other
                    finally
                        Environment.SetEnvironmentVariable("GALATEA_PROVIDER_TEST_KEY", prior)
                testCase "native error frames and failed response bodies trigger context recovery"
                <| fun () ->
                    let prior = Environment.GetEnvironmentVariable "GALATEA_PROVIDER_TEST_KEY"
                    Environment.SetEnvironmentVariable("GALATEA_PROVIDER_TEST_KEY", "fixture-token")

                    try
                        for kind, media, payload in
                            [ "openai-responses",
                              "text/event-stream",
                              """data: {"type":"response.failed","response":{"status":"failed","error":{"code":"context_length_exceeded","message":"Exceeded the window."}}}"""
                              + "\n\n"
                              "anthropic",
                              "text/event-stream",
                              """data: {"type":"error","error":{"type":"invalid_request_error","message":"prompt is too long: 10 > 9"}}"""
                              + "\n\n"
                              "openai-chat",
                              "text/event-stream",
                              """data: {"error":{"code":"context_length_exceeded","message":"Exceeded the window."}}"""
                              + "\n\n"
                              "openai-responses",
                              "application/json",
                              """{"status":"failed","output":[],"error":{"code":"context_length_exceeded","message":"Exceeded the window."}}""" ] do
                            let outcome, _ =
                                serve 200 [] media payload (fun endpoint token ->
                                    let config =
                                        { configuration kind with
                                            baseUrl = endpoint }

                                    let model = ProviderFactory.create limits noMedia config

                                    model.turn (context ignore ignore) (request (ProviderJson.dialect config)) token
                                    |> fun work -> work.GetAwaiter().GetResult())

                            match outcome with
                            | CallOutcome.Refused problem ->
                                Expect.equal
                                    (Problem.kind problem)
                                    ProblemKind.TooLarge
                                    "transport preserves typed context pressure"
                            | other -> failtestf "Unexpected outcome %A" other
                    finally
                        Environment.SetEnvironmentVariable("GALATEA_PROVIDER_TEST_KEY", prior)
                testCase "HTTP status controls retries and malformed success is a failure"
                <| fun () ->
                    let prior = Environment.GetEnvironmentVariable "GALATEA_PROVIDER_TEST_KEY"
                    Environment.SetEnvironmentVariable("GALATEA_PROVIDER_TEST_KEY", "fixture-token")

                    try
                        for status, payload in [ 429, "{}"; 413, "{}"; 401, "{}"; 200, "{}" ] do
                            let outcome, _ =
                                serve status [ "Retry-After", "2" ] "application/json" payload (fun endpoint token ->
                                    let model =
                                        ProviderFactory.create
                                            limits
                                            noMedia
                                            { configuration "openai-responses" with
                                                baseUrl = endpoint }

                                    model.turn (context ignore ignore) (request "responses") token
                                    |> fun task -> task.GetAwaiter().GetResult())

                            match status, outcome with
                            | 429, CallOutcome.RetryAt(Instant due, _) ->
                                Expect.isGreaterThan
                                    due
                                    (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())
                                    "retry follows server delay"
                            | 413, CallOutcome.Refused problem ->
                                Expect.equal (Problem.kind problem) ProblemKind.TooLarge "context pressure is typed"
                            | 401, CallOutcome.Refused _ -> ()
                            | 200, CallOutcome.Failed _ -> ()
                            | _ -> failtestf "Unexpected status mapping: %d %A" status outcome
                    finally
                        Environment.SetEnvironmentVariable("GALATEA_PROVIDER_TEST_KEY", prior) ] ]
