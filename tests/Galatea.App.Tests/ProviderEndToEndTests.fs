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
            """{"choices":[{"delta":{"reasoning_content":"not replayable on this wire","content":%s},"finish_reason":"stop"}]}"""
            (jsonString text)
    )
    + sse """{"choices":[],"usage":{"prompt_tokens":11,"completion_tokens":7}}"""
    + sse "[DONE]"

let private chatTool name args =
    sse (
        sprintf
            """{"choices":[{"delta":{"tool_calls":[{"index":0,"function":{"name":%s,"arguments":%s}}]},"finish_reason":"tool_calls"}]}"""
            (jsonString name)
            (jsonString args)
    )
    + sse "[DONE]"

let private chatOutputLimit text =
    sse (sprintf """{"choices":[{"delta":{"content":%s},"finish_reason":"length"}]}""" (jsonString text))
    + sse "[DONE]"

let private responsesText text =
    sse (sprintf """{"type":"response.output_text.delta","delta":%s}""" (jsonString text))
    + sse (
        sprintf
            """{"type":"response.output_item.done","item":{"type":"message","role":"assistant","content":[{"type":"output_text","text":%s}]}}"""
            (jsonString text)
    )
    + sse """{"type":"response.completed","response":{"usage":{"input_tokens":11,"output_tokens":7}}}"""

let private anthropicText text =
    sse """{"type":"message_start","message":{"usage":{"input_tokens":11}}}"""
    + sse """{"type":"content_block_start","index":0,"content_block":{"type":"text"}}"""
    + sse (
        sprintf """{"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":%s}}""" (jsonString text)
    )
    + sse """{"type":"content_block_stop","index":0}"""
    + sse """{"type":"message_delta","delta":{"stop_reason":"end_turn"},"usage":{"output_tokens":7}}"""
    + sse """{"type":"message_stop"}"""

let private responsesOutputLimit text =
    sse (sprintf """{"type":"response.output_text.delta","delta":%s}""" (jsonString text))
    + sse (
        sprintf
            """{"type":"response.incomplete","response":{"output":[{"type":"message","role":"assistant","content":[{"type":"output_text","text":%s}]}],"incomplete_details":{"reason":"max_output_tokens"}}}"""
            (jsonString text)
    )

let private anthropicTruncated reason text =
    sse """{"type":"message_start","message":{"usage":{"input_tokens":11}}}"""
    + sse """{"type":"content_block_start","index":0,"content_block":{"type":"text"}}"""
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
        OpenAiChat.create "model" baseUrl "key" responseLimit blobs None ignore,
        AuthorityRevision "provider-e2e-authority",
        "provider-e2e-authority"

    withWiredChatUsing createModel script (fun dir memory delivered requests _ live ->
        assertion dir memory delivered requests live)

let ``OpenAI Chat crosses the real HTTP and SSE boundary`` () =
    withServer [ 200, chatText "hello from chat" ] (fun baseUrl requests ->
        let model =
            OpenAiChat.create "model" baseUrl "key" responseLimit (blobsIn ()) None ignore

        let response = run model
        Expect.equal (responseText response) "hello from chat" "streamed text is assembled"
        Expect.isEmpty (responseCalls response) "no tool call was emitted"
        Expect.equal response.artifact None "Chat reasoning is not replayable on this wire and is not persisted"
        Expect.equal response.termination ModelTermination.Complete "the provider reported a complete response"
        Expect.stringContains (requests |> Seq.exactlyOne) "\"messages\"" "the native request body crossed HTTP")

let ``OpenAI Chat uses native content-before-calls order independent of SSE chunk arrival`` () =
    let wire =
        sse """{"choices":[{"delta":{"tool_calls":[{"index":0,"function":{"name":"run","arguments":"{}"}}]}}]}"""
        + sse """{"choices":[{"delta":{"content":"content"},"finish_reason":"tool_calls"}]}"""
        + sse "[DONE]"

    withServer [ 200, wire ] (fun baseUrl _ ->
        let model =
            OpenAiChat.create "model" baseUrl "key" responseLimit (blobsIn ()) None ignore

        match (run model).parts with
        | [ ModelContent(Text "content"); ModelToolCall call ] ->
            Expect.equal call.tool (ToolName "run") "Chat's separate tool_calls field follows assistant content"
        | parts -> failtestf "unexpected OpenAI Chat logical order: %A" parts)

let ``OpenAI Responses crosses the real HTTP and SSE boundary`` () =
    withServer [ 200, responsesText "hello from responses" ] (fun baseUrl requests ->
        let model =
            OpenAiResponses.create "model" baseUrl "key" responseLimit (blobsIn ()) None None ignore

        let response = run model
        Expect.equal (responseText response) "hello from responses" "the completed response item is accepted"
        Expect.equal response.termination ModelTermination.Complete "the terminal event reported completion"
        Expect.stringContains (requests |> Seq.exactlyOne) "\"store\":false" "provider storage remains disabled")

let ``Anthropic crosses the real HTTP and SSE boundary`` () =
    withServer [ 200, anthropicText "hello from anthropic" ] (fun baseUrl requests ->
        let model =
            Anthropic.create "model" baseUrl "key" responseLimit (blobsIn ()) 512 None ignore

        let response = run model
        Expect.equal (responseText response) "hello from anthropic" "content block deltas are assembled"
        Expect.equal response.termination ModelTermination.Complete "the stop reason reported completion"
        Expect.stringContains (requests |> Seq.exactlyOne) "\"max_tokens\":512" "the native request body crossed HTTP")

let ``OpenAI Chat preserves length termination evidence`` () =
    withServer [ 200, chatOutputLimit "partial chat answer" ] (fun baseUrl _ ->
        let model =
            OpenAiChat.create "model" baseUrl "key" responseLimit (blobsIn ()) None ignore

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
        let model = OpenAiChat.create "model" baseUrl "key" 128 (blobsIn ()) None ignore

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
            OpenAiChat.create "model" baseUrl "key" responseLimit (blobsIn ()) None ignore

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

            Expect.equal
                (semanticRecordsAfter dir (SemanticSeq 0L) |> List.map _.event |> List.length)
                4
                "Input, calling Reply, ToolResolved, and final Reply committed")

let ``malformed provider tool stream leaves only the input semantic and the model attempt failed`` () =
    let malformed =
        sse """{"choices":[{"delta":{"tool_calls":[{"index":0,"function":{"arguments":"{}"}}]}}]}"""
        + sse "[DONE]"

    withWiredChat [ 200, malformed ] (fun dir memory delivered requests live ->
        Expect.equal requests.Count 1 "the malformed response is not retried as a transport failure"
        Expect.isEmpty (memory.readAll().Result) "no malformed call executed"
        Expect.isEmpty delivered "no uncommitted provider text was delivered"
        Expect.equal live.block OperationalBlock.ModelPaused "the still-due step is operationally paused"

        Expect.equal
            (semanticRecordsAfter dir (SemanticSeq 0L) |> List.map _.event)
            [ Input(Principal "tester", [ Text "remember this" ]) ]
            "validation failure creates no Reply"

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
                    "OpenAI Chat uses native content-before-calls order independent of SSE chunk arrival"
                    ``OpenAI Chat uses native content-before-calls order independent of SSE chunk arrival``
                testCase
                    "OpenAI Responses crosses the real HTTP and SSE boundary"
                    ``OpenAI Responses crosses the real HTTP and SSE boundary``
                testCase
                    "Anthropic crosses the real HTTP and SSE boundary"
                    ``Anthropic crosses the real HTTP and SSE boundary``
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
