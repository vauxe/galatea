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

let private providerError (problem: Problem) =
    match problem.kind with
    | ProblemKind.Provider error -> error
    | other -> failtestf "Expected structured provider error, got %A" other

let private noMedia (_: ExactContentRef) : Result<byte[], string> = Error "No media in this fixture."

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

type private ChunkedStream(bytes: byte[], chunkSize: int) =
    inherit MemoryStream(bytes, false)

    override _.ReadAsync(buffer: Memory<byte>, cancellation) =
        base.ReadAsync(buffer.Slice(0, min chunkSize buffer.Length), cancellation)

let private configuration kind =
    let source =
        if kind |> ProviderKind.tryParse |> ok |> ProviderKind.isSubscription then
            JsonSerializer.Serialize
                {| model =
                    {| kind = kind
                       model = "fixture-model" |} |}
        else
            JsonSerializer.Serialize
                {| model =
                    {| kind = kind
                       model = "fixture-model"
                       key_env = "GALATEA_PROVIDER_TEST_KEY" |} |}

    let config = Config.parse source |> ok |> _.model

    // HTTP fixtures select SSE explicitly; connection tests exercise WebSocket defaults.
    if config.kind = ProviderKind.Responses then
        { config with
            capabilities =
                { config.capabilities with
                    websockets = false } }
    else
        config

let private session = SessionId.derive [ "fixture" ] |> ok

let private source = InputSource.User

let private declaration =
    ToolContracts.declaration
        "sum"
        "Add numbers"
        "{\"type\":\"object\",\"properties\":{\"value\":{\"type\":\"integer\"},\"note\":{\"type\":\"string\"}},\"required\":[\"value\"]}"

let private request kind =
    { facts =
        { session = session
          binding =
            { model = "fixture-model"
              dialect = kind
              reasoningEffort = None
              workingDirectory = "/tmp"
              tools = set [ "sum" ] }
          prefix = body "instructions"
          purpose = ModelPurpose.Respond
          imageDetailPolicy = ImageDetailPolicy.PerImage
          prefixDigest = "stable-prefix"
          tools = [ declaration ]
          inputs = [] }
      conversation = [ TranscriptItem.Input(source, body "calculate") ]
      envelopes = [] }

let private context stream observe =
    { session = session
      binding = (request "test").binding
      callId = CallId.derive [ "fixture" ] |> ok


      deadline = Instant Int64.MaxValue
      stream = stream
      observeUsage = observe }

let private next request response =
    { request with
        conversation =
            request.conversation
            @ (Admission.items limits request.tools response |> Transcript.response)
            @ [ TranscriptItem.ToolResult("native-call", body "42")
                TranscriptItem.Input(source, body "explain") ]
        envelopes = response.envelope |> Option.toList }

let private responseJson =
    """{"status":"completed","output":[{"type":"reasoning","id":"r1","encrypted_content":"cipher","summary":[]},{"type":"message","content":[{"type":"output_text","text":"Checking"}]},{"type":"function_call","id":"f1","call_id":"native-call","name":"sum","arguments":"{\"value\":42}","status":"completed"}],"usage":{"input_tokens":20,"output_tokens":8,"input_tokens_details":{"cached_tokens":10}}}"""

let private contentFilteredJson =
    """{"status":"incomplete","incomplete_details":{"reason":"content_filter"},"output":[{"type":"message","content":[{"type":"output_text","text":"progress"}]},{"type":"function_call","call_id":"good","name":"sum","arguments":"{}","status":"completed"},{"type":"function_call","call_id":"bad","name":"sum","arguments":"{","status":"incomplete"}],"usage":{"input_tokens":20,"output_tokens":8}}"""

let private messageJson =
    """{"type":"message","content":[{"type":"thinking","thinking":"brief","signature":"signed"},{"type":"text","text":"Checking"},{"type":"tool_use","id":"native-call","name":"sum","input":{"value":42}}],"stop_reason":"tool_use","usage":{"input_tokens":5,"output_tokens":8,"cache_read_input_tokens":10,"cache_creation_input_tokens":5}}"""

let private conformanceCases =
    [ "openai-responses",
      "responses",
      "cipher",
      """{"status":"completed","output":[{"type":"reasoning","id":"r1","encrypted_content":"cipher","summary":[]},{"type":"message","content":[{"type":"output_text","text":"Working"}]},{"type":"function_call","call_id":"a","name":"sum","arguments":"{\"value\":1}","status":"completed"},{"type":"function_call","call_id":"b","name":"sum","arguments":"{\"value\":2}","status":"completed"}],"usage":{"input_tokens":20,"output_tokens":8,"input_tokens_details":{"cached_tokens":10}}}"""
      "anthropic",
      "messages",
      "signed",
      """{"type":"message","content":[{"type":"thinking","thinking":"brief","signature":"signed"},{"type":"text","text":"Working"},{"type":"tool_use","id":"a","name":"sum","input":{"value":1}},{"type":"tool_use","id":"b","name":"sum","input":{"value":2}}],"stop_reason":"tool_use","usage":{"input_tokens":5,"output_tokens":8,"cache_read_input_tokens":10,"cache_creation_input_tokens":5}}"""
      "openai-chat",
      "chat",
      "continuity-marker",
      """{"object":"chat.completion","choices":[{"message":{"content":"Working","reasoning_content":"continuity-marker","tool_calls":[{"id":"a","type":"function","function":{"name":"sum","arguments":"{\"value\":1}"}},{"id":"b","type":"function","function":{"name":"sum","arguments":"{\"value\":2}"}}]},"finish_reason":"tool_calls"}],"usage":{"prompt_tokens":20,"completion_tokens":8,"prompt_tokens_details":{"cached_tokens":10}}}""" ]

let private malformedCases =
    [ "openai-responses",
      "responses",
      """{"status":"completed","output":[{"type":"message","content":[{"type":"output_text","text":"progress"}]},{"type":"function_call","call_id":"same","name":"sum","arguments":"{\"value\":1}","status":"completed"},{"type":"function_call","call_id":"same","name":"sum","arguments":"{\"value\":2}","status":"completed"},{"type":"function_call","call_id":"good","name":"sum","arguments":"{\"value\":3}","status":"completed"},{"type":"function_call","call_id":"partial","name":"sum","arguments":"{","status":"incomplete"}]}"""
      "anthropic",
      "messages",
      """{"type":"message","content":[{"type":"text","text":"progress"},{"type":"tool_use","id":"same","name":"sum","input":{"value":1}},{"type":"tool_use","id":"same","name":"sum","input":{"value":2}},{"type":"tool_use","id":"good","name":"sum","input":{"value":3}},{"type":"tool_use","name":"sum","input":{}}],"stop_reason":"tool_use"}"""
      "openai-chat",
      "chat",
      """{"object":"chat.completion","choices":[{"message":{"content":"progress","tool_calls":[{"type":"function","id":"same","function":{"name":"sum","arguments":"{\"value\":1}"}},{"type":"function","id":"same","function":{"name":"sum","arguments":"{\"value\":2}"}},{"type":"function","id":"good","function":{"name":"sum","arguments":"{\"value\":3}"}},{"type":"function","id":"partial","function":{"name":"sum","arguments":"{"}}]},"finish_reason":"tool_calls"}]}""" ]

let private sharedConformanceCases =
    let _, _, marker, payload = List.head conformanceCases

    conformanceCases @ [ "openai-chatgpt", "responses", marker, payload ]

let private sharedMalformedCases =
    let _, _, payload = List.head malformedCases

    malformedCases @ [ "openai-chatgpt", "responses", payload ]

let private conformanceConfiguration kind =
    let config = configuration kind

    if kind = "openai-chat" then
        { config with
            capabilities =
                { config.capabilities with
                    reasoningReplay = ReasoningReplay.SameModel
                    reasoningField = Some "reasoning_content" } }
    else
        config

let private returned =
    function
    | CallOutcome.Returned response -> response
    | other -> failtestf "Expected returned provider turn, got %A" other

let private pairedTurn (first: TurnRequest) (response: TurnResponse) =
    let calls =
        response.items
        |> List.choose (function
            | ModelItem.ToolCall call -> Some call.providerCallId
            | _ -> None)

    Expect.equal calls [ "a"; "b" ] "fixture returns two ordered native calls"

    { first with
        conversation =
            first.conversation
            @ (Admission.items limits first.tools response |> Transcript.response)
            @ [ TranscriptItem.ToolResult("a", body "one")
                TranscriptItem.ToolResult("b", body "two")
                TranscriptItem.Input(source, body "continue") ]
        envelopes = response.envelope |> Option.toList }

let private serve status (headers: (string * string) list) contentType responseBody action =
    task {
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

                if incoming.Request.RawUrl = "/messages" then
                    Expect.equal
                        incoming.Request.Headers["anthropic-version"]
                        "2026-10-21"
                        "Messages uses the audited API version"

                    let wire = json payload

                    for field in [ "temperature"; "top_p"; "top_k" ] do
                        Expect.isFalse ((wire.TryGetProperty field) |> fst) "removed sampling parameters are absent"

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

        let! value = action endpoint deadline.Token
        let! sent = server
        return value, sent
    }

let private chatGptRegistration: ChatGptOAuth.Registration =
    { clientId = "oaiapp_fixture"
      subject = "fixture-user"
      email = None
      tokens =
        Some
            { accessToken = "fixture-access"
              refreshToken = Some "fixture-refresh"
              idToken = "fixture-id"
              expiresAt = DateTimeOffset.UtcNow.AddHours 1.
              scopes = [ ChatGptOAuth.permission ] } }

let private serveSubscription status (headers: (string * string) list) responseBody action =
    task {
        let authDirectory =
            Path.Combine(Path.GetTempPath(), "galatea-auth-" + Guid.NewGuid().ToString("N"))

        let authPath = Path.Combine(authDirectory, "account.json")
        ChatGptCredentials.write authPath chatGptRegistration

        try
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
                    Expect.equal incoming.Request.HttpMethod "POST" "subscription uses public HTTP"

                    Expect.equal incoming.Request.Headers["Authorization"] "Bearer fixture-access" "own OAuth grant"
                    use reader = new StreamReader(incoming.Request.InputStream)
                    let! payload = reader.ReadToEndAsync(deadline.Token)
                    incoming.Response.StatusCode <- status

                    incoming.Response.ContentType <-
                        if status = 200 then
                            "text/event-stream"
                        else
                            "application/json"

                    for name, value in headers do
                        incoming.Response.Headers[name] <- value

                    let result =
                        if status = 200 then
                            "data: {\"type\":\"response.completed\",\"response\":" + responseBody + "}\n\n"
                        else
                            responseBody

                    let bytes = Encoding.UTF8.GetBytes result
                    incoming.Response.ContentLength64 <- int64 bytes.Length
                    do! incoming.Response.OutputStream.WriteAsync(bytes.AsMemory(), deadline.Token)
                    incoming.Response.Close()
                    return payload, incoming.Request.RawUrl
                }

            let! value = action endpoint authPath deadline.Token
            let! awaited2 = server
            return value, awaited2
        finally
            Directory.Delete(authDirectory, true)
    }

let private serveAdapter status headers payload (config: ProviderConfiguration) (turn: TurnRequest) observe =
    task {
        if ProviderKind.isSubscription config.kind then
            return!
                serveSubscription status headers payload (fun endpoint authPath token ->
                    task {
                        let selected =
                            { config with
                                baseUrl = endpoint
                                authFile = Some authPath }

                        let model = ProviderFixture.create limits noMedia selected
                        return! (model.turn (context ignore observe) turn token)
                    })

        else
            return!
                serve status headers "application/json" payload (fun endpoint token ->
                    task {
                        let model = ProviderFixture.create limits noMedia { config with baseUrl = endpoint }
                        return! (model.turn (context ignore observe) turn token)
                    })

    }

let private invoke (config: ProviderConfiguration) (turn: TurnRequest) payload =
    task {
        let observed = ResizeArray<ModelUsage>()
        let! awaited7 = serveAdapter 200 [] payload config turn observed.Add
        let outcome, (sent, path) = awaited7
        return outcome, sent, (path |> Option.ofObj |> Option.defaultValue ""), List.ofSeq observed
    }

let private serveWire kind media headers payload context =
    task {
        return!
            serve 200 headers media payload (fun endpoint token ->
                task {
                    let source: ChatGptAuth.Source =
                        { authorize = fun _ -> Task.FromResult { headers = []; onUnauthorized = None } }

                    use scope =
                        new ProviderFactory.Scope((fun _ -> Some source), ExecutionLimits.defaults.maxProviderTurns)

                    let config =
                        { configuration kind with
                            baseUrl = endpoint }

                    let model = scope.Create limits noMedia config
                    return! (model.turn context (request (ProviderJson.dialect config)) token)
                })

    }

let private nativePairs kind sent =
    let wire = json sent

    match kind with
    | "openai-responses"
    | "openai-chatgpt" ->
        wire.GetProperty("input").EnumerateArray()
        |> Seq.choose (fun item ->
            match item.TryGetProperty("type") with
            | true, kind when kind.GetString() = "function_call" ->
                Some("call:" + (item.GetProperty("call_id").GetString() |> nonNull))
            | true, kind when kind.GetString() = "function_call_output" ->
                Some("result:" + (item.GetProperty("call_id").GetString() |> nonNull))
            | _ -> None)
        |> Seq.toList
    | "anthropic" ->
        wire.GetProperty("messages").EnumerateArray()
        |> Seq.collect (fun message -> message.GetProperty("content").EnumerateArray())
        |> Seq.choose (fun item ->
            match item.TryGetProperty("type") with
            | true, kind when kind.GetString() = "tool_use" ->
                Some("call:" + (item.GetProperty("id").GetString() |> nonNull))
            | true, kind when kind.GetString() = "tool_result" ->
                Some("result:" + (item.GetProperty("tool_use_id").GetString() |> nonNull))
            | _ -> None)
        |> Seq.toList
    | _ ->
        wire.GetProperty("messages").EnumerateArray()
        |> Seq.collect (fun message ->
            match message.GetProperty("role").GetString() with
            | "assistant" ->
                match message.TryGetProperty("tool_calls") with
                | true, calls ->
                    calls.EnumerateArray()
                    |> Seq.map (fun call -> "call:" + (call.GetProperty("id").GetString() |> nonNull))
                | _ -> Seq.empty
            | "tool" -> Seq.singleton ("result:" + (message.GetProperty("tool_call_id").GetString() |> nonNull))
            | _ -> Seq.empty)
        |> Seq.toList

let tests =
    testList
        "providers"
        [ testList
              "unit"
              [ testCase "provider decoding preserves diagnostic text without debug quoting"
                <| fun () ->
                    let mutable observed = None

                    try
                        ProviderJson.parse "{" |> ignore
                    with JsonValue.InvalidJson detail ->
                        observed <- Some detail

                    Expect.equal
                        observed
                        (Some "Provider JSON must be valid JSON")
                        "decoder reports the original refusal"
                testCase "native JSON copies retain opaque fields after the source document closes"
                <| fun () ->
                    let first, second, replay =
                        use document =
                            JsonDocument.Parse
                                """{"status":"completed","id":"response","output":[{"id":"item","type":"future","opaque":{"integer":123456789012345678901234567890,"decimal":1.2300e+45,"missing":null,"text":"中文🙂\n","items":[false,null,{"x":"y"}]}}]}"""

                        let item = document.RootElement.GetProperty("output")[0]

                        ProviderJson.objectNode item,
                        ProviderJson.objectNode item,
                        (ResponsesCodec.continuation document.RootElement
                         |> Option.get
                         |> snd
                         |> List.exactlyOne)

                    // Editing one replay copy must not alter another copy or retain the source document.
                    first.Remove "opaque" |> ignore

                    for node in [ second :> System.Text.Json.Nodes.JsonNode; replay ] do
                        use document = JsonDocument.Parse(node.ToJsonString())
                        let opaque = document.RootElement.GetProperty "opaque"

                        Expect.equal
                            (document.RootElement.GetProperty("type").GetString())
                            "future"
                            "unknown item type retained"

                        Expect.equal
                            (opaque.GetProperty("integer").GetRawText())
                            "123456789012345678901234567890"
                            "large number stays exact"

                        Expect.equal
                            (opaque.GetProperty("decimal").GetRawText())
                            "1.2300e+45"
                            "numeric token stays exact"

                        Expect.equal
                            (opaque.GetProperty("missing").ValueKind)
                            JsonValueKind.Null
                            "explicit null retained"

                        Expect.equal (opaque.GetProperty("text").GetString()) "中文🙂\n" "Unicode and escapes retained"
                        let items = opaque.GetProperty "items"
                        Expect.equal (items.GetArrayLength()) 3 "array shape retained"
                        Expect.equal (items[0].GetBoolean()) false "boolean retained"
                        Expect.equal (items[1].ValueKind) JsonValueKind.Null "array null retained"
                        Expect.equal (items[2].GetProperty("x").GetString()) "y" "nested field retained"

                testCaseTask "SSE strips only the leading BOM across byte boundaries"
                <| fun () ->
                    task {
                        for prefix in [ ""; "\uFEFF" ] do
                            for chunkSize in [ 1; 2; 3; 8192 ] do
                                let bytes =
                                    Encoding.UTF8.GetBytes(prefix + "data: first\r\n\r\ndata: \uFEFFsecond\n\n")

                                use content = new Net.Http.StreamContent(new ChunkedStream(bytes, chunkSize))
                                let received = ResizeArray<string>()

                                do!
                                    (HttpBody.readSse
                                        1024
                                        content
                                        (fun value ->
                                            received.Add value
                                            true)
                                        CancellationToken.None)

                                Expect.sequenceEqual received [ "first"; "\uFEFFsecond" ] "stream BOM is not event data"
                    }
                testCase "reasoning summary settings retain provider semantics and reject unsupported values"
                <| fun () ->
                    let configured kind summary =
                        Config.parse (
                            sprintf
                                """{"model":{"kind":"%s","model":"fixture","key_env":"UNUSED","capabilities":{"reasoning_summary":"%s"}}}"""
                                kind
                                summary
                        )

                    for value, expected in
                        [ "auto", Some "auto"
                          "concise", Some "concise"
                          "detailed", Some "detailed"
                          "summary", Some "auto"
                          "none", None ] do
                        let config = configured "openai-responses" value |> ok |> _.model
                        let wire = ResponsesCodec.render config noMedia (request "responses") |> json

                        let actual =
                            JsonValue.field wire "reasoning"
                            |> Option.bind (fun reasoning -> JsonValue.optionalString reasoning "summary")

                        Expect.equal actual expected "the requested summary selection reaches the API"

                    for value in [ "summary"; "summarized"; "none" ] do
                        configured "anthropic" value |> ok |> ignore

                    for kind, value in
                        [ "openai-responses", "verbose"
                          "anthropic", "detailed"
                          "deepseek-responses", "auto"
                          "stub", "auto"
                          "openai-chat", " " ] do
                        Expect.isError (configured kind value) "invalid options fail before inference"

                testCase "Messages strict optional budgets preserve schemas and OpenAI eligibility"
                <| fun () ->
                    let schema =
                        """{"type":"object","properties":{"required":{"type":"string"},"nested":{"type":"object","properties":{"a":{"type":"string"},"b":{"type":"string"}},"additionalProperties":false}},"required":["required"],"additionalProperties":false}"""

                    let input =
                        (let requestFactsSource = request "messages"

                         { requestFactsSource with
                             facts =
                                 { requestFactsSource.facts with
                                     tools =
                                         [ for i in 1..9 ->
                                               ToolContracts.declaration ("tool_" + string i) "Optional fields" schema ] } })

                    let wire = MessagesCodec.render (configuration "anthropic") noMedia input |> json

                    let strict =
                        wire.GetProperty("tools").EnumerateArray()
                        |> Seq.map (fun tool -> tool.TryGetProperty "strict" |> fst)
                        |> Seq.toList

                    Expect.equal
                        strict
                        ([ for _ in 1..8 -> true ] @ [ false ])
                        "24 optional fields across nested objects exhaust the shared budget"

                    for tool in wire.GetProperty("tools").EnumerateArray() do
                        Expect.equal
                            (tool.GetProperty("input_schema").GetRawText())
                            schema
                            "optional fields are not rewritten"

                    for dialect in [ ProviderDialect.Responses; ProviderDialect.Chat ] do
                        Expect.isFalse
                            (ProviderJson.supportsStrict dialect (System.Text.Json.Nodes.JsonNode.Parse schema))
                            "OpenAI still requires every property"

                testCase "DeepSeek Chat uses system instructions and retains reasoning across completed turns"
                <| fun () ->
                    let config = configuration "deepseek-chat"
                    Expect.equal config.baseUrl "https://api.deepseek.com" "explicit provider selects its endpoint"
                    let first = request "chat"
                    let mutable input = first

                    for i in 1..3 do
                        let raw =
                            sprintf
                                """{"choices":[{"message":{"content":"answer-%d","reasoning_content":"thinking-%d"},"finish_reason":"stop"}]}"""
                                i
                                i

                        let response = ChatCodec.decode limits config input (json raw)

                        input <-
                            { input with
                                conversation =
                                    input.conversation
                                    @ (Admission.items limits input.tools response |> Transcript.response)
                                    @ (if i = 2 then
                                           []
                                       else
                                           [ TranscriptItem.Input(source, body "continue") ])
                                envelopes = input.envelopes @ Option.toList response.envelope }

                    let reasoningOnly =
                        ChatCodec.decode
                            limits
                            config
                            input
                            (json
                                """{"choices":[{"message":{"content":"","reasoning_content":"thinking-only"},"finish_reason":"length"}]}""")

                    input <-
                        { input with
                            envelopes = input.envelopes @ Option.toList reasoningOnly.envelope }

                    let config =
                        { config with
                            capabilities =
                                { config.capabilities with
                                    reasoningReplay = ReasoningReplay.None } }

                    input <-
                        { input with
                            facts =
                                { input.facts with
                                    prefixDigest = "changed"
                                    prefix = body "new instructions" }
                            envelopes = List.rev input.envelopes }

                    let wire = ChatCodec.render config noMedia input |> json

                    Expect.equal
                        (wire.GetProperty("messages").[0].GetProperty("role").GetString())
                        "system"
                        "system authority is preserved"

                    Expect.equal
                        (wire.GetProperty("max_tokens").GetInt64())
                        config.maxOutputTokens
                        "DeepSeek token limit"

                    Expect.isFalse (wire.TryGetProperty "max_completion_tokens" |> fst) "no OpenAI token field"
                    Expect.isFalse (wire.TryGetProperty "parallel_tool_calls" |> fst) "no unsupported tool flag"

                    let reasoning =
                        wire.GetProperty("messages").EnumerateArray()
                        |> Seq.choose (fun item -> JsonValue.optionalString item "reasoning_content")
                        |> Seq.toList

                    Expect.equal
                        reasoning
                        [ "thinking-1"; "thinking-2"; "thinking-3"; "thinking-only" ]
                        "all completed assistant turns retain required thinking in transcript order"

                    let wire =
                        ChatCodec.render
                            { config with
                                reasoningEffort = Some "none" }
                            noMedia
                            first
                        |> json

                    Expect.equal
                        (wire.GetProperty("thinking").GetProperty("type").GetString())
                        "disabled"
                        "none disables Chat thinking explicitly"

                testCase "DeepSeek Responses preserves instructions and streams replayable plaintext thinking"
                <| fun () ->
                    let config = configuration "deepseek-responses"
                    Expect.isFalse config.capabilities.websockets "stateless HTTP transport"
                    let input = request "responses"
                    let deltas = ResizeArray<_>()
                    let stream = ResponsesCodec.Stream(limits, config, input, context deltas.Add ignore)

                    stream.Receive """{"type":"response.reasoning_text.delta","delta":"thinking"}"""
                    |> ignore

                    stream.Receive
                        """{"type":"response.completed","response":{"status":"completed","output":[{"type":"reasoning","content":[{"type":"reasoning_text","text":"thinking"}]},{"type":"message","role":"assistant","content":[{"type":"output_text","text":"answer"}]}]}}"""
                    |> ignore

                    let response = stream.Finish()
                    Expect.equal response.visibleReasoning (Some "thinking") "plaintext reasoning is displayable"

                    Expect.equal
                        (deltas |> Seq.map (fun item -> item.reasoning, item.text) |> Seq.toList)
                        [ true, "thinking" ]
                        "DeepSeek delta reaches the sink"

                    let following =
                        { input with
                            facts =
                                { input.facts with
                                    prefixDigest = "changed" }
                            conversation =
                                input.conversation
                                @ (Admission.items limits input.tools response |> Transcript.response)
                                @ [ TranscriptItem.Input(source, body "continue") ]
                            envelopes = Option.toList response.envelope }

                    let wire = ResponsesCodec.render config noMedia following |> json

                    Expect.equal
                        (wire.GetProperty("instructions").GetString())
                        "instructions"
                        "top-level instructions keep system authority"

                    Expect.equal
                        (wire.GetProperty("max_output_tokens").GetInt64())
                        config.maxOutputTokens
                        "output token limit"

                    for name in [ "store"; "include"; "prompt_cache_key"; "parallel_tool_calls"; "reasoning" ] do
                        Expect.isFalse (wire.TryGetProperty name |> fst) (name + " is omitted")

                    let items = wire.GetProperty("input").EnumerateArray() |> Seq.toList

                    Expect.isFalse
                        (items
                         |> List.exists (fun item -> JsonValue.optionalString item "role" = Some "developer"))
                        "no instruction downgrade to user"

                    Expect.isTrue
                        (items
                         |> List.exists (fun item -> JsonValue.optionalString item "type" = Some "reasoning"))
                        "completed-turn thinking survives a prefix change"

                testCase "DeepSeek rejects capabilities the adapter cannot honor"
                <| fun () ->
                    for kind in [ "deepseek-chat"; "deepseek-responses" ] do
                        for setting in
                            [ "\"websockets\":true"
                              "\"strict_schema\":true"
                              "\"parallel_tool_calls\":false" ] do
                            let source =
                                sprintf
                                    """{"model":{"kind":"%s","model":"fixture","key_env":"UNUSED","capabilities":{%s}}}"""
                                    kind
                                    setting

                            Expect.isError (Config.parse source) "unsupported behavior must not be silently ignored"

                    Expect.isError
                        (Config.parse
                            """{"model":{"kind":"deepseek-chat","model":"fixture","key_env":"UNUSED","capabilities":{"reasoning_field":"reasoning"}}}""")
                        "required continuity field cannot be overridden"

                testCase "Messages strict limits apply across the complete tool request"
                <| fun () ->
                    let config = configuration "anthropic"

                    let schemas =
                        [ """{"type":"object","properties":{},"required":[],"additionalProperties":false}""", 20
                          """{"type":"object","properties":{"x":{"type":["string","null"]}},"required":["x"],"additionalProperties":false}""",
                          16
                          """{"type":"object","properties":{"x":{"type":"array","items":{"anyOf":[{"type":"string"},{"type":"integer"}]}}},"required":["x"],"additionalProperties":false}""",
                          16 ]

                    for schema, maximum in schemas do
                        for count in [ maximum; maximum + 1 ] do
                            let input =
                                (let requestFactsSource = request "messages"

                                 { requestFactsSource with
                                     facts =
                                         { requestFactsSource.facts with
                                             tools =
                                                 [ for index in 1..count ->
                                                       ToolContracts.declaration
                                                           ("tool_" + string index)
                                                           "Fixture"
                                                           schema ] } })

                            let rendered = MessagesCodec.render config noMedia input |> json
                            let tools = rendered.GetProperty("tools").EnumerateArray() |> Seq.toList
                            let strict = tools |> List.filter (fun tool -> tool.TryGetProperty "strict" |> fst)
                            Expect.equal strict.Length maximum "strict count stays within the request budget"
                            Expect.equal tools.Length count "all offered tools remain available"

                            for tool in tools do
                                Expect.equal
                                    (tool.GetProperty("input_schema").GetRawText())
                                    schema
                                    "fallback preserves the declared schema"

                            Expect.equal
                                (MessagesCodec.render config noMedia input)
                                (rendered.GetRawText())
                                "selection is deterministic"
                testCase "Messages binds retained thinking to the rendered prefix after configuration changes"
                <| fun () ->
                    let config = configuration "anthropic"

                    let input =
                        (let requestFactsSource = request "messages"

                         { requestFactsSource with
                             facts =
                                 { requestFactsSource.facts with
                                     tools =
                                         [ ToolContracts.declaration
                                               "sum"
                                               "Fixture"
                                               """{"type":"object","properties":{"value":{"type":"integer"}},"required":["value"],"additionalProperties":false}""" ] } })

                    let response = MessagesCodec.decode limits config input (json messageJson)
                    let following = next input response

                    let render config input =
                        MessagesCodec.render config noMedia input

                    Expect.stringContains (render config following) "signed" "unchanged prefix keeps thinking"

                    let changed =
                        { config with
                            capabilities =
                                { config.capabilities with
                                    strictSchema = false } }

                    let wire = render changed following
                    Expect.isFalse (wire.Contains "signed") "strict configuration changes invalidate signatures"
                    Expect.stringContains wire "native-call" "neutral tool pairing survives"

                    let newResponse =
                        MessagesCodec.decode
                            limits
                            changed
                            following
                            (json (messageJson.Replace("signed", "new-signature")))

                    let resumed =
                        { next following newResponse with
                            envelopes = following.envelopes @ Option.toList newResponse.envelope }

                    Expect.stringContains
                        (render changed resumed)
                        "new-signature"
                        "new thinking binds to the new wire prefix"

                    let effort =
                        { config with
                            reasoningEffort = Some "high"
                            capabilities =
                                { config.capabilities with
                                    parallelTools = false } }

                    Expect.stringContains
                        (render effort following)
                        "signed"
                        "effort and tool_choice are outside the bound prefix"

                    let legacyContent =
                        System.Text.Json.Nodes.JsonNode.Parse(ExactText.value response.envelope.Value.content)
                        |> nonNull

                    (nonNull legacyContent[0]).AsObject().Remove("prefix") |> ignore

                    let legacy =
                        { response.envelope.Value with
                            content = exact (legacyContent.ToJsonString()) }

                    Expect.isFalse
                        ((render
                            config
                            { following with
                                envelopes = [ legacy ] })
                            .Contains
                            "signed")
                        "unverifiable legacy signatures fall back to neutral history"
                testCase "Chat rejects unsupported stream tool types without losing valid sibling calls"
                <| fun () ->
                    let config = configuration "openai-chat"
                    let input = request "chat"
                    let stream = ChatCodec.Stream(limits, config, input, context ignore ignore)

                    stream.Receive
                        """{"choices":[{"index":0,"delta":{"tool_calls":[{"index":0,"id":"bad","type":"unknown","function":{"name":"sum","arguments":"{\"value\":1}"}},{"index":1,"id":"good","type":"function","function":{"name":"sum","arguments":"{\"value\":2}"}}]},"finish_reason":null}]}"""
                    |> ignore

                    stream.Receive
                        """{"choices":[{"index":0,"delta":{"tool_calls":[{"index":0,"type":"function"}]},"finish_reason":"tool_calls"}]}"""
                    |> ignore

                    let result = stream.Finish()

                    let calls =
                        Admission.items limits input.tools result
                        |> Transcript.response
                        |> List.choose (function
                            | TranscriptItem.ToolCall call -> Some call.providerCallId
                            | _ -> None)

                    Expect.equal calls [ "good" ] "an unsupported type cannot become executable in a later delta"

                    Expect.isTrue
                        (result.items
                         |> List.exists (function
                             | ModelItem.Invalid _ -> true
                             | _ -> false))
                        "bad call produces a diagnostic"
                testCase "Chat rejects choice content after finish while retaining final usage"
                <| fun () ->
                    let make () =
                        ChatCodec.Stream(limits, configuration "openai-chat", request "chat", context ignore ignore)

                    for delta in
                        [ """{"content":"late"}"""
                          """{"tool_calls":[{"index":0,"id":"late","type":"function","function":{"name":"sum","arguments":"{}"}}]}""" ] do
                        let stream = make ()

                        stream.Receive """{"choices":[{"index":0,"delta":{"content":"done"},"finish_reason":"stop"}]}"""
                        |> ignore

                        Expect.throwsT<JsonValue.InvalidJson>
                            (fun () ->
                                stream.Receive(
                                    "{\"choices\":[{\"index\":0,\"delta\":" + delta + ",\"finish_reason\":null}]}"
                                )
                                |> ignore)
                            "finished choices cannot introduce more output"

                    let stream = make ()

                    stream.Receive """{"choices":[{"index":0,"delta":{"content":"done"},"finish_reason":"stop"}]}"""
                    |> ignore

                    stream.Receive
                        """{"choices":[],"usage":{"prompt_tokens":20,"completion_tokens":5,"prompt_tokens_details":{"cache_write_tokens":12}}}"""
                    |> ignore

                    Expect.equal
                        (stream.Finish().usage.cacheWriteTokens)
                        (Some 12L)
                        "empty-choice final usage remains valid"
                testCase "Chat preserves cache writes in complete responses and streaming observations"
                <| fun () ->
                    let config = configuration "openai-chat"
                    let input = request "chat"

                    let usage =
                        """{"prompt_tokens":20,"completion_tokens":5,"prompt_tokens_details":{"cached_tokens":4,"cache_write_tokens":12}}"""

                    let response =
                        ChatCodec.decode
                            limits
                            config
                            input
                            (json (
                                "{\"choices\":[{\"message\":{\"content\":\"done\"},\"finish_reason\":\"stop\"}],\"usage\":"
                                + usage
                                + "}"
                            ))

                    let observed = ResizeArray<ModelUsage>()
                    let stream = ChatCodec.Stream(limits, config, input, context ignore observed.Add)

                    stream.Receive """{"choices":[{"index":0,"delta":{"content":"done"},"finish_reason":"stop"}]}"""
                    |> ignore

                    stream.Receive("{\"choices\":[],\"usage\":" + usage + "}") |> ignore
                    Expect.equal response.usage.cacheWriteTokens (Some 12L) "complete usage includes writes"
                    Expect.equal (stream.Finish().usage) response.usage "stream and complete usage agree"
                    Expect.equal (List.ofSeq observed) [ response.usage ] "observer retains the same breakdown"
                testCaseTask "native OpenAI overload events are temporary refusals without HTTP status"
                <| fun () ->
                    task {
                        for error in
                            [ """{"code":"server_is_overloaded","message":"busy"}"""
                              """{"type":"service_unavailable_error","message":"busy"}""" ] do
                            let stream =
                                ResponsesCodec.Stream(
                                    limits,
                                    configuration "openai-responses",
                                    request "responses",
                                    context ignore ignore
                                )

                            let! outcome =
                                (ProviderErrors.captureOutcome
                                    limits
                                    CancellationToken.None
                                    (fun () -> ExecutionEvidence.Unknown)
                                    (fun () ->
                                        task {
                                            stream.Receive(
                                                "{\"type\":\"response.failed\",\"response\":{\"status\":\"failed\",\"error\":"
                                                + error
                                                + "}}"
                                            )
                                            |> ignore

                                            return stream.Finish()
                                        }))


                            match outcome with
                            | CallOutcome.Refused _ -> ()
                            | other -> failtestf "Expected refusal, got %A" other
                    }
                testCase "Chat accepts nullable tool calls in complete replies and stream deltas"
                <| fun () ->
                    let config = configuration "openai-chat"
                    let input = request "chat"

                    let complete =
                        ChatCodec.decode
                            limits
                            config
                            input
                            (json
                                """{"choices":[{"message":{"content":"ok","tool_calls":null},"finish_reason":"stop"}]}""")

                    let stream = ChatCodec.Stream(limits, config, input, context ignore ignore)

                    stream.Receive
                        """{"choices":[{"index":0,"delta":{"content":"ok","tool_calls":null},"finish_reason":"stop"}]}"""
                    |> ignore

                    stream.Receive "[DONE]" |> ignore
                    Expect.equal (stream.Finish().items) complete.items "null means no calls in either transport"
                    Expect.equal complete.items [ ModelItem.Text(body "ok") ] "text survives"
                testCase "Messages rejects a truncated placeholder but accepts complete empty arguments"
                <| fun () ->
                    let input =
                        (let requestFactsSource = request "messages"

                         { requestFactsSource with
                             facts =
                                 { requestFactsSource.facts with
                                     tools =
                                         [ ToolContracts.declaration
                                               "sum"
                                               "Empty tool"
                                               """{"type":"object","properties":{}}""" ] } })

                    for arguments, stop, expected in
                        [ "", "max_tokens", false
                          "{}", "max_tokens", true
                          "", "model_context_window_exceeded", false
                          "{}", "model_context_window_exceeded", true
                          "", "tool_use", true ] do
                        let stream =
                            MessagesCodec.Stream(limits, configuration "anthropic", input, context ignore ignore)

                        [ """{"type":"message_start","message":{"type":"message","content":[],"stop_reason":null}}"""
                          """{"type":"content_block_start","index":0,"content_block":{"type":"text","text":"progress"}}"""
                          """{"type":"content_block_stop","index":0}"""
                          """{"type":"content_block_start","index":1,"content_block":{"type":"tool_use","id":"empty","name":"sum","input":{}}}"""
                          JsonSerializer.Serialize
                              {| ``type`` = "content_block_delta"
                                 index = 1
                                 delta =
                                  {| ``type`` = "input_json_delta"
                                     partial_json = arguments |} |}
                          """{"type":"content_block_stop","index":1}"""
                          JsonSerializer.Serialize
                              {| ``type`` = "message_delta"
                                 delta = {| stop_reason = stop |} |}
                          """{"type":"message_stop"}""" ]
                        |> List.iter (stream.Receive >> ignore)

                        let admitted =
                            Admission.items limits input.tools (stream.Finish()) |> Transcript.response

                        Expect.contains
                            admitted
                            (TranscriptItem.AssistantText(body "progress"))
                            "valid sibling survives"

                        Expect.equal
                            (admitted
                             |> List.exists (function
                                 | TranscriptItem.ToolCall _ -> true
                                 | _ -> false))
                            expected
                            "only complete calls execute"
                testCase "Messages invalidates dependent signatures and starts a new thinking chain"
                <| fun () ->
                    let config = configuration "anthropic"

                    let append (input: TurnRequest) marker =
                        let result =
                            MessagesCodec.decode limits config input (json (messageJson.Replace("signed", marker)))

                        { next input result with
                            envelopes = input.envelopes @ Option.toList result.envelope }

                    let first = append (request "messages") "first-signature"
                    let second = append first "second-signature"

                    let invalidated =
                        { second with
                            envelopes =
                                second.envelopes
                                |> List.mapi (fun index envelope ->
                                    if index = 0 then
                                        { envelope with prefixDigest = "old" }
                                    else
                                        envelope) }

                    let wire = MessagesCodec.render config noMedia invalidated
                    Expect.isFalse (wire.Contains "first-signature") "changed prefix drops first signature"
                    Expect.isFalse (wire.Contains "second-signature") "dependent signature also drops"
                    let resumed = append invalidated "new-signature"
                    let wire = MessagesCodec.render config noMedia resumed
                    Expect.stringContains wire "new-signature" "new thinking binds to the corrected history"
                    Expect.isFalse (wire.Contains "second-signature") "old thinking stays excluded on later turns"
                testCase "Responses drops malformed continuity identities including already retained envelopes"
                <| fun () ->
                    for kind in [ "openai-responses"; "openai-chatgpt" ] do
                        let config = configuration kind
                        let input = request "responses"

                        let raw =
                            """{"id":"resp_ok","status":"completed","output":[{"id":42,"type":"message","role":"assistant","content":[{"type":"output_text","text":"usable"}]}]}"""

                        let result = ResponsesCodec.decode limits config input (json raw)

                        Expect.equal
                            result.items
                            [ ModelItem.Text(body "usable") ]
                            "semantic content survives invalid metadata"

                        Expect.isNone
                            (ResponsesCodec.continuation (json raw))
                            "invalid IDs cannot establish continuation"

                        let following = next input result
                        let wire = ResponsesCodec.render config noMedia following
                        Expect.stringContains wire "usable" "neutral text is replayable"
                        Expect.isFalse (wire.Contains "\"id\":42") "numeric ID is never resent"

                        Expect.isNone result.envelope "malformed metadata is not retained"

                        let valid =
                            ResponsesCodec.decode
                                limits
                                config
                                input
                                (json (raw.Replace("\"id\":42", "\"id\":\"msg_valid\"")))

                        let legacy =
                            { valid.envelope.Value with
                                content =
                                    exact
                                        """[{"offset":0,"length":1,"item":{"id":42,"type":"message","role":"assistant","content":[{"type":"output_text","text":"usable"}]}}]""" }

                        let wire =
                            ResponsesCodec.render
                                config
                                noMedia
                                { following with
                                    envelopes = [ legacy ] }

                        Expect.stringContains wire "usable" "persisted malformed envelope falls back to neutral text"
                        Expect.isFalse (wire.Contains "\"id\":42") "persisted numeric ID is excluded"
                testCaseTask "OpenAI strict eligibility enforces aggregate schema limits"
                <| fun () ->
                    task {
                        let parse text =
                            System.Text.Json.Nodes.JsonNode.Parse(text: string)

                        let wrap schema =
                            "{\"type\":\"object\",\"properties\":{\"x\":"
                            + schema
                            + "},\"required\":[\"x\"],\"additionalProperties\":false}"

                        let enum values =
                            "{\"type\":\"string\",\"enum\":"
                            + JsonSerializer.Serialize(values: string list)
                            + "}"

                        let check schema expected =
                            for dialect in [ ProviderDialect.Responses; ProviderDialect.Chat ] do
                                Expect.equal
                                    (ProviderJson.supportsStrict dialect (parse schema))
                                    expected
                                    "OpenAI limits apply to both dialects"

                        let awaited1 = check (wrap (enum [ for i in 1..1000 -> string i ])) true
                        awaited1
                        let oversizedEnum = wrap (enum [ for i in 1..1001 -> string i ])
                        let awaited2 = check oversizedEnum false
                        awaited2

                        Expect.isTrue
                            (ProviderJson.supportsStrict ProviderDialect.Messages (parse oversizedEnum))
                            "OpenAI limits do not constrain Messages"

                        for levels in [ 10; 11 ] do
                            let nested =
                                [ 1..levels ] |> List.fold (fun schema _ -> wrap schema) "{\"type\":\"string\"}"

                            let awaited3 = check nested (levels = 10)
                            awaited3

                        for count in [ 5000; 5001 ] do
                            let names = [ for i in 1..count -> "p" + string i ]

                            let fields =
                                names
                                |> List.map (fun name -> JsonSerializer.Serialize name + ":{\"type\":\"string\"}")
                                |> String.concat ","

                            let awaited4 =
                                check
                                    ("{\"type\":\"object\",\"properties\":{"
                                     + fields
                                     + "},\"required\":"
                                     + JsonSerializer.Serialize names
                                     + ",\"additionalProperties\":false}")
                                    (count = 5000)

                            awaited4

                        let awaited5 =
                            check (wrap (enum [ for i in 1..251 -> String.replicate 60 "x" + string i ])) false

                        awaited5

                        let awaited6 =
                            check (wrap (enum [ for i in 1..250 -> String.replicate 60 "x" + string i ])) true

                        awaited6

                        let awaited7 =
                            check
                                (wrap (
                                    "{\"type\":\"string\",\"const\":"
                                    + JsonSerializer.Serialize(String.replicate 120000 "x")
                                    + "}"
                                ))
                                false

                        awaited7
                    }
                testCaseTask "WebSocket status aliases classify transient provider errors consistently"
                <| fun () ->
                    task {
                        for field in [ "status"; "status_code" ] do
                            let raw =
                                "{\"type\":\"error\",\"" + field + "\":503,\"error\":{\"message\":\"busy\"}}"

                            let! outcome =
                                (ProviderErrors.captureOutcome
                                    limits
                                    CancellationToken.None
                                    (fun () -> ExecutionEvidence.Unknown)
                                    (fun () ->
                                        task {
                                            ProviderErrors.checkResponseError (json raw)
                                            return Unchecked.defaultof<TurnResponse>
                                        }))


                            match outcome with
                            | CallOutcome.Refused _ -> ()
                            | other -> failtestf "Expected transient refusal, got %A" other
                    }
                testCaseTask "response structure errors become Failed while null usage remains unknown"
                <| fun () ->
                    task {
                        let check decode kind dialect payload =
                            task {
                                return!
                                    (ProviderErrors.captureOutcome
                                        limits
                                        CancellationToken.None
                                        (fun () -> ExecutionEvidence.Unknown)
                                        (fun () ->
                                            task {
                                                return
                                                    decode limits (configuration kind) (request dialect) (json payload)
                                            }))

                            }

                        for kind, dialect, decode, malformed, valid in
                            [ "openai-chat",
                              "chat",
                              ChatCodec.decode,
                              [ "{}"
                                """{"choices":[{}]}"""
                                """{"choices":[{"message":42,"finish_reason":"stop"}]}""" ],
                              """{"choices":[{"message":{"content":"ok"},"finish_reason":"stop"}],"usage":null}"""
                              "anthropic",
                              "messages",
                              MessagesCodec.decode,
                              [ "{}"
                                """{"content":42,"stop_reason":"end_turn"}"""
                                """{"content":[],"stop_reason":"end_turn","usage":{"input_tokens":9223372036854775807,"cache_read_input_tokens":1}}""" ],
                              """{"content":[{"type":"text","text":"ok"}],"stop_reason":"end_turn","usage":null}"""
                              "openai-responses",
                              "responses",
                              ResponsesCodec.decode,
                              [ "{}"
                                """{"output":42,"status":"completed"}"""
                                """{"output":[],"status":"completed","usage":42}""" ],
                              """{"output":[{"type":"message","content":[{"type":"output_text","text":"ok"}]}],"status":"completed","usage":null}""" ] do
                            for payload in "[]" :: malformed do
                                let! awaited14 = check decode kind dialect payload

                                match awaited14 with
                                | CallOutcome.Failed _ -> ()
                                | outcome -> failtestf "%s accepted malformed structure: %A" kind outcome

                            let! awaited15 = check decode kind dialect valid
                            let response = awaited15 |> returned
                            Expect.equal response.usage ModelUsage.unknown "null usage stays unknown"
                            Expect.isNonEmpty response.items "valid content is preserved"
                    }
                testCaseTask "malformed stream objects and indexes become Failed"
                <| fun () ->
                    task {
                        let start =
                            """{"type":"message_start","message":{"content":[],"stop_reason":null}}"""

                        for kind, events in
                            [ "chat", [ """{"choices":[{"index":"0","delta":{}}]}""" ]
                              "chat", [ """{"choices":[{"index":2147483648,"delta":{}}]}""" ]
                              "chat", [ """{"choices":[{"index":0,"delta":42}]}""" ]
                              "messages", [ """{"type":"message_start","message":42}""" ]
                              "messages",
                              [ start; """{"type":"content_block_start","content_block":{"type":"text"}}""" ]
                              "messages", [ start; """{"type":"content_block_start","index":0,"content_block":null}""" ]
                              "messages", [ start; """{"type":"message_delta","delta":42}""" ]
                              "messages",
                              [ start
                                """{"type":"content_block_start","index":0,"content_block":{"type":"text","text":42}}"""
                                """{"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"x"}}""" ]
                              "responses",
                              [ """{"type":"response.output_item.done","output_index":2147483648,"item":{}}""" ]
                              "responses", [ """{"type":"response.completed","response":42}""" ] ] do
                            let receive =
                                match kind with
                                | "chat" ->
                                    ChatCodec
                                        .Stream(
                                            limits,
                                            configuration "openai-chat",
                                            request kind,
                                            context ignore ignore
                                        )
                                        .Receive
                                | "messages" ->
                                    MessagesCodec
                                        .Stream(limits, configuration "anthropic", request kind, context ignore ignore)
                                        .Receive
                                | _ ->
                                    ResponsesCodec
                                        .Stream(
                                            limits,
                                            configuration "openai-responses",
                                            request kind,
                                            context ignore ignore
                                        )
                                        .Receive

                            let! outcome =
                                (ProviderErrors.captureOutcome
                                    limits
                                    CancellationToken.None
                                    (fun () -> ExecutionEvidence.Unknown)
                                    (fun () ->
                                        task {
                                            events |> List.iter (fun event -> receive event |> ignore)

                                            return
                                                { items = []
                                                  envelope = None
                                                  visibleReasoning = None
                                                  stopReason = StopReason.Natural
                                                  usage = ModelUsage.unknown }
                                        }))


                            match outcome with
                            | CallOutcome.Failed _ -> ()
                            | other -> failtestf "%s accepted malformed events: %A" kind other
                    }
                testCase "configured provider kinds preserve names, dialects, defaults, and credentials"
                <| fun () ->
                    for name, expectedKind, dialect, endpoint, apiKey in
                        [ "stub", ProviderKind.Stub, "stub", "https://api.openai.com/v1", false
                          "openai-responses", ProviderKind.Responses, "responses", "https://api.openai.com/v1", true
                          "openai-chat", ProviderKind.Chat, "chat", "https://api.openai.com/v1", true
                          "deepseek-chat", ProviderKind.DeepSeekChat, "chat", "https://api.deepseek.com", true
                          "deepseek-responses",
                          ProviderKind.DeepSeekResponses,
                          "responses",
                          "https://api.deepseek.com",
                          true
                          "anthropic", ProviderKind.Anthropic, "messages", "https://api.anthropic.com/v1", true
                          "openai-chatgpt", ProviderKind.ChatGpt, "responses", "https://api.openai.com/v1", false ] do
                        let source =
                            if apiKey then
                                JsonSerializer.Serialize
                                    {| model =
                                        {| kind = name
                                           model = "fixture-model"
                                           key_env = "GALATEA_PROVIDER_TEST_KEY" |} |}
                            else
                                JsonSerializer.Serialize
                                    {| model =
                                        {| kind = name
                                           model = "fixture-model" |} |}

                        let configured = (Config.parse source |> ok).model
                        Expect.equal configured.kind expectedKind (name + " selects its provider")

                        Expect.equal (ProviderKind.name configured.kind) name (name + " uses its canonical JSON name")

                        Expect.equal (ProviderJson.dialect configured) dialect (name + " selects its native dialect")
                        Expect.equal configured.baseUrl endpoint (name + " keeps its default endpoint")

                        Expect.equal
                            configured.keyEnvironment
                            (if apiKey then Some "GALATEA_PROVIDER_TEST_KEY" else None)
                            (name + " preserves the API credential source")

                        Expect.equal
                            configured.authFile
                            (if name = "openai-chatgpt" then
                                 Some(ChatGptCredentials.defaultAuthPath ())
                             else
                                 None)
                            (name + " preserves the ChatGPT credential source")

                        let chat = name = "openai-chat"
                        let reasoning = name <> "stub" && not chat

                        Expect.equal configured.capabilities.parallelTools (not chat) (name + " parallel tools")

                        Expect.equal
                            configured.capabilities.strictSchema
                            (not chat && not (ProviderKind.isDeepSeek expectedKind))
                            (name + " strict schema")

                        Expect.equal
                            configured.capabilities.reasoningReplay
                            (if reasoning then
                                 ReasoningReplay.SameModel
                             else
                                 ReasoningReplay.None)
                            (name + " reasoning replay")

                        Expect.equal
                            configured.capabilities.reasoningSummary
                            (match expectedKind with
                             | ProviderKind.Anthropic -> ReasoningSummary.Summarized
                             | ProviderKind.DeepSeekChat -> ReasoningSummary.ChatField "reasoning_content"
                             | ProviderKind.Responses
                             | ProviderKind.ChatGpt -> ReasoningSummary.Auto
                             | _ -> ReasoningSummary.Disabled)
                            (name + " reasoning summary")

                testCase "unknown provider names and incompatible credential bindings are rejected"
                <| fun () ->
                    for name in [ "unknown"; "OPENAI-RESPONSES"; "openai-chatgpt-lite"; "" ] do
                        let source =
                            JsonSerializer.Serialize
                                {| model =
                                    {| kind = name
                                       model = "fixture-model"
                                       key_env = "GALATEA_PROVIDER_TEST_KEY" |} |}

                        Expect.isError (Config.parse source) (name + " cannot fall back to stub or Responses")

                    for name in [ "openai-responses"; "openai-chat"; "anthropic" ] do
                        let source =
                            JsonSerializer.Serialize
                                {| model =
                                    {| kind = name
                                       model = "fixture-model" |} |}

                        Expect.isError (Config.parse source) (name + " requires an API credential source")

                    for source in
                        [ """{"model":{"kind":"stub","key_env":"UNUSED"}}"""
                          """{"model":{"kind":"openai-chatgpt","model":"fixture","key_env":"UNUSED"}}"""
                          """{"model":{"kind":"openai-responses","model":"fixture","key_env":"UNUSED","auth_file":"/tmp/auth.json"}}"""
                          """{"model":{"kind":"openai-chat","model":"fixture","key_env":"UNUSED","auth_file":"/tmp/auth.json"}}"""
                          """{"model":{"kind":"anthropic","model":"fixture","key_env":"UNUSED","auth_file":"/tmp/auth.json"}}""" ] do
                        Expect.isError (Config.parse source) "credential binding belongs to the selected kind"

                testCase "completed responses retain displayable reasoning without exposing replay data"
                <| fun () ->
                    let responses =
                        """{"status":"completed","output":[{"type":"reasoning","encrypted_content":"opaque-secret","summary":[{"type":"summary_text","text":"first"},{"type":"summary_text","text":"second"}]}]}"""

                    let messages =
                        """{"content":[{"type":"thinking","thinking":"first","signature":"opaque-secret"},{"type":"redacted_thinking","data":"redacted-secret"},{"type":"thinking","thinking":"second","signature":"signature-secret"}],"stop_reason":"end_turn"}"""

                    let chat =
                        """{"choices":[{"message":{"content":"answer","reasoning_content":"opaque-secret","display_reasoning":"firstsecond"},"finish_reason":"stop"}]}"""

                    for kind, dialect, raw, decode in
                        [ "openai-responses", "responses", responses, ResponsesCodec.decode
                          "anthropic", "messages", messages, MessagesCodec.decode
                          "openai-chat", "chat", chat, ChatCodec.decode ] do
                        let config = configuration kind

                        let config =
                            { config with
                                capabilities =
                                    { config.capabilities with
                                        reasoningField = Some "reasoning_content"
                                        reasoningSummary = ReasoningSummary.ChatField "display_reasoning" } }

                        let response = decode limits config (request dialect) (json raw)
                        Expect.equal response.visibleReasoning (Some "firstsecond") (kind + " visible summary")
                        Expect.isSome response.envelope (kind + " replay data remains separate")

                    let config = configuration "openai-chat"
                    let response = ChatCodec.decode limits config (request "chat") (json chat)
                    Expect.isNone response.visibleReasoning "an undeclared Chat reasoning field is not display text"
                testCase "malformed reasoning metadata preserves valid text and tool siblings"
                <| fun () ->
                    let responses =
                        """{"status":"completed","output":[{"type":"message","content":[{"type":"output_text","text":"progress"}]},{"type":7},{"type":"reasoning","summary":{}},{"type":"reasoning","summary":[{"type":"summary_text","text":7}]},{"type":"reasoning","summary":[{"type":"summary_text","text":"shown"}]},{"type":"function_call","call_id":"good","name":"sum","arguments":"{}","status":"completed"}]}"""

                    let messages =
                        """{"content":[{"type":"text","text":"progress"},{"type":7},{"type":"thinking","thinking":{}},{"type":"thinking","thinking":"shown","signature":"opaque"},{"type":"tool_use","id":"good","name":"sum","input":{}}],"stop_reason":"tool_use"}"""

                    let chat =
                        """{"choices":[{"message":{"content":"progress","reasoning_content":7,"tool_calls":[{"id":"good","type":"function","function":{"name":"sum","arguments":"{}"}}]},"finish_reason":"tool_calls"}]}"""

                    for kind, dialect, raw, decode, diagnostics, summary in
                        [ "openai-responses", "responses", responses, ResponsesCodec.decode, 3, Some "shown"
                          "anthropic", "messages", messages, MessagesCodec.decode, 2, Some "shown"
                          "openai-chat", "chat", chat, ChatCodec.decode, 1, None ] do
                        let config = configuration kind

                        let config =
                            { config with
                                capabilities =
                                    { config.capabilities with
                                        reasoningField = Some "reasoning_content"
                                        reasoningSummary = ReasoningSummary.ChatField "reasoning_content" } }

                        let response = decode limits config (request dialect) (json raw)
                        let admitted = Admission.items limits [ declaration ] response

                        let calls =
                            admitted
                            |> List.choose (function
                                | ItemAdmission.Tool(_, call) -> Some call.providerCallId
                                | _ -> None)

                        Expect.equal calls [ "good" ] (kind + " valid tool survives malformed metadata")

                        let replies =
                            admitted
                            |> List.choose (function
                                | ItemAdmission.Reply(_, content) -> Some(Content.preview content)
                                | _ -> None)

                        Expect.equal replies [ "progress" ] (kind + " valid text survives malformed metadata")

                        Expect.equal
                            (admitted
                             |> List.filter (function
                                 | ItemAdmission.Diagnostic _ -> true
                                 | _ -> false)
                             |> List.length)
                            diagnostics
                            (kind + " malformed metadata has isolated diagnostics")

                        Expect.equal response.visibleReasoning summary (kind + " only valid summaries are displayable")
                        Expect.isNone response.envelope (kind + " invalid native positions are not replayed")

                    let config = configuration "openai-chat"

                    let config =
                        { config with
                            capabilities =
                                { config.capabilities with
                                    reasoningSummary = ReasoningSummary.ChatField "reasoning_content" } }

                    let response = ChatCodec.decode limits config (request "chat") (json chat)
                    Expect.equal response.items.Length 3 "a display-only Chat field also isolates malformed metadata"
                testCase "streamed summaries match completed summaries and are not emitted twice"
                <| fun () ->
                    let deltas = ResizeArray<TextDelta>()

                    let responseStream =
                        ResponsesCodec.Stream(
                            limits,
                            configuration "openai-responses",
                            request "responses",
                            context deltas.Add ignore
                        )

                    responseStream.Receive """{"type":"response.reasoning_summary_text.delta","delta":"draft"}"""
                    |> ignore

                    responseStream.Receive
                        """{"type":"response.output_item.done","output_index":0,"item":{"type":"reasoning","summary":[{"type":"summary_text","text":"final"}],"encrypted_content":"secret"}}"""
                    |> ignore

                    responseStream.Receive """{"type":"response.completed","response":{"status":"completed"}}"""
                    |> ignore

                    Expect.equal (responseStream.Finish()).visibleReasoning (Some "final") "completed summary wins"

                    Expect.equal
                        (deltas |> Seq.map _.text |> Seq.toList)
                        [ "draft" ]
                        "completion does not repeat deltas"

                    let responseStream =
                        ResponsesCodec.Stream(
                            limits,
                            configuration "openai-responses",
                            request "responses",
                            context ignore ignore
                        )

                    responseStream.Receive """{"type":"response.reasoning_summary_text.delta","delta":"delta-only"}"""
                    |> ignore

                    responseStream.Receive """{"type":"response.completed","response":{"status":"completed"}}"""
                    |> ignore

                    Expect.equal
                        (responseStream.Finish()).visibleReasoning
                        (Some "delta-only")
                        "missing terminal summary uses deltas"

                    let messageStream =
                        MessagesCodec.Stream(
                            limits,
                            configuration "anthropic",
                            request "messages",
                            context ignore ignore
                        )

                    [ """{"type":"message_start","message":{"content":[],"stop_reason":null}}"""
                      """{"type":"content_block_start","index":0,"content_block":{"type":"thinking","thinking":"first","signature":""}}"""
                      """{"type":"content_block_delta","index":0,"delta":{"type":"thinking_delta","thinking":"second"}}"""
                      """{"type":"content_block_delta","index":0,"delta":{"type":"signature_delta","signature":"secret"}}"""
                      """{"type":"content_block_stop","index":0}"""
                      """{"type":"message_delta","delta":{"stop_reason":"end_turn"}}"""
                      """{"type":"message_stop"}""" ]
                    |> List.iter (fun raw -> messageStream.Receive raw |> ignore)

                    Expect.equal
                        (messageStream.Finish()).visibleReasoning
                        (Some "firstsecond")
                        "Messages assembles visible thinking"

                    let config = configuration "openai-chat"

                    let config =
                        { config with
                            capabilities =
                                { config.capabilities with
                                    reasoningSummary = ReasoningSummary.ChatField "display_reasoning" } }

                    let chatStream =
                        ChatCodec.Stream(limits, config, request "chat", context ignore ignore)

                    chatStream.Receive
                        """{"choices":[{"index":0,"delta":{"display_reasoning":"first"},"finish_reason":null}]}"""
                    |> ignore

                    chatStream.Receive
                        """{"choices":[{"index":0,"delta":{"display_reasoning":"second"},"finish_reason":"stop"}]}"""
                    |> ignore

                    Expect.equal
                        (chatStream.Finish()).visibleReasoning
                        (Some "firstsecond")
                        "Chat display does not require replay"
                testCase "HTTP and native errors share structured classification"
                <| fun () ->
                    for status, code, errorType, expected in
                        [ 429, "insufficient_quota", "insufficient_quota", ProviderErrorKind.Quota
                          429, "rate_limit_exceeded", "rate_limit_error", ProviderErrorKind.RateLimit
                          400, "context_length_exceeded", "invalid_request_error", ProviderErrorKind.ContextLimit
                          413, "", "request_too_large", ProviderErrorKind.RequestTooLarge
                          401, "", "authentication_error", ProviderErrorKind.Authentication
                          403, "", "permission_error", ProviderErrorKind.Permission
                          503, "server_error", "overloaded_error", ProviderErrorKind.Unavailable
                          400, "invalid_grant", "", ProviderErrorKind.Authentication
                          400, "invalid_scope", "", ProviderErrorKind.InvalidRequest ] do
                        let raw =
                            JsonSerializer.Serialize
                                {| status = status
                                   request_id = "req_matrix"
                                   error =
                                    {| code = code
                                       ``type`` = errorType
                                       param = "model"
                                       message = "rejected" |} |}

                        use response = new Net.Http.HttpResponseMessage(enum<HttpStatusCode> status)

                        let httpError =
                            match ProviderErrors.statusFailure response raw with
                            | ProviderErrors.Failure(error, _, _) -> error
                            | other -> failtestf "Unexpected HTTP error: %A" other

                        let nativeError =
                            try
                                ProviderErrors.checkResponseError (json raw)
                                failtest "Expected native failure"
                            with ProviderErrors.Failure(error, _, _) ->
                                error

                        Expect.equal httpError nativeError "all protocols retain the same facts"
                        Expect.equal httpError.kind expected "native codes refine HTTP status"
                        Expect.equal httpError.requestId (Some "req_matrix") "structured request identity"
                        Expect.equal httpError.parameter (Some "model") "structured parameter"
                        Expect.isNone httpError.retryAfter "no invented delay"
                testCaseTask "native errors retain refusal categories without resending streams"
                <| fun () ->
                    task {
                        let mutable recoveries = 0

                        let outcome raw =
                            task {
                                return!
                                    (ProviderErrors.captureOutcome
                                        limits
                                        CancellationToken.None
                                        (fun () -> ExecutionEvidence.Unknown)
                                        (fun () ->
                                            ProviderHttp.withAuthorizationRecovery
                                                (fun _ ->
                                                    Task.FromResult
                                                        { headers = []
                                                          onUnauthorized =
                                                            Some(fun _ _ ->
                                                                recoveries <- recoveries + 1
                                                                Task.FromResult true) })
                                                (fun _ ->
                                                    ProviderErrors.checkResponseError (json raw)

                                                    Task.FromResult
                                                        { items = []
                                                          envelope = None
                                                          visibleReasoning = None
                                                          stopReason = StopReason.Natural
                                                          usage = ModelUsage.unknown })
                                                CancellationToken.None))

                            }

                        for raw in
                            [ """{"type":"error","error":{"type":"overloaded_error","message":"Overloaded"}}"""
                              """{"type":"error","error":{"type":"rate_limit_error","message":"Rate limited"}}"""
                              """{"type":"error","error":{"type":"api_error","message":"Internal failure"}}"""
                              """{"type":"error","error":{"type":"timeout_error","message":"Timed out"}}"""
                              """{"type":"response.failed","response":{"error":{"code":"rate_limit_exceeded","message":"Rate limited"}}}"""
                              """{"type":"response.failed","response":{"error":{"code":"subscription_sharing_usage_unavailable","message":"Unavailable"}}}"""
                              """{"type":"response.failed","response":{"error":{"code":"subscription_sharing_user_unavailable","message":"Unavailable"}}}"""
                              """{"type":"error","status":503,"error":{"message":"Unavailable"}}""" ] do
                            let! awaited18 = outcome raw

                            match awaited18 with
                            | CallOutcome.Refused problem ->
                                Expect.contains
                                    [ ProviderErrorKind.RateLimit; ProviderErrorKind.Unavailable ]
                                    (providerError problem).kind
                                    "temporary failures remain typed"

                                Expect.isNone (providerError problem).retryAfter "missing provider delay stays unknown"
                            | other -> failtestf "Expected refusal, got %A" other

                        for raw in
                            [ """{"type":"error","error":{"type":"request_too_large","message":"Too large"}}"""
                              """{"type":"error","status":413,"error":{"message":"Too large"}}""" ] do
                            let! awaited19 = outcome raw

                            match awaited19 with
                            | CallOutcome.Refused problem ->
                                Expect.equal
                                    (providerError problem).kind
                                    ProviderErrorKind.RequestTooLarge
                                    "size rejection remains typed"
                            | other -> failtestf "Expected size refusal, got %A" other

                        for raw in
                            [ """{"type":"error","error":{"type":"invalid_request_error","message":"invalid"}}"""
                              """{"type":"error","error":{"type":"authentication_error","message":"invalid"}}"""
                              """{"type":"error","error":{"type":"permission_error","message":"denied"}}"""
                              """{"type":"error","status":401,"error":{"message":"invalid"}}"""
                              """{"type":"error","error":{"code":"subscription_sharing_usage_limit_exceeded","message":"limit"}}"""
                              """{"type":"error","error":{"code":"subscription_sharing_unsupported_capability","message":"unsupported"}}""" ] do
                            let! awaited20 = outcome raw

                            match awaited20 with
                            | CallOutcome.Refused problem ->
                                Expect.notEqual
                                    (providerError problem).kind
                                    ProviderErrorKind.RequestTooLarge
                                    "ordinary refusal"

                                Expect.isFalse
                                    ((Content.preview problem.detail).Contains "Suggested retry delay")
                                    "permanent rejections do not suggest a transient retry"
                            | other -> failtestf "Expected explicit refusal, got %A" other

                        Expect.equal recoveries 0 "an error after streaming starts cannot resend generated work"

                        for raw in
                            [ """{"type":"error","error":{"message":42}}"""
                              """{"type":"error","error":{}}""" ] do
                            let! awaited21 = outcome raw

                            match awaited21 with
                            | CallOutcome.Failed _ -> ()
                            | other -> failtestf "Malformed error remains a response failure: %A" other
                    }
                testCaseTask "subscription HTTP errors distinguish usage limits from temporary unavailability"
                <| fun () ->
                    task {
                        for status, code, temporary in
                            [ 429, "subscription_sharing_usage_limit_exceeded", false
                              403, "subscription_sharing_user_not_eligible", false
                              503, "subscription_sharing_usage_unavailable", true
                              503, "subscription_sharing_user_unavailable", true
                              429, "rate_limit_exceeded", true ] do
                            use response = new Net.Http.HttpResponseMessage(enum<HttpStatusCode> status)

                            response.Headers.RetryAfter <-
                                Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds 2.0)

                            let payload =
                                JsonSerializer.Serialize {| error = {| code = code; message = "rejected" |} |}

                            let! outcome =
                                (ProviderErrors.captureOutcome
                                    limits
                                    CancellationToken.None
                                    (fun () -> ExecutionEvidence.Unknown)
                                    (fun () ->
                                        Task.FromException<TurnResponse>(ProviderErrors.statusFailure response payload)))


                            match outcome with
                            | CallOutcome.Refused problem ->
                                let detail = Content.preview problem.detail
                                Expect.stringContains detail code "native code remains visible"

                                Expect.equal
                                    (detail.Contains "Suggested retry delay: 2 seconds.")
                                    temporary
                                    "only temporary failures carry the retry hint"

                                if code = "subscription_sharing_usage_limit_exceeded" then
                                    Expect.stringContains
                                        detail
                                        "https://chatgpt.com/settings/usage"
                                        "usage recovery link"
                            | other -> failtestf "Expected subscription refusal, got %A" other
                    }
                testCase "Responses cache keys fit the API limit and remain stable within a session"
                <| fun () ->
                    for kind in [ "openai-responses"; "openai-chatgpt" ] do
                        let cacheKey (input: TurnRequest) =
                            use payload =
                                JsonDocument.Parse(ResponsesCodec.render (configuration kind) noMedia input)

                            payload.RootElement.GetProperty("prompt_cache_key").GetString()
                            |> Option.ofObj
                            |> Option.get

                        let initial = request kind
                        let key = cacheKey initial

                        Expect.isTrue
                            ((SessionId.toText initial.session).Length > 64)
                            "fixture reproduces real Session IDs"

                        Expect.isTrue (key.Length > 0 && key.Length <= 64) "provider key length limit"

                        let following =
                            { initial with
                                conversation = initial.conversation @ [ TranscriptItem.AssistantText(body "reply") ] }

                        Expect.equal (cacheKey following) key "conversation changes preserve session affinity"

                        Expect.notEqual
                            (cacheKey
                                { initial with
                                    facts =
                                        { initial.facts with
                                            session = SessionId.derive [ "another-session" ] |> ok } })
                            key
                            "sessions have distinct keys"
                testCase "all dialects send retained image bytes and preserve tool result ordering"
                <| fun _ ->
                    let bytes =
                        Convert.FromBase64String
                            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAIAAACQd1PeAAAADElEQVR4nGP4z8AAAAMBAQDJ/pLvAAAAAElFTkSuQmCC"

                    let digest = ContentDigest.compute bytes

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
                            conversation = [ TranscriptItem.Input(source, content) ] }

                    let responses =
                        ResponsesCodec.render (configuration "openai-responses") resolve (input "responses")
                        |> json

                    let image = responses.GetProperty("input").[1].GetProperty("content").[3]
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
                        [ "developer"; "assistant"; "tool"; "tool"; "user" ]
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
                        let renderText cfg (req: TurnRequest) = render cfg noMedia req
                        let original = renderText config following
                        Expect.stringContains original marker (kind + " retains native continuity")

                        Expect.equal
                            (renderText config following)
                            original
                            "identical requests serialize deterministically"

                        for modified in
                            [ { following with
                                  facts =
                                      { following.facts with
                                          prefixDigest = "changed" } }
                              { following with envelopes = [] }
                              { following with
                                  envelopes =
                                      following.envelopes
                                      |> List.map (fun envelope -> { envelope with dialect = "foreign" }) } ] do
                            let rendered = renderText config modified

                            Expect.equal
                                (rendered.Contains(marker, StringComparison.Ordinal))
                                (kind = "openai-responses" && modified.prefixDigest <> following.prefixDigest)
                                (kind + " keeps only required tool thinking across a prefix change")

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

                        Expect.equal
                            ((renderText never following).Contains(marker, StringComparison.Ordinal))
                            (kind <> "openai-chat")
                            "none disables optional replay while preserving current tool thinking"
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
                        ToolContracts.declaration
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
                                (let requestFactsSource = request dialect

                                 { requestFactsSource with
                                     facts =
                                         { requestFactsSource.facts with
                                             tools = [ strictTool ] } })

                            let rendered = render config noMedia req |> json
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
                                    (rendered.GetProperty("parallel_tool_calls").GetBoolean())
                                    enabled
                                    "Chat declares parallel tool use explicitly"
                testCase "Messages thinking generation is independent of reasoning replay"
                <| fun () ->
                    let defaultConfig = configuration "anthropic"

                    let render config =
                        MessagesCodec.render config noMedia (request "messages") |> json

                    Expect.isFalse
                        ((render defaultConfig).TryGetProperty "thinking" |> fst)
                        "default requests leave model thinking policy unchanged"

                    for replay in [ ReasoningReplay.None; ReasoningReplay.SameModel ] do
                        let config =
                            { defaultConfig with
                                capabilities =
                                    { defaultConfig.capabilities with
                                        adaptiveThinking = true
                                        reasoningReplay = replay } }

                        let wire = render config

                        Expect.equal
                            (wire.GetProperty("thinking").GetProperty("type").GetString())
                            "adaptive"
                            "explicit capability selects generation"

                        Expect.equal
                            (wire.GetProperty("thinking").GetProperty("display").GetString())
                            "summarized"
                            "display selection is independent of replay"

                    let configured =
                        Config.parse
                            """{"model":{"kind":"anthropic","model":"fixture","key_env":"UNUSED","capabilities":{"adaptive_thinking":true}}}"""
                        |> ok

                    Expect.isTrue configured.model.capabilities.adaptiveThinking "explicit model capability is accepted"

                    let noTools =
                        MessagesCodec.render
                            { defaultConfig with
                                capabilities =
                                    { defaultConfig.capabilities with
                                        parallelTools = false } }
                            noMedia
                            (let requestFactsSource = request "messages"

                             { requestFactsSource with
                                 facts =
                                     { requestFactsSource.facts with
                                         tools = [] } })
                        |> json

                    Expect.isFalse (noTools.TryGetProperty "tools" |> fst) "empty publication is omitted"
                    Expect.isFalse (noTools.TryGetProperty "tool_choice" |> fst) "compaction has no tool choice"
                testCase "Messages rejects unsupported server-tool continuation instead of repairing a token limit"
                <| fun () ->
                    let config = configuration "anthropic"

                    let raw =
                        """{"type":"message","content":[{"type":"text","text":"Working"}],"stop_reason":"pause_turn"}"""

                    Expect.throws
                        (fun () -> MessagesCodec.decode limits config (request "messages") (json raw) |> ignore)
                        "server loops need their own native continuation contract"
                testCase "Chat uses developer instructions and completion token limits"
                <| fun () ->
                    let config = configuration "openai-chat"

                    let render tools =
                        ChatCodec.render
                            config
                            noMedia
                            (let requestFactsSource = request "chat"

                             { requestFactsSource with
                                 facts =
                                     { requestFactsSource.facts with
                                         tools = tools } })
                        |> json

                    let wire = render [ declaration ]

                    Expect.equal
                        (wire.GetProperty("max_completion_tokens").GetInt64())
                        config.maxOutputTokens
                        "output budget reaches provider"

                    Expect.isFalse (wire.TryGetProperty "max_tokens" |> fst) "one token limit field"

                    Expect.equal
                        (wire.GetProperty("messages").[0].GetProperty("role").GetString())
                        "developer"
                        "instruction role"

                    Expect.isFalse (wire.GetProperty("parallel_tool_calls").GetBoolean()) "configured tool concurrency"

                    let empty = render []
                    Expect.isFalse (empty.TryGetProperty "tools" |> fst) "omit empty catalog"
                    Expect.isFalse (empty.TryGetProperty "parallel_tool_calls" |> fst) "omit irrelevant tool settings"
                testCase "unsupported provider capabilities fail configuration"
                <| fun () ->
                    for kind, setting in
                        [ "openai-chat", "websockets"
                          "anthropic", "websockets"
                          "openai-responses", "legacy_chat"
                          "openai-chat", "legacy_chat"
                          "openai-responses", "adaptive_thinking" ] do
                        let source =
                            sprintf
                                """{"model":{"kind":"%s","model":"fixture","key_env":"UNUSED","capabilities":{"%s":false}}}"""
                                kind
                                setting

                        Expect.isError (Config.parse source) "unsupported settings fail at configuration boundary"

                    for kind in [ "openai-responses"; "openai-chatgpt" ] do
                        Expect.equal
                            (ProviderKind.defaultCapabilities (ProviderKind.tryParse kind |> ok)).websockets
                            (kind = "openai-responses")
                            "subscription defaults to HTTP; API Responses uses sockets"
                testCaseTask "a changed model binding is refused before credential lookup or network access"
                <| fun () ->
                    task {
                        let config = configuration "openai-responses"
                        let model = ProviderFixture.create limits noMedia config
                        let original = request "responses"

                        for binding in
                            [ { original.binding with
                                  model = "different-model" }
                              { original.binding with
                                  dialect = "messages" } ] do
                            let! awaited23 =
                                (model.turn
                                    (context ignore ignore)
                                    { original with
                                        facts =
                                            { original.facts with
                                                binding = binding } }
                                    CancellationToken.None)

                            match awaited23 with
                            | CallOutcome.Refused problem ->
                                Expect.stringContains
                                    (Content.preview (problem.detail))
                                    "binding"
                                    "mismatch is explicit"
                            | outcome -> failtestf "Unexpected outcome %A" outcome
                    }
                testCase "Responses preserves native tool pairs and encrypted reasoning"
                <| fun () ->
                    let configuration = configuration "openai-responses"
                    let request = request "responses"

                    let response =
                        ResponsesCodec.decode limits configuration request (json responseJson)

                    Expect.equal response.usage.inputTokens (Some 20L) "total prompt usage is retained"
                    Expect.equal response.usage.cacheReadTokens (Some 10L) "cache use is explicit"

                    let rendered =
                        ResponsesCodec.render configuration noMedia (next request response) |> json

                    let input = rendered.GetProperty("input").EnumerateArray() |> Seq.toArray

                    Expect.equal
                        (input[2].GetProperty("encrypted_content").GetString())
                        "cipher"
                        "reasoning is replayed intact"

                    Expect.equal
                        (input[4].GetProperty("call_id").GetString())
                        "native-call"
                        "original native tool identity is replayed"

                    Expect.equal (input[5].GetProperty("call_id").GetString()) "native-call" "result is paired"

                    Expect.stringContains
                        (input[6].GetProperty("content").GetString() |> nonNull)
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
                testCase "Responses replays complete native messages and accounts for cache writes"
                <| fun () ->
                    let raw =
                        """{"status":"completed","output":[{"type":"reasoning","id":"rs_a","encrypted_content":"opaque","summary":[]},{"type":"message","id":"msg_a","role":"assistant","phase":"commentary","status":"completed","content":[{"type":"output_text","text":"Checking ","annotations":[]},{"type":"output_text","text":"the file.","annotations":[]}]},{"type":"function_call","id":"fc_a","call_id":"native-call","name":"sum","arguments":"{\"value\":42}","status":"completed"},{"type":"message","id":"msg_b","role":"assistant","phase":"final_answer","status":"completed","content":[{"type":"refusal","refusal":"Cannot continue."}]}],"usage":{"input_tokens":1200,"output_tokens":10,"input_tokens_details":{"cached_tokens":1000,"cache_write_tokens":200}}}"""

                    for kind in [ "openai-responses"; "openai-chatgpt" ] do
                        let config = configuration kind
                        let first = request "responses"
                        let decoded = ResponsesCodec.decode limits config first (json raw)
                        let following = next first decoded
                        let original = (json raw).GetProperty("output").EnumerateArray() |> Seq.toList

                        let replay cfg (req: TurnRequest) =
                            let wire = ResponsesCodec.render cfg noMedia req |> json

                            wire.GetProperty("input").EnumerateArray()
                            |> Seq.filter (fun item ->
                                match item.TryGetProperty "id" with
                                | true, id ->
                                    [ "rs_a"; "msg_a"; "fc_a"; "msg_b" ]
                                    |> List.contains (id.GetString() |> nonNull)
                                | _ -> false)
                            |> Seq.toList

                        let normalized (item: JsonElement) =
                            System.Text.Json.Nodes.JsonNode.Parse(item.GetRawText())
                            |> nonNull
                            |> _.ToJsonString()

                        Expect.equal decoded.usage.cacheWriteTokens (Some 200L) "cache-write usage survives decoding"

                        Expect.equal
                            (replay config following |> List.map normalized)
                            (original |> List.map normalized)
                            "one original message per span; phase, parts, refusals and IDs round-trip"

                        for cfg, req in
                            [ config,
                              { following with
                                  facts =
                                      { following.facts with
                                          prefixDigest = "changed-prefix" } }
                              { config with
                                  capabilities =
                                      { config.capabilities with
                                          reasoningReplay = ReasoningReplay.None } },
                              following
                              config,
                              { following with
                                  conversation =
                                      TranscriptItem.Input(source, body "Earlier work summarized.")
                                      :: List.tail following.conversation
                                  envelopes =
                                      following.envelopes
                                      |> List.map (fun envelope ->
                                          { envelope with
                                              predecessorsRemoved = true }) } ] do
                            Expect.equal
                                (replay cfg req |> List.map normalized)
                                (original |> List.map normalized)
                                "current tool exchanges retain reasoning and each native message and call once"
                testCase "Responses retains admitted work when native continuity exceeds its limit"
                <| fun () ->
                    let config =
                        { configuration "openai-responses" with
                            maxEnvelopeBytes = 128 }

                    let first = request "responses"
                    let response = ResponsesCodec.decode limits config first (json responseJson)
                    Expect.isNone response.envelope "oversized continuity is not stored"
                    Expect.equal response.usage.inputTokens (Some 20L) "usage remains accounted"

                    match Admission.items limits first.tools response with
                    | [ ItemAdmission.Reply(_, text); ItemAdmission.Tool(_, call); ItemAdmission.Diagnostic detail ] ->
                        Expect.equal (Content.preview text) "Checking" "valid text is retained"
                        Expect.equal call.providerCallId "native-call" "valid tool remains admitted"
                        Expect.stringContains detail "retained envelope limit" "omission is reported explicitly"
                    | other -> failtestf "Unexpected admissions %A" other
                testCase "ChatGPT subscriptions use namespaced tools with stable developer input items"
                <| fun () ->
                    let config = configuration "openai-chatgpt"

                    let config =
                        { config with
                            capabilities =
                                { config.capabilities with
                                    parallelTools = true } }

                    let first = request "responses"

                    let render (req: TurnRequest) =
                        ResponsesCodec.render config noMedia req |> json

                    let wire = render first

                    let input = wire.GetProperty("input")
                    Expect.isFalse (wire.TryGetProperty "instructions" |> fst) "instructions exist only in input"
                    Expect.isFalse (wire.TryGetProperty "tools" |> fst) "no duplicate top-level tools"

                    Expect.equal
                        (input.[0].GetProperty("type").GetString())
                        "additional_tools"
                        "tools are a developer item"

                    Expect.equal (input.[0].GetProperty("role").GetString()) "developer" "tool declaration authority"
                    let declarations = input.[0].GetProperty("tools")
                    Expect.equal (declarations.GetArrayLength()) 1 "one default namespace"

                    Expect.equal
                        (declarations.[0].GetProperty("type").GetString())
                        "namespace"
                        "subscription tool namespace"

                    Expect.equal (declarations.[0].GetProperty("name").GetString()) "functions" "default namespace"
                    Expect.equal (declarations.[0].GetProperty("tools").GetArrayLength()) 1 "exact offered declarations"

                    Expect.equal
                        (input.[1].GetProperty("content").[0].GetProperty("text").GetString())
                        "instructions"
                        "developer instructions"

                    Expect.isTrue
                        (wire.GetProperty("parallel_tool_calls").GetBoolean())
                        "subscription respects the tool capability"

                    let following =
                        render
                            { first with
                                conversation = first.conversation @ [ TranscriptItem.Input(source, body "continue") ] }

                    for index in [ 0; 1 ] do
                        Expect.equal
                            (following.GetProperty("input").[index].GetRawText())
                            (input.[index].GetRawText())
                            "stable prefix identity"

                    let withoutTools =
                        render
                            { first with
                                facts = { first.facts with tools = [] } }

                    Expect.equal
                        (withoutTools.GetProperty("input").[0].GetProperty("type").GetString())
                        "message"
                        "no empty tool declaration"

                    let emptyPrefix =
                        render
                            { first with
                                facts =
                                    { first.facts with
                                        tools = []
                                        prefix = body "" } }

                    Expect.equal
                        (emptyPrefix.GetProperty("input").GetArrayLength())
                        first.conversation.Length
                        "no empty prefix items"

                testCaseTask "HTTP failures preserve structured fields after a long message"
                <| fun () ->
                    task {
                        for status in [ 400; 401; 429; 503 ] do
                            for code in
                                [ "subscription_sharing_unsupported_capability"
                                  "subscription_sharing_usage_limit_exceeded" ] do
                                use response =
                                    new System.Net.Http.HttpResponseMessage(enum<System.Net.HttpStatusCode> status)

                                let requestId = String('r', 100)
                                response.Headers.Add("x-request-id", requestId)

                                let detail =
                                    "{\"error\":{\"message\":\""
                                    + String('x', 2000)
                                    + "\",\"code\":\""
                                    + code
                                    + "\",\"param\":\"temperature\"}}"

                                let! outcome =
                                    (ProviderErrors.captureOutcome
                                        limits
                                        CancellationToken.None
                                        (fun () -> ExecutionEvidence.Unknown)
                                        (fun () ->
                                            Task.FromException<TurnResponse>(
                                                ProviderErrors.statusFailure response detail
                                            )))


                                match outcome with
                                | CallOutcome.Refused problem ->
                                    let text = Content.preview problem.detail
                                    Expect.stringContains text (sprintf "HTTP %d" status) "status retained"
                                    Expect.stringContains text ("request_id=" + requestId) "request ID retained"
                                    Expect.stringContains text ("code=" + code) "code retained"
                                    Expect.stringContains text "param=temperature" "parameter retained"
                                    Expect.isLessThan text.Length 1025 "bounded diagnostic"

                                    if code = "subscription_sharing_usage_limit_exceeded" then
                                        Expect.stringContains text ChatGptOAuth.usageUrl "usage recovery retained"
                                | outcome -> failtestf "HTTP failure returned %A" outcome
                    }

                testCaseTask "HTTP failures retain native request IDs with header precedence"
                <| fun () ->
                    task {
                        let bodyId = String('b', 180)
                        let headerId = String('h', 180)

                        for headers, rawId, expected in
                            [ [ "request-id", headerId ], JsonSerializer.Serialize bodyId, Some headerId
                              [ "x-request-id", headerId ], JsonSerializer.Serialize bodyId, Some headerId
                              [], JsonSerializer.Serialize bodyId, Some bodyId
                              [], "null", None
                              [], "42", None
                              [], "\" \"", None ] do
                            for status in [ 400; 401; 413; 429; 503 ] do
                                use response = new System.Net.Http.HttpResponseMessage(enum<HttpStatusCode> status)

                                for name, value in headers do
                                    response.Headers.Add(name, value)

                                let payload =
                                    "{\"type\":\"error\",\"request_id\":"
                                    + rawId
                                    + ",\"error\":{\"type\":\"invalid_request_error\",\"message\":\""
                                    + String('x', 2000)
                                    + "\"}}"

                                let! outcome =
                                    (ProviderErrors.captureOutcome
                                        limits
                                        CancellationToken.None
                                        (fun () -> ExecutionEvidence.Unknown)
                                        (fun () ->
                                            Task.FromException<TurnResponse>(
                                                ProviderErrors.statusFailure response payload
                                            )))


                                match outcome with
                                | CallOutcome.Refused problem ->
                                    let detail = Content.preview problem.detail
                                    Expect.stringContains detail (sprintf "HTTP %d" status) "status retained"
                                    Expect.stringContains detail "type=invalid_request_error" "native error retained"
                                    Expect.isLessThan detail.Length 1025 "bounded diagnostic"

                                    match expected with
                                    | Some value ->
                                        Expect.stringContains
                                            detail
                                            ("request_id=" + value.Substring(0, 100))
                                            "bounded request ID"

                                        if not headers.IsEmpty then
                                            Expect.isFalse
                                                (detail.Contains(bodyId.Substring(0, 100)))
                                                "header takes precedence"
                                    | None -> Expect.isFalse (detail.Contains("request_id=")) "invalid IDs stay absent"

                                    if status = 413 then
                                        Expect.equal
                                            (providerError problem).kind
                                            ProviderErrorKind.RequestTooLarge
                                            "size failure stays typed"
                                    else if status = 429 || status = 503 then
                                        Expect.contains
                                            [ ProviderErrorKind.RateLimit; ProviderErrorKind.Unavailable ]
                                            (providerError problem).kind
                                            "temporary failure stays typed"

                                        Expect.isNone (providerError problem).retryAfter "no invented retry delay"
                                | other -> failtestf "Request ID changed HTTP classification: %A" other
                    }

                testCaseTask "subscription requires completed inference and preserves late usage errors"
                <| fun () ->
                    task {
                        let make () =
                            ResponsesCodec.Stream(
                                limits,
                                configuration "openai-chatgpt",
                                request "responses",
                                context ignore ignore
                            )

                        for event in
                            [ """{"type":"response.incomplete","response":{"status":"incomplete","output":[]}}"""
                              """{"type":"response.completed","response":{"status":"failed","output":[]}}""" ] do
                            let stream = make ()
                            Expect.throws (fun () -> stream.Receive event |> ignore) "non-completion cannot succeed"

                        let interrupted = make ()

                        interrupted.Receive """{"type":"response.output_text.delta","delta":"provisional"}"""
                        |> ignore

                        Expect.throws (fun () -> interrupted.Finish() |> ignore) "partial output cannot succeed"

                        for code in
                            [ "subscription_sharing_usage_limit_exceeded"
                              "subscription_sharing_user_not_eligible"
                              "subscription_sharing_usage_unavailable"
                              "subscription_sharing_unsupported_capability" ] do
                            let! outcome =
                                (ProviderErrors.captureOutcome
                                    limits
                                    CancellationToken.None
                                    (fun () -> ExecutionEvidence.Unknown)
                                    (fun () ->
                                        task {
                                            let stream = make ()

                                            stream.Receive
                                                """{"type":"response.output_text.delta","delta":"provisional"}"""
                                            |> ignore

                                            let failure =
                                                JsonSerializer.Serialize
                                                    {| ``type`` = "response.failed"
                                                       response =
                                                        {| error =
                                                            {| code = code
                                                               param = "model"
                                                               message = "Request stopped." |} |} |}

                                            stream.Receive failure |> ignore
                                            return stream.Finish()
                                        }))


                            match outcome with
                            | CallOutcome.Refused problem ->
                                let detail = Content.preview problem.detail
                                Expect.stringContains detail code "machine-readable code retained"
                                Expect.stringContains detail "param=model" "parameter retained"

                                if code = "subscription_sharing_usage_limit_exceeded" then
                                    Expect.stringContains detail ChatGptOAuth.usageUrl "usage action retained"
                            | outcome -> failtestf "Late subscription error returned %A" outcome
                    }

                testCase "ChatGPT function namespaces preserve local tool identity and reject foreign namespaces"
                <| fun () ->
                    let config = configuration "openai-chatgpt"
                    let first = request "responses"

                    for namespaceName in [ None; Some "functions"; Some "other" ] do
                        let item =
                            System.Text.Json.Nodes.JsonNode.Parse
                                """{"type":"function_call","call_id":"call","name":"sum","arguments":"{\"value\":1}"}"""
                            |> nonNull

                        namespaceName
                        |> Option.iter (fun value -> item["namespace"] <- ProviderJson.text value)

                        let response =
                            json ("{\"status\":\"completed\",\"output\":[" + item.ToJsonString() + "]}")

                        let decoded = ResponsesCodec.decode limits config first response

                        match namespaceName, decoded.items with
                        | Some "other", [ ModelItem.Invalid _ ] -> ()
                        | (None | Some "functions"), [ ModelItem.ToolCall call ] ->
                            Expect.equal call.name "sum" "namespace stays at the adapter boundary"
                        | _, other -> failtestf "Unexpected namespace decoding %A" other
                testCase "malformed output disables continuation without discarding valid siblings"
                <| fun () ->
                    let config = configuration "openai-chatgpt"

                    let stream =
                        ResponsesCodec.Stream(limits, config, request "responses", context ignore ignore)

                    stream.Receive
                        """{"type":"response.completed","response":{"id":"resp_a","status":"completed","output":[null,{"type":"message","content":[{"type":"output_text","text":"valid"}]}]}}"""
                    |> ignore

                    Expect.isNone stream.Continuation "malformed input cannot become a continuation baseline"

                    match (stream.Finish()).items with
                    | [ ModelItem.Invalid _; ModelItem.Text text ] ->
                        Expect.equal (Content.preview text) "valid" "valid sibling survives"
                    | other -> failtestf "Unexpected items %A" other

                testCase "Responses assembles done items with metadata-only terminal events"
                <| fun () ->
                    for kind in [ "openai-responses"; "openai-chatgpt" ] do
                        let observed = ResizeArray<ModelUsage>()

                        let stream =
                            ResponsesCodec.Stream(
                                limits,
                                configuration kind,
                                request "responses",
                                context ignore observed.Add
                            )

                        stream.Receive
                            """{"type":"response.output_item.done","output_index":0,"item":{"type":"function_call","id":"fc_a","call_id":"native-call","name":"sum","arguments":"{\"value\":42}"}}"""
                        |> ignore

                        stream.Receive
                            """{"type":"response.completed","response":{"id":"resp_a","usage":{"input_tokens":12,"output_tokens":3,"input_tokens_details":{"cache_write_tokens":5}}}}"""
                        |> ignore

                        let response = stream.Finish()

                        match response.items with
                        | [ ModelItem.ToolCall call ] ->
                            Expect.equal
                                call.providerCallId
                                "native-call"
                                "completed tool survives minimal terminal event"
                        | other -> failtestf "Unexpected items %A" other

                        Expect.equal response.usage.cacheWriteTokens (Some 5L) "terminal usage is observed"
                        Expect.equal (observed |> Seq.toList) [ response.usage ] "one complete usage observation"
                testCase "Responses rejects missing and repeated output indexes"
                <| fun () ->
                    for kind in [ "openai-responses"; "openai-chatgpt" ] do
                        let make () =
                            ResponsesCodec.Stream(
                                limits,
                                configuration kind,
                                request "responses",
                                context ignore ignore
                            )

                        let event index text =
                            JsonSerializer.Serialize
                                {| ``type`` = "response.output_item.done"
                                   output_index = index
                                   item =
                                    {| ``type`` = "message"
                                       content =
                                        [| {| ``type`` = "output_text"
                                              text = text |} |] |} |}

                        let missing = make ()

                        Expect.throwsT<JsonValue.InvalidJson>
                            (fun () ->
                                missing.Receive
                                    """{"type":"response.output_item.done","item":{"type":"message","content":[]}}"""
                                |> ignore)
                            "missing position cannot be inferred"

                        for second in [ "first"; "replacement" ] do
                            let stream = make ()
                            stream.Receive(event 0 "first") |> ignore

                            Expect.throwsT<JsonValue.InvalidJson>
                                (fun () -> stream.Receive(event 0 second) |> ignore)
                                "one completed item per position"

                        let ordered = make ()
                        ordered.Receive(event 1 "second") |> ignore
                        ordered.Receive(event 0 "first") |> ignore

                        ordered.Receive """{"type":"response.completed","response":{"status":"completed"}}"""
                        |> ignore

                        Expect.equal
                            (ordered.Finish().items)
                            [ ModelItem.Text(body "first"); ModelItem.Text(body "second") ]
                            "indexes determine order"
                testCase "Responses prefers final done reasoning and rejects gaps in output"
                <| fun () ->
                    let make () =
                        ResponsesCodec.Stream(
                            limits,
                            configuration "openai-responses",
                            request "responses",
                            context ignore ignore
                        )

                    let stream = make ()

                    stream.Receive
                        """{"type":"response.output_item.done","output_index":0,"item":{"type":"reasoning","id":"rs_a","summary":[],"encrypted_content":"complete"}}"""
                    |> ignore

                    stream.Receive
                        """{"type":"response.completed","response":{"status":"completed","output":[{"type":"reasoning","id":"rs_a","summary":[],"encrypted_content":"partial"}]}}"""
                    |> ignore

                    let envelope =
                        stream.Finish().envelope |> Option.get |> _.content |> ExactText.value

                    Expect.stringContains envelope "complete" "done event carries final encrypted content"

                    Expect.isFalse
                        (envelope.Contains "partial")
                        "terminal placeholder does not overwrite completed reasoning"

                    let broken = make ()

                    broken.Receive
                        """{"type":"response.output_item.done","output_index":1,"item":{"type":"reasoning","summary":[]}}"""
                    |> ignore

                    Expect.throws
                        (fun () ->
                            broken.Receive """{"type":"response.completed","response":{"output":[]}}"""
                            |> ignore)
                        "missing output is an error, not silent truncation"
                testCase "Messages preserves complete current tool thinking while optional replay is disabled"
                <| fun () ->
                    let baseConfig = configuration "anthropic"

                    let config =
                        { baseConfig with
                            capabilities =
                                { baseConfig.capabilities with
                                    reasoningReplay = ReasoningReplay.None } }

                    let first = request "messages"

                    let raw =
                        json
                            """{"content":[{"type":"thinking","thinking":"first","signature":"sig-one"},{"type":"redacted_thinking","data":"opaque"},{"type":"thinking","thinking":"","signature":"sig-two"},{"type":"tool_use","id":"native-call","name":"sum","input":{"value":42}}],"stop_reason":"tool_use"}"""

                    let decoded = MessagesCodec.decode limits config first raw
                    let following = next first decoded

                    let render input =
                        MessagesCodec.render config noMedia input |> json

                    let wire = render following

                    let replayed = wire.GetProperty("messages").[1].GetProperty("content")

                    for index in 0..2 do
                        Expect.equal
                            (replayed[index].GetRawText())
                            (raw.GetProperty("content").[index].GetRawText())
                            "all thinking blocks retain exact contents and order"

                    let completed =
                        { following with
                            conversation =
                                following.conversation
                                @ [ TranscriptItem.AssistantText(body "done")
                                    TranscriptItem.Input(source, body "new task") ] }

                    Expect.isFalse
                        ((render completed).GetRawText().Contains("sig-one", StringComparison.Ordinal))
                        "completed exchanges obey the optional replay policy"
                testCase "Messages keeps signed thinking and groups tool results before guidance"
                <| fun () ->
                    let configuration = configuration "anthropic"
                    let request = request "messages"
                    let response = MessagesCodec.decode limits configuration request (json messageJson)
                    Expect.equal response.usage.inputTokens (Some 20L) "input includes cached and cache creation tokens"
                    let following = next request response

                    let rendered = MessagesCodec.render configuration noMedia following |> json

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
                            noMedia
                            { following with
                                facts =
                                    { following.facts with
                                        prefixDigest = "changed" } }
                        |> json

                    Expect.isFalse
                        (changed.GetRawText().Contains("signed", StringComparison.Ordinal))
                        "a prefix change invalidates signed thinking even in a tool exchange"

                    Expect.stringContains
                        (changed.GetRawText())
                        "native-call"
                        "neutral calls remain after envelope invalidation"

                    let compacted =
                        MessagesCodec.render
                            configuration
                            noMedia
                            { following with
                                conversation =
                                    TranscriptItem.Input(source, body "Earlier work summarized.")
                                    :: List.tail following.conversation
                                envelopes =
                                    following.envelopes
                                    |> List.map (fun envelope ->
                                        { envelope with
                                            predecessorsRemoved = true }) }
                        |> json

                    Expect.isFalse
                        (compacted.GetRawText().Contains("signed", StringComparison.Ordinal))
                        "an earlier context cut invalidates current thinking"

                    let blocks =
                        compacted.GetProperty("messages").EnumerateArray()
                        |> Seq.collect (fun message -> message.GetProperty("content").EnumerateArray() |> Seq.toArray)
                        |> Seq.toList

                    Expect.equal
                        (blocks
                         |> List.filter (fun block -> block.GetProperty("type").GetString() = "tool_use")
                         |> List.length)
                        1
                        "the retained tool call is rendered once"

                    Expect.equal
                        (blocks
                         |> List.filter (fun block -> block.GetProperty("type").GetString() = "tool_result")
                         |> List.length)
                        1
                        "the native result remains paired"
                testCase "Chat assembles partial native arguments and retains final usage"
                <| fun () ->
                    let configuration = configuration "openai-chat"

                    let configuration =
                        { configuration with
                            capabilities =
                                { configuration.capabilities with
                                    reasoningReplay = ReasoningReplay.SameModel
                                    reasoningField = Some "reasoning_content"
                                    reasoningSummary = ReasoningSummary.ChatField "reasoning_content" } }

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
                    Expect.equal usage.Count 1 "usage reaches the CallObservation sink"
                    Expect.equal deltas.Count 2 "text and reasoning have separate deltas"

                    let rendered =
                        ChatCodec.render configuration noMedia (next request response) |> json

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
                testCase "Responses content-filter stops preserve completed siblings and discard trailing partial calls"
                <| fun () ->
                    let config = configuration "openai-responses"
                    let first = request "responses"
                    let response = ResponsesCodec.decode limits config first (json contentFilteredJson)

                    Expect.equal
                        response.stopReason
                        StopReason.Natural
                        "content filtering is a terminal stop rather than output repair"

                    Expect.equal response.usage.inputTokens (Some 20L) "known input usage survives"
                    Expect.equal response.usage.outputTokens (Some 8L) "known output usage survives"
                    let admitted = Admission.items limits first.tools response

                    Expect.equal
                        (admitted
                         |> List.choose (function
                             | ItemAdmission.Tool(_, call) -> Some call.providerCallId
                             | _ -> None))
                        [ "good" ]
                        "completed calls survive and incomplete calls are not admitted"

                    Expect.equal admitted.Length 3 "text, complete call, and incomplete-call diagnostic survive"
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
                testCase "tool loops retain every response's reasoning until a final assistant answer"
                <| fun () ->
                    for kind, dialect, raw, decode, render, marker in
                        [ "openai-responses",
                          "responses",
                          responseJson,
                          ResponsesCodec.decode,
                          ResponsesCodec.render,
                          "cipher"
                          "openai-chatgpt",
                          "responses",
                          responseJson,
                          ResponsesCodec.decode,
                          ResponsesCodec.render,
                          "cipher"
                          "anthropic", "messages", messageJson, MessagesCodec.decode, MessagesCodec.render, "signed" ] do
                        let config = configuration kind

                        let config =
                            { config with
                                capabilities =
                                    { config.capabilities with
                                        reasoningReplay = ReasoningReplay.None } }

                        let first = request dialect

                        let append (turn: TurnRequest) callId payload =
                            let response = decode limits config turn (json payload)

                            { turn with
                                conversation =
                                    turn.conversation
                                    @ (Admission.items limits turn.tools response |> Transcript.response)
                                    @ [ TranscriptItem.ToolResult(callId, body "42") ]
                                envelopes = turn.envelopes @ Option.toList response.envelope }

                        let second = append first "native-call" (raw.Replace(marker, "first-secret"))

                        let following =
                            append
                                second
                                "next-call"
                                (raw.Replace("native-call", "next-call").Replace(marker, "second-secret"))

                        let following =
                            { following with
                                facts =
                                    { following.facts with
                                        prefixDigest = "changed" }
                                envelopes =
                                    following.envelopes
                                    |> List.map (fun envelope ->
                                        { envelope with
                                            predecessorsRemoved = true }) }

                        let wire = render config noMedia following

                        for marker in [ "first-secret"; "second-secret" ] do
                            Expect.equal
                                (wire.Contains marker)
                                (dialect = "responses")
                                (kind + " applies its own prefix-binding rule")

                        if dialect = "responses" then
                            Expect.stringContains
                                (render config noMedia first)
                                "reasoning.encrypted_content"
                                "tool calls request the state needed for continuation"

                        let finished =
                            { following with
                                conversation =
                                    following.conversation
                                    @ [ TranscriptItem.AssistantText(body "done")
                                        TranscriptItem.Input(source, body "new task") ] }

                        let wire = render config noMedia finished

                        Expect.isFalse
                            (wire.Contains("first-secret", StringComparison.Ordinal))
                            "completed turns use the optional replay policy"

                        Expect.isFalse
                            (wire.Contains("second-secret", StringComparison.Ordinal))
                            "no tool state leaks into the next completed turn"

                        let wire = render { config with model = "other" } noMedia following

                        Expect.isFalse
                            (wire.Contains("secret", StringComparison.Ordinal))
                            "mandatory state stays with its model"
                testCase "Messages caches only cacheable blocks and never modifies signed thinking"
                <| fun () ->
                    let config = configuration "anthropic"

                    let first =
                        (let requestFactsSource = request "messages"

                         { requestFactsSource with
                             facts =
                                 { requestFactsSource.facts with
                                     prefix = body "" } })

                    let decoded =
                        MessagesCodec.decode
                            limits
                            config
                            first
                            (json
                                """{"content":[{"type":"thinking","thinking":"","signature":"signed"}],"stop_reason":"end_turn"}""")

                    let following =
                        { first with
                            envelopes = Option.toList decoded.envelope }

                    let wire = MessagesCodec.render config noMedia following |> json

                    Expect.isFalse
                        ((wire.TryGetProperty "system") |> fst)
                        "empty instructions do not create a cache breakpoint"

                    let messages = wire.GetProperty "messages"
                    let thinking = messages.[1].GetProperty("content").[0]
                    Expect.equal (thinking.GetProperty("signature").GetString()) "signed" "signed payload retained"

                    Expect.isFalse
                        ((thinking.TryGetProperty "cache_control") |> fst)
                        "thinking cannot be cached directly"

                    Expect.isTrue
                        ((messages.[0].GetProperty("content").[0].TryGetProperty "cache_control") |> fst)
                        "breakpoint moves to preceding cacheable content"
                testCase "OpenAI refusal streams retain visible content and final usage"
                <| fun () ->
                    let deltas = ResizeArray<TextDelta>()
                    let observed = ResizeArray<ModelUsage>()

                    let stream =
                        ChatCodec.Stream(
                            limits,
                            configuration "openai-chat",
                            request "chat",
                            context deltas.Add observed.Add
                        )

                    for raw in
                        [ """{"choices":[{"index":0,"delta":{"refusal":"Cannot "},"finish_reason":null}]}"""
                          """{"choices":[{"index":0,"delta":{"refusal":"help."},"finish_reason":"stop"}]}"""
                          """{"choices":[],"usage":{"prompt_tokens":4,"completion_tokens":2}}"""
                          "[DONE]" ] do
                        stream.Receive raw |> ignore

                    let response = stream.Finish()

                    Expect.equal
                        (response.items
                         |> List.choose (function
                             | ModelItem.Text body -> Some(Content.preview body)
                             | _ -> None))
                        [ "Cannot help." ]
                        "refusal survives completion"

                    Expect.equal (deltas |> Seq.map _.text |> String.concat "") "Cannot help." "refusal is streamed"
                    Expect.equal response.usage.outputTokens (Some 2L) "usage chunk survives refusal"
                    deltas.Clear()

                    let stream =
                        ResponsesCodec.Stream(
                            limits,
                            configuration "openai-responses",
                            request "responses",
                            context deltas.Add ignore
                        )

                    stream.Receive """{"type":"response.refusal.delta","delta":"Cannot help."}"""
                    |> ignore

                    stream.Receive
                        """{"type":"response.completed","response":{"status":"completed","output":[{"type":"message","content":[{"type":"refusal","refusal":"Cannot help."}]}]}}"""
                    |> ignore

                    Expect.equal (stream.Finish()).items response.items "Responses and Chat preserve refusal text"

                    Expect.equal
                        (deltas |> Seq.map _.text |> Seq.toList)
                        [ "Cannot help." ]
                        "Responses emits refusal once"
                testCase "Responses observes failed terminal usage before classifying its error"
                <| fun () ->
                    let observed = ResizeArray<ModelUsage>()

                    let stream =
                        ResponsesCodec.Stream(
                            limits,
                            configuration "openai-responses",
                            request "responses",
                            context ignore observed.Add
                        )

                    Expect.throws
                        (fun () ->
                            stream.Receive
                                """{"type":"response.failed","response":{"status":"failed","error":{"code":"server_error","message":"failed after generation"},"usage":{"input_tokens":12,"output_tokens":7}}}"""
                            |> ignore)
                        "failure remains a failure"

                    Expect.equal
                        (observed |> Seq.map _.outputTokens |> Seq.toList)
                        [ Some 7L ]
                        "billable output is observed before error handling"
                testCase "strict tools preserve unsupported schema constraints without enabling strict mode"
                <| fun () ->
                    for schema in
                        [ """{"type":"object","properties":{"operation":{"type":"string"}},"oneOf":[{"properties":{"operation":{"const":"read"}},"required":["operation"],"additionalProperties":false}]}"""
                          """{"type":"object","properties":{},"additionalProperties":false,"not":{"required":["x"]}}"""
                          """{"type":"object","properties":{"value":{"type":["object","null"]}},"required":["value"],"additionalProperties":false}"""
                          """{"type":"object","properties":{"value":{"enum":[{"x":1}]}},"required":["value"],"additionalProperties":false}"""
                          """{"type":"object","properties":{"value":{"type":"string","format":"uri"}},"required":["value"],"additionalProperties":false}"""
                          """{"type":"object","properties":{},"additionalProperties":false,"if":{"required":["x"]},"then":{"required":["y"]}}""" ] do
                        let declaration = ToolContracts.declaration "sum" "constraint fixture" schema

                        let wire =
                            ResponsesCodec.render
                                (configuration "openai-responses")
                                noMedia
                                (let requestFactsSource = request "responses"

                                 { requestFactsSource with
                                     facts =
                                         { requestFactsSource.facts with
                                             tools = [ declaration ] } })
                            |> json

                        let tool = wire.GetProperty("tools").[0]

                        Expect.isFalse
                            (tool.GetProperty("strict").GetBoolean())
                            "unsupported constraints do not activate strict mode"

                        Expect.equal
                            (tool.GetProperty("parameters").GetRawText())
                            schema
                            "the declared schema remains unchanged"

                    for nested in
                        [ """{"type":"integer","minimum":0}"""
                          """{"type":"array","items":{"type":"integer"},"maxItems":5}"""
                          """{"type":"array","items":{"type":"integer"},"minItems":2}""" ] do
                        let schema =
                            "{\"type\":\"object\",\"properties\":{\"value\":"
                            + nested
                            + "},\"required\":[\"value\"],\"additionalProperties\":false}"

                        let tool = ToolContracts.declaration "sum" "constraint fixture" schema

                        let wire =
                            MessagesCodec.render
                                (configuration "anthropic")
                                noMedia
                                (let requestFactsSource = request "messages"

                                 { requestFactsSource with
                                     facts =
                                         { requestFactsSource.facts with
                                             tools = [ tool ] } })
                            |> json

                        Expect.isFalse
                            ((wire.GetProperty("tools").[0].TryGetProperty "strict") |> fst)
                            "Messages constraints outside its strict subset keep best-effort mode"

                        let wire =
                            ResponsesCodec.render
                                (configuration "openai-responses")
                                noMedia
                                (let requestFactsSource = request "responses"

                                 { requestFactsSource with
                                     facts =
                                         { requestFactsSource.facts with
                                             tools = [ tool ] } })
                            |> json

                        Expect.isTrue
                            (wire.GetProperty("tools").[0].GetProperty("strict").GetBoolean())
                            "OpenAI supports the same numeric and array bounds in strict mode"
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
              [ testCaseTask "DeepSeek adapters complete native tool exchanges through the HTTP factory"
                <| fun () ->
                    task {
                        let prior = Environment.GetEnvironmentVariable "GALATEA_PROVIDER_TEST_KEY"
                        Environment.SetEnvironmentVariable("GALATEA_PROVIDER_TEST_KEY", "fixture-token")

                        try
                            for kind, dialect, payload, endpoint, marker in
                                [ "deepseek-chat",
                                  "chat",
                                  (conformanceCases |> List.last |> (fun (_, _, _, raw) -> raw)),
                                  "/chat/completions",
                                  "continuity-marker"
                                  "deepseek-responses",
                                  "responses",
                                  (conformanceCases |> List.head |> (fun (_, _, _, raw) -> raw))
                                      .Replace(
                                          "\"encrypted_content\":\"cipher\",\"summary\":[]",
                                          "\"content\":[{\"type\":\"reasoning_text\",\"text\":\"thinking\"}]"
                                      ),
                                  "/responses",
                                  "thinking" ] do
                                let config = configuration kind
                                let first = request dialect
                                let! outcome, _, path, observed = invoke config first payload
                                let response = returned outcome
                                Expect.stringContains path endpoint "provider selects the correct endpoint"
                                Expect.equal observed [ response.usage ] "complete replies retain observed usage"
                                let! second, sent, _, _ = invoke config (pairedTurn first response) payload
                                returned second |> ignore
                                Expect.stringContains sent marker "required thinking reaches the next HTTP request"

                                let calls =
                                    response.items
                                    |> List.choose (function
                                        | ModelItem.ToolCall call -> Some call.providerCallId
                                        | _ -> None)

                                let protocolKind =
                                    if dialect = "responses" then
                                        "openai-responses"
                                    else
                                        "openai-chat"

                                Expect.equal
                                    (nativePairs protocolKind sent)
                                    ((calls |> List.map ((+) "call:")) @ (calls |> List.map ((+) "result:")))
                                    "every native tool call is paired"
                        finally
                            Environment.SetEnvironmentVariable("GALATEA_PROVIDER_TEST_KEY", prior)
                    }
                testCaseTask "WebSocket handshake failures prove inference was not submitted"
                <| fun () ->
                    task {
                        let prior = Environment.GetEnvironmentVariable "GALATEA_PROVIDER_TEST_KEY"
                        Environment.SetEnvironmentVariable("GALATEA_PROVIDER_TEST_KEY", "fixture-token")

                        try
                            let invoke endpoint token =
                                task {
                                    let config = configuration "openai-responses"

                                    use scope =
                                        new ProviderFactory.Scope(
                                            ChatGptAuth.createSource,
                                            ExecutionLimits.defaults.maxProviderTurns
                                        )

                                    let adapter =
                                        scope.Create
                                            limits
                                            noMedia
                                            { config with
                                                baseUrl = endpoint
                                                capabilities =
                                                    { config.capabilities with
                                                        websockets = true } }

                                    return! (adapter.turn (context ignore ignore) (request "responses") token)
                                }

                            let check expected outcome =
                                let problem =
                                    match outcome with
                                    | CallOutcome.Indeterminate problem
                                    | CallOutcome.Refused problem -> problem
                                    | other -> failtestf "Unexpected handshake outcome: %A" other

                                Expect.equal
                                    problem.execution
                                    ExecutionEvidence.NotStarted
                                    "no response.create was sent"

                                Expect.equal
                                    (providerError problem).kind
                                    expected
                                    "native failure category is preserved"

                                problem

                            use unavailable = new TcpListener(IPAddress.Loopback, 0)
                            unavailable.Start()
                            let port = (unavailable.LocalEndpoint :?> IPEndPoint).Port
                            use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 5.)

                            let reset =
                                task {
                                    use! connection = unavailable.AcceptSocketAsync deadline.Token
                                    connection.LingerState <- LingerOption(true, 0)
                                }

                            let! awaited30 = invoke $"http://127.0.0.1:{port}" deadline.Token
                            awaited30 |> check ProviderErrorKind.Transport |> ignore
                            do! reset

                            for status in [ 200; 503 ] do
                                let! outcome, _ =
                                    serve
                                        status
                                        [ "x-request-id", "req_handshake"; "Retry-After", "2" ]
                                        "text/plain"
                                        ""
                                        invoke


                                let expected =
                                    if status = 200 then
                                        ProviderErrorKind.Transport
                                    else
                                        ProviderErrorKind.Unavailable

                                let awaited8 = check expected outcome
                                let problem = awaited8

                                if status = 503 then
                                    let error = providerError problem
                                    Expect.equal error.status (Some 503) "handshake status is retained"

                                    Expect.equal
                                        error.requestId
                                        (Some "req_handshake")
                                        "handshake diagnostics are retained"

                                    Expect.equal
                                        error.retryAfter
                                        (Some(TimeSpan.FromSeconds 2.))
                                        "retry hint is retained"
                        finally
                            Environment.SetEnvironmentVariable("GALATEA_PROVIDER_TEST_KEY", prior)
                    }
                testCaseTask "provider usage survives malformed metadata and rejected subscription JSON"
                <| fun () ->
                    task {
                        let prior = Environment.GetEnvironmentVariable "GALATEA_PROVIDER_TEST_KEY"
                        Environment.SetEnvironmentVariable("GALATEA_PROVIDER_TEST_KEY", "fixture-token")

                        try
                            let response =
                                """{"type":42,"status":"completed","output":[],"usage":{"input_tokens":100000,"output_tokens":3}}"""

                            for kind, media, payload in
                                [ "openai-responses",
                                  "text/event-stream",
                                  "data: {\"type\":\"response.completed\",\"response\":" + response + "}\n\n"
                                  "openai-chatgpt",
                                  "text/event-stream",
                                  "data: {\"type\":\"response.completed\",\"response\":" + response + "}\n\n"
                                  "openai-chatgpt", "application/json", response
                                  "openai-chat",
                                  "text/event-stream",
                                  """data: {"type":42,"choices":[],"usage":{"prompt_tokens":100000,"completion_tokens":3}}"""
                                  + "\n\n"
                                  "anthropic",
                                  "text/event-stream",
                                  """data: {"type":"message_start","response":42,"message":{"type":"message","content":[],"usage":{"input_tokens":100000,"output_tokens":3}}}"""
                                  + "\n\n" ] do
                                let observed = ResizeArray<ModelUsage>()
                                let! outcome, _ = serveWire kind media [] payload (context ignore observed.Add)

                                match outcome with
                                | CallOutcome.Failed problem ->
                                    Expect.equal
                                        (providerError problem).kind
                                        ProviderErrorKind.InvalidResponse
                                        "invalid wire data remains a response failure"
                                | other -> failtestf "Unexpected %s outcome: %A" kind other

                                let usage = Seq.fold ModelUsage.merge ModelUsage.unknown observed
                                Expect.equal usage.inputTokens (Some 100000L) "valid input usage survives validation"
                                Expect.equal usage.outputTokens (Some 3L) "valid output usage survives validation"
                        finally
                            Environment.SetEnvironmentVariable("GALATEA_PROVIDER_TEST_KEY", prior)
                    }
                testCaseTask "provider terminal validation retains HTTP diagnostics"
                <| fun () ->
                    task {
                        let prior = Environment.GetEnvironmentVariable "GALATEA_PROVIDER_TEST_KEY"
                        Environment.SetEnvironmentVariable("GALATEA_PROVIDER_TEST_KEY", "fixture-token")

                        try
                            for kind in [ "openai-responses"; "openai-chatgpt"; "anthropic"; "openai-chat" ] do
                                let! outcome, _ =
                                    serveWire
                                        kind
                                        "text/event-stream"
                                        [ "x-request-id", "req_eof"; "Retry-After", "7" ]
                                        ""
                                        (context ignore ignore)


                                match outcome with
                                | CallOutcome.Failed problem ->
                                    let error = providerError problem

                                    Expect.equal
                                        error.kind
                                        ProviderErrorKind.InvalidResponse
                                        "EOF without a terminal event fails"

                                    Expect.equal error.requestId (Some "req_eof") "finalization keeps response headers"

                                    Expect.equal
                                        error.retryAfter
                                        (Some(TimeSpan.FromSeconds 7.))
                                        "native diagnostics survive finalization"
                                | other -> failtestf "Unexpected %s EOF outcome: %A" kind other
                        finally
                            Environment.SetEnvironmentVariable("GALATEA_PROVIDER_TEST_KEY", prior)
                    }
                testCaseTask "HTTP success with malformed provider structure returns Failed"
                <| fun () ->
                    task {
                        let prior = Environment.GetEnvironmentVariable "GALATEA_PROVIDER_TEST_KEY"
                        Environment.SetEnvironmentVariable("GALATEA_PROVIDER_TEST_KEY", "fixture-token")

                        try
                            for kind, dialect, payload in
                                [ "openai-chat", "chat", """{"object":"chat.completion","choices":[{}]}"""
                                  "openai-chat",
                                  "chat",
                                  """{"object":"chat.completion","choices":[{"message":42,"finish_reason":"stop"}]}"""
                                  "anthropic", "messages", """{"type":"message","stop_reason":"end_turn"}"""
                                  "openai-responses", "responses", """{"status":"completed","output":42}""" ] do
                                let! outcome, _, _, _ = invoke (configuration kind) (request dialect) payload

                                match outcome with
                                | CallOutcome.Failed _ -> ()
                                | other -> failtestf "%s malformed HTTP body produced %A" kind other
                        finally
                            Environment.SetEnvironmentVariable("GALATEA_PROVIDER_TEST_KEY", prior)
                    }
                testCaseTask "complete failed or unsupported replies preserve reported usage"
                <| fun () ->
                    task {
                        let prior = Environment.GetEnvironmentVariable "GALATEA_PROVIDER_TEST_KEY"
                        Environment.SetEnvironmentVariable("GALATEA_PROVIDER_TEST_KEY", "fixture-token")

                        try
                            for kind, dialect, payload in
                                [ "openai-responses",
                                  "responses",
                                  """{"status":"failed","output":[],"error":{"code":"server_error","message":"failed"},"usage":{"input_tokens":12,"output_tokens":7}}"""
                                  "anthropic",
                                  "messages",
                                  """{"type":"message","content":[],"stop_reason":"pause_turn","usage":{"input_tokens":12,"output_tokens":7}}"""
                                  "openai-chat",
                                  "chat",
                                  """{"object":"chat.completion","choices":[{}],"usage":{"prompt_tokens":12,"completion_tokens":7}}""" ] do
                                let! outcome, _, _, observed = invoke (configuration kind) (request dialect) payload

                                match outcome with
                                | CallOutcome.Refused _
                                | CallOutcome.Failed _ -> ()
                                | other -> failtestf "Expected an unsuccessful reply, got %A" other

                                Expect.equal
                                    (observed |> List.map _.outputTokens)
                                    [ Some 7L ]
                                    "response errors cannot hide generated usage"
                        finally
                            Environment.SetEnvironmentVariable("GALATEA_PROVIDER_TEST_KEY", prior)
                    }
                testCaseTask "Responses JSON and SSE content-filter stops observe usage and retain completed output"
                <| fun () ->
                    task {
                        let prior = Environment.GetEnvironmentVariable "GALATEA_PROVIDER_TEST_KEY"
                        Environment.SetEnvironmentVariable("GALATEA_PROVIDER_TEST_KEY", "fixture-token")

                        try
                            for contentType, payload in
                                [ "application/json", contentFilteredJson
                                  "text/event-stream",
                                  "data: {\"type\":\"response.incomplete\",\"response\":"
                                  + contentFilteredJson
                                  + "}\n\n" ] do
                                let observed = ResizeArray<ModelUsage>()

                                let! outcome, _ =
                                    serve 200 [] contentType payload (fun endpoint cancellation ->
                                        task {
                                            let adapter =
                                                ProviderFixture.create
                                                    limits
                                                    noMedia
                                                    { configuration "openai-responses" with
                                                        baseUrl = endpoint }

                                            return!
                                                (adapter.turn
                                                    (context ignore observed.Add)
                                                    (request "responses")
                                                    cancellation)

                                        })

                                let response = returned outcome
                                Expect.equal response.stopReason StopReason.Natural (contentType + " terminal stop")
                                Expect.equal response.usage.outputTokens (Some 8L) (contentType + " charged output")

                                Expect.equal
                                    (List.ofSeq observed)
                                    [ response.usage ]
                                    (contentType + " usage is observed once")

                                Expect.equal
                                    (Admission.items limits [ declaration ] response).Length
                                    3
                                    (contentType + " valid work and repair diagnostic survive")
                        finally
                            Environment.SetEnvironmentVariable("GALATEA_PROVIDER_TEST_KEY", prior)
                    }
                testCaseTask "shared HTTP conformance replays native pairs and handles prefix and compaction cuts"
                <| fun () ->
                    task {
                        let prior = Environment.GetEnvironmentVariable "GALATEA_PROVIDER_TEST_KEY"
                        Environment.SetEnvironmentVariable("GALATEA_PROVIDER_TEST_KEY", "fixture-token")

                        try
                            for kind, dialect, marker, payload in sharedConformanceCases do
                                let config = conformanceConfiguration kind
                                let first = request dialect
                                let! outcome, _, path, observed = invoke config first payload
                                let response = returned outcome

                                let endpoint =
                                    if kind = "anthropic" then "/messages"
                                    elif kind = "openai-chat" then "/chat/completions"
                                    else "/responses"

                                Expect.stringContains path endpoint "dialect endpoint"
                                Expect.equal response.usage.inputTokens (Some 20L) (kind + " total input usage")
                                Expect.equal response.usage.outputTokens (Some 8L) (kind + " output usage")
                                Expect.equal response.usage.cacheReadTokens (Some 10L) (kind + " cache read usage")

                                Expect.equal
                                    observed
                                    [ response.usage ]
                                    (kind + " usage reaches CallObservation observer")

                                Expect.isSome response.envelope (kind + " retains native continuity")
                                let following = pairedTurn first response
                                let! second, sent, _, _ = invoke config following payload
                                returned second |> ignore
                                Expect.stringContains sent marker (kind + " replays continuity")

                                Expect.equal
                                    (nativePairs kind sent)
                                    [ "call:a"; "call:b"; "result:a"; "result:b" ]
                                    (kind + " sends each native result in call order")

                                let wire = json sent

                                let prefix =
                                    if kind = "anthropic" then
                                        wire.GetProperty("system").[0].GetProperty("text").GetString()
                                    elif kind = "openai-chat" then
                                        wire.GetProperty("messages").[0].GetProperty("content").GetString()
                                    elif kind = "openai-chatgpt" then
                                        wire
                                            .GetProperty("input")
                                            .[1].GetProperty("content")
                                            .[0].GetProperty("text")
                                            .GetString()
                                    else
                                        wire
                                            .GetProperty("input")
                                            .[0].GetProperty("content")
                                            .[0].GetProperty("text")
                                            .GetString()

                                Expect.equal prefix "instructions" (kind + " prefix stays stable across turns")
                                Expect.stringContains sent "continue" (kind + " trailing guidance survives")

                                let changed =
                                    { following with
                                        facts =
                                            { following.facts with
                                                prefix = body "revised instructions"
                                                prefixDigest = "revised-prefix" } }

                                let! _, changedWire, _, _ = invoke config changed payload

                                Expect.equal
                                    (changedWire.Contains(marker, StringComparison.Ordinal))
                                    (dialect = "responses")
                                    (kind + " changed prefix follows the dialect binding contract")

                                Expect.equal
                                    (nativePairs kind changedWire)
                                    (nativePairs kind sent)
                                    (kind + " prefix change keeps native pairs")

                                Expect.stringContains
                                    changedWire
                                    "revised instructions"
                                    (kind + " changed prefix reaches provider")

                                let compacted =
                                    { following with
                                        conversation =
                                            [ TranscriptItem.Input(source, body "summary of earlier work")
                                              yield! List.tail following.conversation
                                              TranscriptItem.Input(source, body "new work") ]
                                        envelopes = [] }

                                let! _, cutWire, _, _ = invoke config compacted payload

                                Expect.isFalse
                                    (cutWire.Contains(marker, StringComparison.Ordinal))
                                    (kind + " cut removes old continuity")

                                Expect.equal
                                    (nativePairs kind cutWire)
                                    [ "call:a"; "call:b"; "result:a"; "result:b" ]
                                    (kind + " cut keeps the complete retained tool round")

                                Expect.stringContains cutWire "summary of earlier work" (kind + " cut retains summary")
                                Expect.stringContains cutWire "new work" (kind + " cut retains new input")
                        finally
                            Environment.SetEnvironmentVariable("GALATEA_PROVIDER_TEST_KEY", prior)
                    }
                testCaseTask "shared HTTP conformance admits valid siblings around duplicate and partial calls"
                <| fun () ->
                    task {
                        let prior = Environment.GetEnvironmentVariable "GALATEA_PROVIDER_TEST_KEY"
                        Environment.SetEnvironmentVariable("GALATEA_PROVIDER_TEST_KEY", "fixture-token")

                        try
                            for kind, dialect, payload in sharedMalformedCases do
                                let config = conformanceConfiguration kind
                                let turn = request dialect
                                let! outcome, _, _, observed = invoke config turn payload
                                let response = returned outcome
                                let admitted = Admission.items limits turn.tools response

                                let calls =
                                    admitted
                                    |> List.choose (function
                                        | ItemAdmission.Tool(_, call) -> Some call.providerCallId
                                        | _ -> None)

                                Expect.equal calls [ "good" ] (kind + " only admits the complete unambiguous call")

                                Expect.equal
                                    (admitted
                                     |> List.filter (function
                                         | ItemAdmission.Diagnostic _ -> true
                                         | _ -> false)
                                     |> List.length)
                                    2
                                    (kind + " reports duplicate and partial calls separately")

                                Expect.isTrue
                                    (admitted
                                     |> List.exists (function
                                         | ItemAdmission.Reply _ -> true
                                         | _ -> false))
                                    (kind + " preserves completed text")

                                Expect.equal response.usage ModelUsage.unknown (kind + " does not invent missing usage")
                                Expect.equal observed [ ModelUsage.unknown ] (kind + " observes unknown usage honestly")
                        finally
                            Environment.SetEnvironmentVariable("GALATEA_PROVIDER_TEST_KEY", prior)
                    }
                testCaseTask "shared HTTP conformance preserves temporary rejection hints for every dialect"
                <| fun () ->
                    task {
                        let prior = Environment.GetEnvironmentVariable "GALATEA_PROVIDER_TEST_KEY"
                        Environment.SetEnvironmentVariable("GALATEA_PROVIDER_TEST_KEY", "fixture-token")

                        try
                            for kind, dialect, _, _ in sharedConformanceCases do
                                for status in [ 408; 425; 429; 503 ] do
                                    let! outcome, _ =
                                        serveAdapter
                                            status
                                            [ "Retry-After", "2" ]
                                            "{}"
                                            (conformanceConfiguration kind)
                                            (request dialect)
                                            ignore


                                    match outcome with
                                    | CallOutcome.Refused problem ->
                                        Expect.stringContains
                                            (Content.preview problem.detail)
                                            "Suggested retry delay: 2 seconds."
                                            (kind + " preserves Retry-After on HTTP " + string status)
                                    | other -> failtestf "%s HTTP %d should be refused, got %A" kind status other
                        finally
                            Environment.SetEnvironmentVariable("GALATEA_PROVIDER_TEST_KEY", prior)
                    }
                testCaseTask "native adapters send real HTTP requests and decode SSE or JSON"
                <| fun () ->
                    task {
                        let prior = Environment.GetEnvironmentVariable "GALATEA_PROVIDER_TEST_KEY"
                        Environment.SetEnvironmentVariable("GALATEA_PROVIDER_TEST_KEY", "fixture-token")

                        try
                            for kind, payload in
                                [ "openai-responses", responseJson
                                  "anthropic", messageJson
                                  "openai-chat",
                                  """{"object":"chat.completion","choices":[{"message":{"content":"Checking","tool_calls":[{"id":"native-call","type":"function","function":{"name":"sum","arguments":"{}"}}]},"finish_reason":"tool_calls"}],"usage":{"prompt_tokens":20,"completion_tokens":8}}""" ] do
                                let! awaited46 =
                                    serve 200 [] "application/json" payload (fun endpoint token ->
                                        task {
                                            let model =
                                                ProviderFixture.create
                                                    limits
                                                    noMedia
                                                    { configuration kind with
                                                        baseUrl = endpoint }

                                            return!
                                                (model.turn
                                                    (context ignore ignore)
                                                    (request (ProviderJson.dialect (configuration kind)))
                                                    token)

                                        })

                                let outcome, (sent, _) = awaited46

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

                            let! outcome, _ =
                                serve 200 [] "text/event-stream" event (fun endpoint token ->
                                    task {
                                        let model =
                                            ProviderFixture.create
                                                limits
                                                noMedia
                                                { configuration "openai-responses" with
                                                    baseUrl = endpoint }

                                        return! (model.turn (context ignore ignore) (request "responses") token)

                                    })


                            match outcome with
                            | CallOutcome.Returned _ -> ()
                            | _ -> failtestf "SSE failed: %A" outcome
                        finally
                            Environment.SetEnvironmentVariable("GALATEA_PROVIDER_TEST_KEY", prior)
                    }
                testCaseTask "model family renders the selected model while retaining provider authority"
                <| fun () ->
                    task {
                        let prior = Environment.GetEnvironmentVariable "GALATEA_PROVIDER_TEST_KEY"
                        Environment.SetEnvironmentVariable("GALATEA_PROVIDER_TEST_KEY", "fixture-token")

                        try
                            let! awaited50 =
                                serve 200 [] "application/json" responseJson (fun endpoint token ->
                                    task {
                                        let family =
                                            ProviderFixture.family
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

                                        return!
                                            (selected.turn
                                                (context ignore ignore)
                                                { original with
                                                    facts =
                                                        { original.facts with
                                                            binding = binding } }
                                                token)

                                    })

                            let outcome, (sent, _) = awaited50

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
                    }
                testCaseTask "native context-limit HTTP errors are distinct from other invalid requests"
                <| fun () ->
                    task {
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
                                let! outcome, _ =
                                    serve 400 [] "application/json" payload (fun endpoint token ->
                                        task {
                                            let config =
                                                { configuration kind with
                                                    baseUrl = endpoint }

                                            let model = ProviderFixture.create limits noMedia config

                                            return!
                                                (model.turn
                                                    (context ignore ignore)
                                                    (request (ProviderJson.dialect config))
                                                    token)

                                        })


                                match outcome with
                                | CallOutcome.Refused problem ->
                                    Expect.equal
                                        ((providerError problem).kind = ProviderErrorKind.ContextLimit)
                                        tooLarge
                                        "only native context errors ask Runtime to compact"
                                | other -> failtestf "Unexpected outcome %A" other
                        finally
                            Environment.SetEnvironmentVariable("GALATEA_PROVIDER_TEST_KEY", prior)
                    }
                testCaseTask "native error frames and failed response bodies trigger context recovery"
                <| fun () ->
                    task {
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
                                let! outcome, _ =
                                    serve 200 [] media payload (fun endpoint token ->
                                        task {
                                            let config =
                                                { configuration kind with
                                                    baseUrl = endpoint }

                                            let model = ProviderFixture.create limits noMedia config

                                            return!
                                                (model.turn
                                                    (context ignore ignore)
                                                    (request (ProviderJson.dialect config))
                                                    token)

                                        })


                                match outcome with
                                | CallOutcome.Refused problem ->
                                    Expect.equal
                                        (providerError problem).kind
                                        ProviderErrorKind.ContextLimit
                                        "transport preserves typed context pressure"
                                | other -> failtestf "Unexpected outcome %A" other
                        finally
                            Environment.SetEnvironmentVariable("GALATEA_PROVIDER_TEST_KEY", prior)
                    }
                testCaseTask "provider stream failures preserve execution evidence and retry headers"
                <| fun () ->
                    task {
                        let prior = Environment.GetEnvironmentVariable "GALATEA_PROVIDER_TEST_KEY"
                        Environment.SetEnvironmentVariable("GALATEA_PROVIDER_TEST_KEY", "fixture-token")

                        try
                            for kind, delta in
                                [ "openai-responses", """{"type":"response.output_text.delta","delta":"partial"}"""
                                  "openai-chatgpt", """{"type":"response.output_text.delta","delta":"partial"}"""
                                  "anthropic",
                                  """{"type":"content_block_start","index":0,"content_block":{"type":"text","text":""}}"""
                                  "openai-chat",
                                  """{"choices":[{"index":0,"delta":{"content":"partial"},"finish_reason":null}]}""" ] do
                                for started in [ false; true ] do
                                    let events =
                                        [ if started && kind = "anthropic" then
                                              yield
                                                  """{"type":"message_start","message":{"type":"message","content":[],"stop_reason":null}}"""
                                          if started then
                                              yield delta
                                          if started && kind = "anthropic" then
                                              yield
                                                  """{"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"partial"}}"""
                                          yield
                                              """{"type":"error","error":{"type":"overloaded_error","code":"server_error","message":"unavailable"}}""" ]

                                    let payload =
                                        events |> List.map (fun value -> "data: " + value + "\n\n") |> String.concat ""

                                    let observed = ResizeArray<ModelUsage>()
                                    let streamed = ResizeArray<TextDelta>()

                                    let! outcome, _ =
                                        serveWire
                                            kind
                                            "text/event-stream"
                                            [ "request-id", "req_partial"; "Retry-After", "7" ]
                                            payload
                                            (context streamed.Add observed.Add)


                                    let problem =
                                        match started, outcome with
                                        | true, CallOutcome.Failed problem
                                        | false, CallOutcome.Refused problem -> problem
                                        | _ -> failtestf "Unexpected %s stream outcome: %A" kind outcome

                                    Expect.equal
                                        problem.execution
                                        (if started then
                                             ExecutionEvidence.Started
                                         else
                                             ExecutionEvidence.Unknown)
                                        "only observed output proves generation"

                                    Expect.equal
                                        (streamed.Count > 0)
                                        started
                                        (kind + " fixture exercises visible partial output")

                                    Expect.all observed ((=) ModelUsage.unknown) "missing usage remains unknown"
                                    let error = providerError problem
                                    Expect.equal error.kind ProviderErrorKind.Unavailable "one shared classification"

                                    Expect.equal
                                        error.requestId
                                        (Some "req_partial")
                                        "HTTP identity survives stream errors"

                                    Expect.equal
                                        error.retryAfter
                                        (Some(TimeSpan.FromSeconds 7.))
                                        "actual provider delay survives stream errors"
                        finally
                            Environment.SetEnvironmentVariable("GALATEA_PROVIDER_TEST_KEY", prior)
                    }
                testCaseTask "Messages stream errors retain event or HTTP request IDs"
                <| fun () ->
                    task {
                        let prior = Environment.GetEnvironmentVariable "GALATEA_PROVIDER_TEST_KEY"
                        Environment.SetEnvironmentVariable("GALATEA_PROVIDER_TEST_KEY", "fixture-token")

                        try
                            for header, eventId, expected in
                                [ Some "req_http", None, "req_http"
                                  None, Some "req_event", "req_event"
                                  Some "req_http", Some "req_event", "req_event" ] do
                                let payload =
                                    "data: "
                                    + JsonSerializer.Serialize
                                        {| ``type`` = "error"
                                           request_id = eventId |> Option.toObj
                                           error =
                                            {| ``type`` = "overloaded_error"
                                               message = "Overloaded" |} |}
                                    + "\n\n"

                                let headers =
                                    header |> Option.map (fun value -> "request-id", value) |> Option.toList

                                let! outcome, _ =
                                    serve 200 headers "text/event-stream" payload (fun endpoint token ->
                                        task {
                                            let config =
                                                { configuration "anthropic" with
                                                    baseUrl = endpoint }

                                            let model = ProviderFixture.create limits noMedia config

                                            return! (model.turn (context ignore ignore) (request "messages") token)

                                        })


                                match outcome with
                                | CallOutcome.Refused problem ->
                                    let detail = Content.preview problem.detail
                                    Expect.stringContains detail ("request_id=" + expected) "request ID retained"
                                    Expect.equal (detail.Split("request_id=").Length) 2 "request ID appears once"
                                    Expect.stringContains detail "type=overloaded_error" "native error retained"

                                    Expect.equal
                                        (providerError problem).kind
                                        ProviderErrorKind.Unavailable
                                        "temporary failure stays typed"

                                    Expect.isNone (providerError problem).retryAfter "missing delay stays unknown"
                                | other -> failtestf "Unexpected stream error: %A" other
                        finally
                            Environment.SetEnvironmentVariable("GALATEA_PROVIDER_TEST_KEY", prior)
                    }

                testCaseTask "HTTP status controls retries and malformed success is a failure"
                <| fun () ->
                    task {
                        let prior = Environment.GetEnvironmentVariable "GALATEA_PROVIDER_TEST_KEY"
                        Environment.SetEnvironmentVariable("GALATEA_PROVIDER_TEST_KEY", "fixture-token")

                        try
                            for status, payload in [ 429, "{}"; 413, "{}"; 401, "{}"; 200, "{}" ] do
                                let! outcome, _ =
                                    serve
                                        status
                                        [ "Retry-After", "2" ]
                                        "application/json"
                                        payload
                                        (fun endpoint token ->
                                            task {
                                                let model =
                                                    ProviderFixture.create
                                                        limits
                                                        noMedia
                                                        { configuration "openai-responses" with
                                                            baseUrl = endpoint }

                                                return!
                                                    (model.turn (context ignore ignore) (request "responses") token)

                                            })


                                match status, outcome with
                                | 429, CallOutcome.Refused problem ->
                                    Expect.stringContains
                                        (Content.preview problem.detail)
                                        "Suggested retry delay: 2 seconds."
                                        "refusal preserves the suggested delay without scheduling work"
                                | 413, CallOutcome.Refused problem ->
                                    Expect.equal
                                        (providerError problem).kind
                                        ProviderErrorKind.RequestTooLarge
                                        "request bytes are distinct from context pressure"
                                | 401, CallOutcome.Refused _ -> ()
                                | 200, CallOutcome.Failed _ -> ()
                                | _ -> failtestf "Unexpected status mapping: %d %A" status outcome
                        finally
                            Environment.SetEnvironmentVariable("GALATEA_PROVIDER_TEST_KEY", prior)
                    } ] ]
    // These fixtures share one credential variable; unrelated tests can still run concurrently.
    |> testSequencedGroup "provider-credential-environment"
