module Galatea.App.ProviderEndToEndTests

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
    + sse """{"id":"chatcmpl_text","choices":[],"usage":{"prompt_tokens":11,"completion_tokens":7}}"""
    + sse "[DONE]"

let private chatRefusal text =
    sse (
        sprintf
            """{"id":"chatcmpl_refusal","choices":[{"index":0,"delta":{"role":"assistant","refusal":%s},"finish_reason":"stop"}],"usage":null}"""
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
        ",\"usage\":{\"input_tokens\":11,\"output_tokens\":7}"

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
        """{"type":"message_start","message":{"id":"msg_text","type":"message","role":"assistant","content":[],"stop_reason":null,"usage":{"input_tokens":11}}}"""
    + sse """{"type":"content_block_start","index":0,"content_block":{"type":"text","text":""}}"""
    + sse (
        sprintf """{"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":%s}}""" (jsonString text)
    )
    + sse """{"type":"content_block_stop","index":0}"""
    + sse
        """{"type":"message_delta","delta":{"stop_reason":"end_turn"},"usage":{"input_tokens":null,"output_tokens":7,"cache_read_input_tokens":null,"cache_creation_input_tokens":null}}"""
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
    (action: string -> ConcurrentQueue<string> -> ConcurrentQueue<string> -> unit)
    =
    let prefix = sprintf "http://localhost:%d/" (freePort ())
    use listener = new HttpListener()
    listener.Prefixes.Add prefix
    listener.Start()
    let requests = ConcurrentQueue<string>()
    let authorizations = ConcurrentQueue<string>()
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
        action (prefix.TrimEnd '/') requests authorizations
    finally
        listener.Stop()

let private withServer (script: (int * string) list) (action: string -> ConcurrentQueue<string> -> unit) =
    withCapturedServer script (fun baseUrl requests _ -> action baseUrl requests)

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

let private withWiredChatUsing createModel script assertion =
    withCapturedServer script (fun baseUrl requests authorizations ->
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
                { blobs = blobs
                  memory = memory
                  spawnModel = model
                  clock = clock
                  budget = { codeUnits = 16000 }
                  genesis = { constitution = [ Text "be exact" ] }
                  modelTimeout = TimeSpan.FromSeconds 5.0
                  reconcileTimeout = TimeSpan.FromSeconds 5.0
                  maxCadenceSteps = 100
                  providerAuthorityRevision = authority
                  providerAuthorityPayload = authorityPayload
                  toolAuthorityRevision = authority
                  toolAuthorityPayload = authorityPayload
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
              budget = { codeUnits = 16000 }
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
        OpenAiChat.create "model" baseUrl "key" responseLimit blobs None None ignore,
        AuthorityRevision "provider-e2e-authority",
        "provider-e2e-authority"

    withWiredChatUsing createModel script (fun dir memory delivered requests _ live ->
        assertion dir memory delivered requests live)

let private withWiredAnthropic script assertion =
    let createModel baseUrl blobs =
        Anthropic.create "model" baseUrl "key" responseLimit blobs 512 None ignore,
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

            let response = modelFromConfig (blobsIn ()) ignore cfg |> run
            Expect.equal (responseText response) "hello from chat" "streamed text is assembled"
            Expect.isEmpty (responseCalls response) "no tool call was emitted"
            Expect.equal response.artifact None "Chat reasoning is not replayable on this wire and is not persisted"
            Expect.equal response.termination ModelTermination.Complete "the provider reported a complete response"
            use request = JsonDocument.Parse(requests |> Seq.exactlyOne)

            Expect.isTrue
                (request.RootElement.TryGetProperty("messages") |> fst)
                "the native request body crossed HTTP"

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

            let model = modelFromConfig (blobsIn ()) ignore cfg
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
            OpenAiChat.create "model" baseUrl "key" responseLimit (blobsIn ()) None None ignore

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
            OpenAiChat.create "model" baseUrl "key" responseLimit (blobsIn ()) None None ignore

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
            OpenAiChat.create "model" baseUrl "key" responseLimit (blobsIn ()) None None ignore

        Expect.throws
            (fun () -> run model |> ignore)
            "a missing tool call at index zero cannot be compacted into a different logical response")

    let wrongChoice =
        sse
            """{"id":"chatcmpl_choice","choices":[{"index":1,"delta":{"content":"wrong choice"},"finish_reason":"stop"}],"usage":null}"""
        + sse "[DONE]"

    withServer [ 200, wrongChoice ] (fun baseUrl _ ->
        let model =
            OpenAiChat.create "model" baseUrl "key" responseLimit (blobsIn ()) None None ignore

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
                OpenAiChat.create "model" baseUrl "key" responseLimit (blobsIn ()) None None ignore

            Expect.throws
                (fun () -> run model |> ignore)
                "one stream cannot merge completions or coerce malformed semantic fields")

let ``OpenAI Responses crosses the real HTTP and SSE boundary`` () =
    withServer [ 200, responsesText "hello from responses" ] (fun baseUrl requests ->
        let model =
            OpenAiResponses.create "model" baseUrl "key" responseLimit (blobsIn ()) None None ignore

        let response = run model
        Expect.equal (responseText response) "hello from responses" "the completed response item is accepted"
        Expect.equal response.termination ModelTermination.Complete "the terminal event reported completion"
        Expect.stringContains (requests |> Seq.exactlyOne) "\"store\":false" "provider storage remains disabled")

let ``OpenAI Responses projects terminal message content in authored order`` () =
    let item =
        """{"id":"msg_mixed_content","type":"message","status":"completed","role":"assistant","content":[{"type":"output_text","text":"answer","annotations":[]},{"type":"refusal","refusal":"refusal"}]}"""

    let wire =
        responsesCreated "resp_mixed_content"
        + responsesTerminal "response.completed" "resp_mixed_content" "completed" [ item ] ""

    withServer [ 200, wire ] (fun baseUrl _ ->
        let model =
            OpenAiResponses.create "model" baseUrl "key" responseLimit (blobsIn ()) None None ignore

        Expect.equal
            (run model |> responseText)
            "answerrefusal"
            "all supported terminal message parts retain their authored order")

let ``ChatGPT subscription scopes its null terminal output compatibility`` () =
    let item =
        """{"id":"rs_subscription","type":"reasoning","status":null,"summary":[],"encrypted_content":"ENC_SUBSCRIPTION"}"""

    let wire =
        responsesCreated "resp_subscription"
        + sse
            """{"type":"response.output_item.added","output_index":0,"item":{"id":"rs_subscription","type":"reasoning","status":null,"summary":[]}}"""
        + sse (sprintf """{"type":"response.output_item.done","output_index":0,"item":%s}""" item)
        + sse
            """{"type":"response.completed","response":{"id":"resp_subscription","status":"completed","output":null}}"""

    withServer [ 200, wire ] (fun baseUrl _ ->
        let model =
            OpenAiResponses.createWithAuth
                "openai-chatgpt"
                "model"
                baseUrl
                responseLimit
                (fun () -> [ "Authorization", "Bearer subscription" ])
                "account"
                "session"
                ignore
                (blobsIn ())
                None
                None
                ignore

        let response = run model
        Expect.equal response.parts [] "opaque reasoning does not become invented visible content"

        Expect.isTrue
            (response.artifact
             |> Option.exists (fun artifact -> artifact.Contains "ENC_SUBSCRIPTION"))
            "the item.done snapshot remains stateless continuation when the subscription terminal output is null")

    withServer [ 200, wire ] (fun baseUrl _ ->
        let model =
            OpenAiResponses.create "model" baseUrl "key" responseLimit (blobsIn ()) None None ignore

        Expect.throws
            (fun () -> run model |> ignore)
            "the official API path requires the documented terminal output array")

let ``OpenAI Responses treats terminal output as authoritative without redundant finalizers`` () =
    withServer [ 200, incompleteResponsesStream "terminal value" ] (fun baseUrl _ ->
        let model =
            OpenAiResponses.create "model" baseUrl "key" responseLimit (blobsIn ()) None None ignore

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
                OpenAiResponses.create "model" baseUrl "key" responseLimit (blobsIn ()) None None ignore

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
            OpenAiResponses.create "model" baseUrl "key" responseLimit (blobsIn ()) None None ignore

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

let ``ChatGPT null terminal fallback requires complete, identity-stable item snapshots`` () =
    let item id text =
        sprintf
            """{"id":%s,"type":"message","status":"completed","role":"assistant","content":[{"type":"output_text","text":%s,"annotations":[]}]}"""
            (jsonString id)
            (jsonString text)

    let added id =
        sse (
            sprintf
                """{"type":"response.output_item.added","output_index":0,"item":{"id":%s,"type":"message","status":"in_progress","role":"assistant","content":[]}}"""
                (jsonString id)
        )

    let doneAt index value =
        sse (sprintf """{"type":"response.output_item.done","output_index":%d,"item":%s}""" index value)

    let terminal responseId =
        sse (
            sprintf
                """{"type":"response.completed","response":{"id":%s,"status":"completed","output":null}}"""
                (jsonString responseId)
        )

    let incompleteActivity =
        responsesCreated "resp_incomplete_activity"
        + added "msg_incomplete"
        + sse
            """{"type":"response.output_text.delta","item_id":"msg_incomplete","output_index":0,"content_index":0,"delta":"partial"}"""
        + terminal "resp_incomplete_activity"

    let duplicateDone =
        let value = item "msg_duplicate_done" "done"

        responsesCreated "resp_duplicate_done"
        + added "msg_duplicate_done"
        + doneAt 0 value
        + doneAt 0 value
        + terminal "resp_duplicate_done"

    let changedIdentity =
        responsesCreated "resp_changed_identity"
        + added "msg_original"
        + doneAt 0 (item "msg_changed" "done")
        + terminal "resp_changed_identity"

    let sparseDone =
        responsesCreated "resp_sparse"
        + doneAt 1 (item "msg_sparse" "done")
        + terminal "resp_sparse"

    let malformedDone =
        responsesCreated "resp_malformed_done"
        + sse """{"type":"response.output_item.done","output_index":0}"""
        + terminal "resp_malformed_done"

    let droppedPhase =
        responsesCreated "resp_dropped_phase"
        + sse
            """{"type":"response.output_item.added","output_index":0,"item":{"id":"msg_phase","type":"message","status":"in_progress","role":"assistant","phase":"commentary","content":[]}}"""
        + doneAt 0 (item "msg_phase" "done")
        + terminal "resp_dropped_phase"

    let droppedDirectCaller =
        responsesCreated "resp_dropped_direct_caller"
        + sse
            """{"type":"response.output_item.added","output_index":0,"item":{"id":"fc_direct","type":"function_call","status":"in_progress","call_id":"call_direct","name":"run","arguments":"","caller":{"type":"direct"}}}"""
        + doneAt
            0
            """{"type":"function_call","status":"completed","call_id":"call_direct","name":"run","arguments":"{}"}"""
        + terminal "resp_dropped_direct_caller"

    let changedFunctionName =
        responsesCreated "resp_changed_function_name"
        + sse
            """{"type":"response.output_item.added","output_index":0,"item":{"id":"fc_name","type":"function_call","status":"in_progress","call_id":"call_name","name":"remember","arguments":""}}"""
        + doneAt
            0
            """{"id":"fc_name","type":"function_call","status":"completed","call_id":"call_name","name":"wake","arguments":"{\"at\":123}"}"""
        + terminal "resp_changed_function_name"

    for name, wire in
        [ "unfinished output activity", incompleteActivity
          "duplicate done index", duplicateDone
          "changed item identity", changedIdentity
          "sparse done indexes", sparseDone
          "malformed done snapshot", malformedDone
          "dropped message phase", droppedPhase
          "dropped direct caller and item id", droppedDirectCaller
          "changed function name", changedFunctionName ] do
        withServer [ 200, wire ] (fun baseUrl _ ->
            let model =
                OpenAiResponses.createWithAuth
                    "openai-chatgpt"
                    "model"
                    baseUrl
                    responseLimit
                    (fun () -> [ "Authorization", "Bearer subscription" ])
                    "account"
                    "session"
                    ignore
                    (blobsIn ())
                    None
                    None
                    ignore

            Expect.throws
                (fun () -> run model |> ignore)
                ("ChatGPT null output cannot erase incomplete fallback state: " + name))

let ``changed ChatGPT fallback function identity commits no Reply or tool effect`` () =
    let wire =
        responsesCreated "resp_changed_effect_name"
        + sse
            """{"type":"response.output_item.added","output_index":0,"item":{"id":"fc_effect_name","type":"function_call","status":"in_progress","call_id":"call_effect_name","name":"remember","arguments":""}}"""
        + sse
            """{"type":"response.output_item.done","output_index":0,"item":{"id":"fc_effect_name","type":"function_call","status":"completed","call_id":"call_effect_name","name":"wake","arguments":"{\"at\":123}"}}"""
        + sse
            """{"type":"response.completed","response":{"id":"resp_changed_effect_name","status":"completed","output":null}}"""

    let createModel baseUrl blobs =
        OpenAiResponses.createWithAuth
            "openai-chatgpt"
            "model"
            baseUrl
            responseLimit
            (fun () -> [ "Authorization", "Bearer subscription" ])
            "account"
            "session"
            ignore
            blobs
            None
            None
            ignore,
        AuthorityRevision "provider-e2e-authority",
        "provider-e2e-authority"

    withWiredChatUsing createModel [ 200, wire ] (fun dir memory delivered requests _ live ->
        Expect.equal requests.Count 1 "the malformed fallback is rejected in its original model attempt"
        Expect.isEmpty (memory.readAll().Result) "the changed function identity executes no memory effect"
        Expect.isEmpty (Store.readWakes dir) "the changed function identity executes no wake effect"
        Expect.isEmpty delivered "the malformed fallback delivers no output"
        Expect.equal live.block OperationalBlock.ModelPaused "the still-due model step is paused"

        Expect.equal
            (semanticRecordsAfter dir (SemanticSeq 0L) |> List.map _.event)
            [ Input(Principal "tester", [ Text "remember this" ]) ]
            "the malformed fallback commits no Reply"

        match (modelAttemptRecords dir |> List.exactlyOne).progress with
        | ModelAttemptProgress.Failed _ -> ()
        | progress -> failwithf "expected an operational model failure, got %A" progress)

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
                OpenAiResponses.create "model" baseUrl "key" responseLimit (blobsIn ()) None None ignore

            Expect.throws
                (fun () -> run model |> ignore)
                "the adapter cannot erase namespace or program-caller attribution before dispatch")

let ``Anthropic crosses the real HTTP and SSE boundary`` () =
    withServer [ 200, anthropicText "hello from anthropic" ] (fun baseUrl requests ->
        let usage = ref ""

        let model =
            Anthropic.create "model" baseUrl "key" responseLimit (blobsIn ()) 512 None (fun value ->
                usage.Value <- value)

        let response = run model
        Expect.equal (responseText response) "hello from anthropic" "content block deltas are assembled"
        Expect.equal response.termination ModelTermination.Complete "the stop reason reported completion"
        Expect.equal usage.Value "in=11 out=7" "nullable cumulative fields retain prior usage totals"
        Expect.stringContains (requests |> Seq.exactlyOne) "\"max_tokens\":512" "the native request body crossed HTTP")

let ``Anthropic preserves native continuation blocks with direct tool attribution`` () =
    withServer [ 200, anthropicThinkingTool ] (fun baseUrl _ ->
        let model =
            Anthropic.create "model" baseUrl "key" responseLimit (blobsIn ()) 512 None ignore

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
            Anthropic.create "model" baseUrl "key" responseLimit (blobsIn ()) 512 None ignore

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
                Anthropic.create "model" baseUrl "key" responseLimit (blobsIn ()) 512 None ignore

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
                Anthropic.create "model" baseUrl "key" responseLimit (blobsIn ()) 512 None ignore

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
                Anthropic.create "model" baseUrl "key" responseLimit (blobsIn ()) 512 None ignore

            Expect.throws
                (fun () -> run model |> ignore)
                ("contradictory Anthropic stop fields cannot be accepted: " + name))

let ``Anthropic surfaces refusal details and never returns partial output`` () =
    for wire in [ anthropicRefusal; anthropicPartialRefusal ] do
        withServer [ 200, wire ] (fun baseUrl _ ->
            let model =
                Anthropic.create "model" baseUrl "key" responseLimit (blobsIn ()) 512 None ignore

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
            Anthropic.create "model" baseUrl "key" responseLimit (blobsIn ()) 512 None ignore

        Expect.throws (fun () -> run model |> ignore) "the stream cannot invent a content block around an orphan delta")

let ``Anthropic rejects content blocks after the message delta phase starts`` () =
    withServer [ 200, anthropicBlockAfterMessageDelta ] (fun baseUrl _ ->
        let model =
            Anthropic.create "model" baseUrl "key" responseLimit (blobsIn ()) 512 None ignore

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
                Anthropic.create "model" baseUrl "key" responseLimit (blobsIn ()) 512 None ignore

            Expect.throws
                (fun () -> run model |> ignore)
                "tool_use blocks and the terminal stop reason must describe the same response")

let ``OpenAI Chat preserves length termination evidence`` () =
    withServer [ 200, chatOutputLimit "partial chat answer" ] (fun baseUrl _ ->
        let model =
            OpenAiChat.create "model" baseUrl "key" responseLimit (blobsIn ()) None None ignore

        Expect.equal (run model).termination ModelTermination.OutputLimit "length is not stop")

let ``Responses preserves max-output termination evidence`` () =
    withServer [ 200, responsesOutputLimit "partial responses answer" ] (fun baseUrl _ ->
        let model =
            OpenAiResponses.create "model" baseUrl "key" responseLimit (blobsIn ()) None None ignore

        Expect.equal (run model).termination ModelTermination.OutputLimit "incomplete is not completed")

let ``Anthropic preserves max-token termination evidence`` () =
    withServer [ 200, anthropicTruncated "max_tokens" "partial anthropic answer" ] (fun baseUrl _ ->
        let model =
            Anthropic.create "model" baseUrl "key" responseLimit (blobsIn ()) 512 None ignore

        Expect.equal (run model).termination ModelTermination.OutputLimit "max_tokens is not end_turn")

let ``Anthropic preserves context-window termination evidence`` () =
    withServer [ 200, anthropicTruncated "model_context_window_exceeded" "partial anthropic answer" ] (fun baseUrl _ ->
        let model =
            Anthropic.create "model" baseUrl "key" responseLimit (blobsIn ()) 512 None ignore

        Expect.equal
            (run model).termination
            ModelTermination.OutputLimit
            "a context-window cut is a truncated reply, not completion")

let ``provider SSE fails when the configured HTTP byte budget is crossed`` () =
    withServer [ 200, chatText (String.replicate 512 "x") ] (fun baseUrl _ ->
        let model =
            OpenAiChat.create "model" baseUrl "key" 128 (blobsIn ()) None None ignore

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
            OpenAiChat.create "model" baseUrl "key" responseLimit (blobsIn ()) None None ignore

        Expect.throws
            (fun () -> run model |> ignore)
            "an ambiguous provider failure must return to the runtime attempt policy"

        Expect.equal requests.Count 1 "the adapter must not redispatch without provider idempotency proof")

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

            let raw = modelFromConfig blobs ignore cfg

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
              "e2e"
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
                    "OpenAI Responses projects terminal message content in authored order"
                    ``OpenAI Responses projects terminal message content in authored order``
                testCase
                    "ChatGPT subscription scopes its null terminal output compatibility"
                    ``ChatGPT subscription scopes its null terminal output compatibility``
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
                    "ChatGPT null terminal fallback requires complete, identity-stable item snapshots"
                    ``ChatGPT null terminal fallback requires complete, identity-stable item snapshots``
                testCase
                    "changed ChatGPT fallback function identity commits no Reply or tool effect"
                    ``changed ChatGPT fallback function identity commits no Reply or tool effect``
                testCase
                    "OpenAI Responses rejects unsupported terminal function attribution"
                    ``OpenAI Responses rejects unsupported terminal function attribution``
                testCase
                    "Anthropic crosses the real HTTP and SSE boundary"
                    ``Anthropic crosses the real HTTP and SSE boundary``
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
                    "Anthropic attribution and signature failures commit no Reply or tool effect"
                    ``Anthropic attribution and signature failures commit no Reply or tool effect``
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
