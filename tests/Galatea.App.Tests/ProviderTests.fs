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
    let source =
        if kind |> ProviderKind.parse |> ok |> ProviderKind.isCodex then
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

    Config.parse source |> ok |> _.model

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
      conversation = [ TranscriptItem.Input(source, body "calculate") ]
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

    conformanceCases
    @ [ "openai-chatgpt", "responses", marker, payload
        "openai-chatgpt-lite", "responses", marker, payload ]

let private sharedMalformedCases =
    let _, _, payload = List.head malformedCases

    malformedCases
    @ [ "openai-chatgpt", "responses", payload
        "openai-chatgpt-lite", "responses", payload ]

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

let private codexAuth =
    let claims =
        "{\"https://api.openai.com/auth\":{\"chatgpt_user_id\":\"fixture-user\",\"chatgpt_plan_type\":\"plus\"}}"

    let token =
        "header."
        + Convert.ToBase64String(Encoding.UTF8.GetBytes claims).TrimEnd('=').Replace('+', '-').Replace('/', '_')
        + ".signature"

    JsonSerializer.Serialize
        {| auth_mode = "chatgpt"
           last_refresh = DateTimeOffset.UtcNow.ToString("O")
           tokens =
            {| id_token = token
               access_token = "fixture-access"
               refresh_token = "fixture-refresh"
               account_id = "fixture-account" |} |}

let private serveCodex status (headers: (string * string) list) responseBody kind action =
    let authPath =
        Path.Combine(Path.GetTempPath(), "galatea-auth-" + Guid.NewGuid().ToString("N") + ".json")

    File.WriteAllText(authPath, codexAuth)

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
                let! upgrade = listener.GetContextAsync().WaitAsync deadline.Token

                Expect.equal
                    (upgrade.Request.RawUrl |> Option.ofObj |> Option.defaultValue "")
                    "/responses"
                    "Codex WebSocket endpoint"

                upgrade.Response.StatusCode <- 426
                upgrade.Response.Close()
                let! incoming = listener.GetContextAsync().WaitAsync deadline.Token
                Expect.equal incoming.Request.HttpMethod "POST" "Codex fallback request"

                let liteHeader = incoming.Request.Headers["x-openai-internal-codex-responses-lite"]

                Expect.equal
                    (liteHeader |> Option.ofObj)
                    (if kind = "openai-chatgpt-lite" then Some "true" else None)
                    "Codex Lite header follows the selected kind"

                Expect.equal
                    (incoming.Request.Headers["Content-Encoding"] |> Option.ofObj)
                    (Some "zstd")
                    "Codex fallback request is compressed"

                use compressed = new MemoryStream()
                do! incoming.Request.InputStream.CopyToAsync(compressed, deadline.Token)
                use decompressor = new ZstdSharp.Decompressor()

                let decompressed =
                    decompressor.Unwrap(ReadOnlySpan<byte>(compressed.ToArray())).ToArray()

                let payload = Encoding.UTF8.GetString decompressed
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

        let value = action endpoint authPath deadline.Token
        value, server.GetAwaiter().GetResult()
    finally
        File.Delete authPath

let private serveAdapter status headers payload (config: ProviderConfiguration) (turn: TurnRequest) observe =
    if ProviderKind.isCodex config.kind then
        serveCodex status headers payload (ProviderKind.name config.kind) (fun endpoint authPath token ->
            let selected =
                { config with
                    baseUrl = endpoint
                    authFile = Some authPath }

            let model = ProviderFactory.create limits noMedia selected

            model.turn (context ignore observe) turn token
            |> fun work -> work.GetAwaiter().GetResult())
    else
        serve status headers "application/json" payload (fun endpoint token ->
            let model = ProviderFactory.create limits noMedia { config with baseUrl = endpoint }

            model.turn (context ignore observe) turn token
            |> fun work -> work.GetAwaiter().GetResult())

let private invoke (config: ProviderConfiguration) (turn: TurnRequest) payload =
    let observed = ResizeArray<ModelUsage>()
    let outcome, (sent, path) = serveAdapter 200 [] payload config turn observed.Add

    outcome, sent, (path |> Option.ofObj |> Option.defaultValue ""), List.ofSeq observed

let private nativePairs kind sent =
    let wire = json sent

    match kind with
    | "openai-responses"
    | "openai-chatgpt"
    | "openai-chatgpt-lite" ->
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
              [ testCase "response structure errors become Failed while null usage remains unknown"
                <| fun () ->
                    let check decode kind dialect payload =
                        ProviderHttp.captureOutcome limits CancellationToken.None (fun () ->
                            task { return decode limits (configuration kind) (request dialect) (json payload) })
                        |> fun task -> task.GetAwaiter().GetResult()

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
                            match check decode kind dialect payload with
                            | CallOutcome.Failed _ -> ()
                            | outcome -> failtestf "%s accepted malformed structure: %A" kind outcome

                        let response = check decode kind dialect valid |> returned
                        Expect.equal response.usage ModelUsage.unknown "null usage stays unknown"
                        Expect.isNonEmpty response.items "valid content is preserved"
                testCase "malformed stream objects and indexes become Failed"
                <| fun () ->
                    let start =
                        """{"type":"message_start","message":{"content":[],"stop_reason":null}}"""

                    for kind, events in
                        [ "chat", [ """{"choices":[{"index":"0","delta":{}}]}""" ]
                          "chat", [ """{"choices":[{"index":2147483648,"delta":{}}]}""" ]
                          "chat", [ """{"choices":[{"index":0,"delta":42}]}""" ]
                          "messages", [ """{"type":"message_start","message":42}""" ]
                          "messages", [ start; """{"type":"content_block_start","content_block":{"type":"text"}}""" ]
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
                                    .Stream(limits, configuration "openai-chat", request kind, context ignore ignore)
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

                        let outcome =
                            ProviderHttp.captureOutcome limits CancellationToken.None (fun () ->
                                task {
                                    events |> List.iter (fun event -> receive event |> ignore)

                                    return
                                        { items = []
                                          envelope = None
                                          visibleReasoning = None
                                          stopReason = StopReason.Natural
                                          usage = ModelUsage.unknown }
                                })
                            |> fun task -> task.GetAwaiter().GetResult()

                        match outcome with
                        | CallOutcome.Failed _ -> ()
                        | other -> failtestf "%s accepted malformed events: %A" kind other
                testCase "configured provider kinds preserve names, dialects, defaults, and credential sources"
                <| fun () ->
                    for name, expectedKind, dialect, endpoint, apiKey in
                        [ "stub", ProviderKind.Stub, "stub", "https://api.openai.com/v1", false
                          "openai-responses", ProviderKind.Responses, "responses", "https://api.openai.com/v1", true
                          "openai-chat", ProviderKind.Chat, "chat", "https://api.openai.com/v1", true
                          "anthropic", ProviderKind.Anthropic, "messages", "https://api.anthropic.com/v1", true
                          "openai-chatgpt",
                          ProviderKind.ChatGpt,
                          "responses",
                          "https://chatgpt.com/backend-api/codex",
                          false
                          "openai-chatgpt-lite",
                          ProviderKind.ChatGptLite,
                          "responses",
                          "https://chatgpt.com/backend-api/codex",
                          false ] do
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
                        Expect.equal (ProviderKind.name configured.kind) name (name + " preserves its JSON name")
                        Expect.equal (ProviderJson.dialect configured) dialect (name + " selects its native dialect")
                        Expect.equal configured.baseUrl endpoint (name + " keeps its default endpoint")

                        Expect.equal
                            configured.keyEnvironment
                            (if apiKey then Some "GALATEA_PROVIDER_TEST_KEY" else None)
                            (name + " preserves the API credential source")

                        Expect.equal
                            configured.authFile
                            (if name = "openai-chatgpt" || name = "openai-chatgpt-lite" then
                                 Some(CodexAuth.defaultAuthPath ())
                             else
                                 None)
                            (name + " preserves the Codex credential source")

                        let chat = name = "openai-chat"
                        let reasoning = name <> "stub" && not chat
                        Expect.equal configured.capabilities.parallelTools (not chat) (name + " parallel tools")
                        Expect.equal configured.capabilities.strictSchema (not chat) (name + " strict schema")

                        Expect.equal
                            configured.capabilities.reasoningReplay
                            (if reasoning then
                                 ReasoningReplay.SameModel
                             else
                                 ReasoningReplay.None)
                            (name + " reasoning replay")

                        Expect.equal
                            configured.capabilities.reasoningSummary
                            (if reasoning then Some "summary" else None)
                            (name + " reasoning summary")

                testCase "unknown provider names and incompatible credential bindings are rejected"
                <| fun () ->
                    for name in [ "unknown"; "OPENAI-RESPONSES"; "" ] do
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
                          """{"model":{"kind":"openai-chatgpt-lite","model":"fixture","key_env":"UNUSED"}}"""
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
                                        reasoningSummary = Some "display_reasoning" } }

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
                                        reasoningSummary = Some "reasoning_content" } }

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
                                    reasoningSummary = Some "reasoning_content" } }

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
                                    reasoningSummary = Some "display_reasoning" } }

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
                testCase "native temporary errors retry while invalid responses remain failures"
                <| fun () ->
                    let outcome raw =
                        ProviderHttp.captureOutcome limits CancellationToken.None (fun () ->
                            ProviderHttp.checkResponseError (json raw)

                            Task.FromResult
                                { items = []
                                  envelope = None
                                  visibleReasoning = None
                                  stopReason = StopReason.Natural
                                  usage = ModelUsage.unknown })
                        |> fun pending -> pending.GetAwaiter().GetResult()

                    for raw in
                        [ """{"type":"error","error":{"type":"overloaded_error","message":"Overloaded"}}"""
                          """{"type":"error","error":{"type":"rate_limit_error","message":"Rate limited"}}"""
                          """{"type":"error","error":{"type":"api_error","message":"Internal failure"}}"""
                          """{"type":"response.failed","response":{"error":{"code":"rate_limit_exceeded","message":"Rate limited"}}}"""
                          """{"type":"error","status":503,"error":{"message":"Unavailable"}}""" ] do
                        match outcome raw with
                        | CallOutcome.RetryAt(Instant due, _) ->
                            Expect.isGreaterThan
                                due
                                (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())
                                "temporary native failure is delayed"
                        | other -> failtestf "Expected retry, got %A" other

                    match
                        outcome """{"type":"error","error":{"type":"invalid_request_error","message":"invalid"}}"""
                    with
                    | CallOutcome.Failed _ -> ()
                    | other -> failtestf "Unknown provider error must not become retryable: %A" other
                testCase "Responses cache keys fit the API limit and remain stable within a session"
                <| fun () ->
                    for kind in [ "openai-responses"; "openai-chatgpt"; "openai-chatgpt-lite" ] do
                        let cacheKey (input: TurnRequest) =
                            use payload =
                                JsonDocument.Parse(
                                    ResponsesCodec.render (configuration kind) (noMedia input.session) input
                                )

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
                                    session = SessionId.derive [ "another-session" ] |> ok })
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
                            Expect.stringContains (Content.preview (problem.detail)) "binding" "mismatch is explicit"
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
                testCase "Responses replays complete native messages and accounts for cache writes"
                <| fun () ->
                    let raw =
                        """{"status":"completed","output":[{"type":"reasoning","id":"rs_a","encrypted_content":"opaque","summary":[]},{"type":"message","id":"msg_a","role":"assistant","phase":"commentary","status":"completed","content":[{"type":"output_text","text":"Checking ","annotations":[]},{"type":"output_text","text":"the file.","annotations":[]}]},{"type":"function_call","id":"fc_a","call_id":"native-call","name":"sum","arguments":"{\"value\":42}","status":"completed"},{"type":"message","id":"msg_b","role":"assistant","phase":"final_answer","status":"completed","content":[{"type":"refusal","refusal":"Cannot continue."}]}],"usage":{"input_tokens":1200,"output_tokens":10,"input_tokens_details":{"cached_tokens":1000,"cache_write_tokens":200}}}"""

                    for kind in [ "openai-responses"; "openai-chatgpt"; "openai-chatgpt-lite" ] do
                        let config = configuration kind
                        let first = request "responses"
                        let decoded = ResponsesCodec.decode limits config first (json raw)
                        let following = next first decoded
                        let original = (json raw).GetProperty("output").EnumerateArray() |> Seq.toList

                        let replay cfg (req: TurnRequest) =
                            let wire = ResponsesCodec.render cfg (noMedia req.session) req |> json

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
                                  prefixDigest = "changed-prefix" }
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
                                (List.tail original |> List.map normalized)
                                "prefix changes, disabled replay and removed predecessors retain each native message and call once"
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
                        Expect.stringContains detail "max_model_envelope_bytes" "omission is reported explicitly"
                    | other -> failtestf "Unexpected admissions %A" other
                testCase "Responses Lite moves its stable prefix into developer input items"
                <| fun () ->
                    let config = configuration "openai-chatgpt-lite"
                    let first = request "responses"

                    let render (req: TurnRequest) =
                        ResponsesCodec.render config (noMedia req.session) req |> json

                    let wire = render first
                    let input = wire.GetProperty("input")
                    Expect.equal (wire.GetProperty("instructions").GetString()) "" "no duplicate top-level instructions"
                    Expect.isFalse (wire.TryGetProperty "tools" |> fst) "no duplicate top-level tools"

                    Expect.equal
                        (input.[0].GetProperty("type").GetString())
                        "additional_tools"
                        "tools are a developer item"

                    Expect.equal (input.[0].GetProperty("role").GetString()) "developer" "tool declaration authority"
                    Expect.equal (input.[0].GetProperty("tools").GetArrayLength()) 1 "exact offered declarations"

                    Expect.equal
                        (input.[1].GetProperty("content").[0].GetProperty("text").GetString())
                        "instructions"
                        "developer instructions"

                    Expect.isFalse (wire.GetProperty("parallel_tool_calls").GetBoolean()) "Lite protocol preference"

                    Expect.equal
                        (wire.GetProperty("reasoning").GetProperty("context").GetString())
                        "all_turns"
                        "Lite persisted reasoning"

                    let following =
                        render
                            { first with
                                conversation = first.conversation @ [ TranscriptItem.Input(source, body "continue") ] }

                    for index in [ 0; 1 ] do
                        Expect.equal
                            (following.GetProperty("input").[index].GetRawText())
                            (input.[index].GetRawText())
                            "stable prefix identity"
                testCase "Responses assembles done items with metadata-only terminal events"
                <| fun () ->
                    for kind in [ "openai-responses"; "openai-chatgpt"; "openai-chatgpt-lite" ] do
                        let observed = ResizeArray<ModelUsage>()

                        let stream =
                            ResponsesCodec.Stream(
                                limits,
                                configuration kind,
                                request "responses",
                                context ignore observed.Add
                            )

                        stream.Receive
                            """{"type":"response.output_item.done","item":{"type":"function_call","id":"fc_a","call_id":"native-call","name":"sum","arguments":"{\"value\":42}"}}"""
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

                    let compacted =
                        MessagesCodec.render
                            configuration
                            (noMedia request.session)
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
                        "a cut invalidates signed thinking even when the prefix is unchanged"

                    let blocks =
                        compacted.GetProperty("messages").EnumerateArray()
                        |> Seq.collect (fun message -> message.GetProperty("content").EnumerateArray())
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
              [ testCase "HTTP success with malformed provider structure returns Failed"
                <| fun () ->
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
                            let outcome, _, _, _ = invoke (configuration kind) (request dialect) payload

                            match outcome with
                            | CallOutcome.Failed _ -> ()
                            | other -> failtestf "%s malformed HTTP body produced %A" kind other
                    finally
                        Environment.SetEnvironmentVariable("GALATEA_PROVIDER_TEST_KEY", prior)
                testCase "Responses JSON and SSE content-filter stops observe usage and retain completed output"
                <| fun () ->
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

                            let outcome, _ =
                                serve 200 [] contentType payload (fun endpoint cancellation ->
                                    let adapter =
                                        ProviderFactory.create
                                            limits
                                            noMedia
                                            { configuration "openai-responses" with
                                                baseUrl = endpoint }

                                    adapter.turn (context ignore observed.Add) (request "responses") cancellation
                                    |> fun work -> work.GetAwaiter().GetResult())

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
                testCase "shared HTTP conformance replays native pairs and handles prefix and compaction cuts"
                <| fun () ->
                    let prior = Environment.GetEnvironmentVariable "GALATEA_PROVIDER_TEST_KEY"
                    Environment.SetEnvironmentVariable("GALATEA_PROVIDER_TEST_KEY", "fixture-token")

                    try
                        for kind, dialect, marker, payload in sharedConformanceCases do
                            let config = conformanceConfiguration kind
                            let first = request dialect
                            let outcome, _, path, observed = invoke config first payload
                            let response = returned outcome

                            let endpoint =
                                if kind = "anthropic" then "/messages"
                                elif kind = "openai-chat" then "/chat/completions"
                                else "/responses"

                            Expect.stringContains path endpoint "dialect endpoint"
                            Expect.equal response.usage.inputTokens (Some 20L) (kind + " total input usage")
                            Expect.equal response.usage.outputTokens (Some 8L) (kind + " output usage")
                            Expect.equal response.usage.cacheReadTokens (Some 10L) (kind + " cache read usage")
                            Expect.equal observed [ response.usage ] (kind + " usage reaches Attempt observer")
                            Expect.isSome response.envelope (kind + " retains native continuity")

                            let following = pairedTurn first response
                            let second, sent, _, _ = invoke config following payload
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
                                elif kind = "openai-chatgpt-lite" then
                                    wire
                                        .GetProperty("input")
                                        .[1].GetProperty("content")
                                        .[0].GetProperty("text")
                                        .GetString()
                                else
                                    wire.GetProperty("instructions").GetString()

                            Expect.equal prefix "instructions" (kind + " prefix stays stable across turns")
                            Expect.stringContains sent "continue" (kind + " trailing guidance survives")

                            let changed =
                                { following with
                                    prefix = body "revised instructions"
                                    prefixDigest = "revised-prefix" }

                            let _, changedWire, _, _ = invoke config changed payload

                            Expect.isFalse
                                (changedWire.Contains(marker, StringComparison.Ordinal))
                                (kind + " changed prefix drops continuity")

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

                            let _, cutWire, _, _ = invoke config compacted payload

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
                testCase "shared HTTP conformance admits valid siblings around duplicate and partial calls"
                <| fun () ->
                    let prior = Environment.GetEnvironmentVariable "GALATEA_PROVIDER_TEST_KEY"
                    Environment.SetEnvironmentVariable("GALATEA_PROVIDER_TEST_KEY", "fixture-token")

                    try
                        for kind, dialect, payload in sharedMalformedCases do
                            let config = conformanceConfiguration kind
                            let turn = request dialect
                            let outcome, _, _, observed = invoke config turn payload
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
                testCase "shared HTTP conformance maps retryable statuses for every dialect"
                <| fun () ->
                    let prior = Environment.GetEnvironmentVariable "GALATEA_PROVIDER_TEST_KEY"
                    Environment.SetEnvironmentVariable("GALATEA_PROVIDER_TEST_KEY", "fixture-token")

                    try
                        for kind, dialect, _, _ in sharedConformanceCases do
                            for status in [ 408; 425; 429; 503 ] do
                                let outcome, _ =
                                    serveAdapter
                                        status
                                        [ "Retry-After", "2" ]
                                        "{}"
                                        (conformanceConfiguration kind)
                                        (request dialect)
                                        ignore

                                match outcome with
                                | CallOutcome.RetryAt(Instant due, _) ->
                                    Expect.isGreaterThan
                                        due
                                        (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())
                                        (kind + " retry respects Retry-After on HTTP " + string status)
                                | other -> failtestf "%s HTTP %d should retry, got %A" kind status other
                    finally
                        Environment.SetEnvironmentVariable("GALATEA_PROVIDER_TEST_KEY", prior)
                testCase "native adapters send real HTTP requests and decode SSE or JSON"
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
                                    (problem.kind = ProblemKind.TooLarge)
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
                                    (problem.kind)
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
                                Expect.equal (problem.kind) ProblemKind.TooLarge "context pressure is typed"
                            | 401, CallOutcome.Refused _ -> ()
                            | 200, CallOutcome.Failed _ -> ()
                            | _ -> failtestf "Unexpected status mapping: %d %A" status outcome
                    finally
                        Environment.SetEnvironmentVariable("GALATEA_PROVIDER_TEST_KEY", prior) ] ]
