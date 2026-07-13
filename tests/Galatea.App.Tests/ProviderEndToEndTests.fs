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

let private anthropicOutputLimit text =
    sse """{"type":"message_start","message":{"usage":{"input_tokens":11}}}"""
    + sse """{"type":"content_block_start","index":0,"content_block":{"type":"text"}}"""
    + sse (
        sprintf """{"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":%s}}""" (jsonString text)
    )
    + sse """{"type":"content_block_stop","index":0}"""
    + sse """{"type":"message_delta","delta":{"stop_reason":"max_tokens"},"usage":{"output_tokens":7}}"""
    + sse """{"type":"message_stop"}"""

let private withServer (script: (int * string) list) (action: string -> ConcurrentQueue<string> -> unit) =
    let prefix = sprintf "http://localhost:%d/" (freePort ())
    use listener = new HttpListener()
    listener.Prefixes.Add prefix
    listener.Start()
    let requests = ConcurrentQueue<string>()
    let responses = ConcurrentQueue<int * string> script

    let thread =
        Thread(
            ThreadStart(fun () ->
                try
                    while listener.IsListening do
                        let context = listener.GetContext()
                        use reader = new StreamReader(context.Request.InputStream)
                        requests.Enqueue(reader.ReadToEnd())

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
        action (prefix.TrimEnd '/') requests
    finally
        listener.Stop()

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

let private withWiredChat script assertion =
    withServer script (fun baseUrl requests ->
        let dir = tmpDir ()
        let authority = AuthorityRevision "provider-e2e-authority"
        Store.init dir

        Store.createGenesis
            dir
            { roleIdentity = "e2e"
              projectIdentity = "e2e"
              constitutionSource = "e2e"
              constitution = "be exact"
              constitutionDigest = Digest "e2e"
              profileSource = None
              profile = None
              profileDigest = None
              createdAt = now0 }
            State.initial

        Store.registerAuthority dir authority "provider-e2e-authority"
        let blobs = FileBlobStore.create dir
        let memory = FileMemory.create dir clock

        let model =
            ModelAdapter.openAi "model" baseUrl (fun () -> "key") blobs None ignore ignore
            |> ModelAdapter.authorize authority

        let tools =
            Wiring.buildTools
                { blobs = blobs
                  memory = memory
                  spawnModel = model
                  clock = clock
                  budget = fun () -> { chars = 16000 }
                  genesis = { constitution = [ Text "be exact" ] }
                  standingForPinned = StandingMaterial
                  modelTimeout = TimeSpan.FromSeconds 5.0
                  reconcileTimeout = TimeSpan.FromSeconds 5.0
                  providerAuthorityRevision = authority
                  providerAuthorityPayload = "provider-e2e-authority"
                  toolAuthorityRevision = authority
                  toolAuthorityPayload = "provider-e2e-authority"
                  externalTools = Map.empty
                  skillsDir = ""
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
                  stream = ignore
                  notify = fun _ -> Task.FromResult() }
              clock = clock
              budget = fun () -> { chars = 16000 }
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
              admitContent = Oversized.admitParts blobs
              admitResponse = Oversized.admitResponse blobs
              admitOutcome = Oversized.admitOutcome blobs
              responseReservation = Oversized.reservedContent
              outcomeReservation = Oversized.reservedOutcome
              outcomeProjection =
                { previewStanding = FileMemory.previewResolvedStanding memory StandingMaterial
                  apply = FileMemory.projectResolved memory }
              report = ignore }

        let live =
            Loop.drive
                env
                State.initial
                (SemanticSeq 0L)
                [ { inputId = InputId "e2e:1"
                    principal = Principal "tester"
                    content = [ Text "remember this" ] } ]
            |> _.Result

        assertion dir memory delivered requests live)

let ``OpenAI Chat crosses the real HTTP and SSE boundary`` () =
    withServer [ 200, chatText "hello from chat" ] (fun baseUrl requests ->
        let model =
            ModelAdapter.openAi "model" baseUrl (fun () -> "key") (blobsIn ()) None ignore ignore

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
            ModelAdapter.openAi "model" baseUrl (fun () -> "key") (blobsIn ()) None ignore ignore

        match (run model).parts with
        | [ ModelContent(Text "content"); ModelToolCall call ] ->
            Expect.equal call.tool (ToolName "run") "Chat's separate tool_calls field follows assistant content"
        | parts -> failtestf "unexpected OpenAI Chat logical order: %A" parts)

let ``OpenAI Responses crosses the real HTTP and SSE boundary`` () =
    withServer [ 200, responsesText "hello from responses" ] (fun baseUrl requests ->
        let model =
            ModelAdapter.responses "model" baseUrl (fun () -> "key") (blobsIn ()) None None ignore ignore

        let response = run model
        Expect.equal (responseText response) "hello from responses" "the completed response item is accepted"
        Expect.equal response.termination ModelTermination.Complete "the terminal event reported completion"
        Expect.stringContains (requests |> Seq.exactlyOne) "\"store\":false" "provider storage remains disabled")

let ``Anthropic crosses the real HTTP and SSE boundary`` () =
    withServer [ 200, anthropicText "hello from anthropic" ] (fun baseUrl requests ->
        let model =
            ModelAdapter.anthropic "model" baseUrl (fun () -> "key") (blobsIn ()) 512 None ignore ignore

        let response = run model
        Expect.equal (responseText response) "hello from anthropic" "content block deltas are assembled"
        Expect.equal response.termination ModelTermination.Complete "the stop reason reported completion"
        Expect.stringContains (requests |> Seq.exactlyOne) "\"max_tokens\":512" "the native request body crossed HTTP")

let ``OpenAI Chat preserves length termination evidence`` () =
    withServer [ 200, chatOutputLimit "partial chat answer" ] (fun baseUrl _ ->
        let model =
            ModelAdapter.openAi "model" baseUrl (fun () -> "key") (blobsIn ()) None ignore ignore

        Expect.equal (run model).termination ModelTermination.OutputLimit "length is not stop")

let ``Responses preserves max-output termination evidence`` () =
    withServer [ 200, responsesOutputLimit "partial responses answer" ] (fun baseUrl _ ->
        let model =
            ModelAdapter.responses "model" baseUrl (fun () -> "key") (blobsIn ()) None None ignore ignore

        Expect.equal (run model).termination ModelTermination.OutputLimit "incomplete is not completed")

let ``Anthropic preserves max-token termination evidence`` () =
    withServer [ 200, anthropicOutputLimit "partial anthropic answer" ] (fun baseUrl _ ->
        let model =
            ModelAdapter.anthropic "model" baseUrl (fun () -> "key") (blobsIn ()) 512 None ignore ignore

        Expect.equal (run model).termination ModelTermination.OutputLimit "max_tokens is not end_turn")

let ``a transient provider failure does not redispatch an unproven-idempotent request`` () =
    withServer [ 503, "{\"error\":\"overloaded\"}"; 200, chatText "after retry" ] (fun baseUrl requests ->
        let model =
            ModelAdapter.openAi "model" baseUrl (fun () -> "key") (blobsIn ()) None ignore ignore

        Expect.throws
            (fun () -> run model |> ignore)
            "an ambiguous provider failure must return to the runtime attempt policy"

        Expect.equal requests.Count 1 "the adapter must not redispatch without provider idempotency proof")

let ``real provider wire drives a native tool continuation through atomic runtime commits`` () =
    withWiredChat
        [ 200, chatTool "remember" "{\"content\":\"wire fact\"}"
          200, chatText "done after tool" ]
        (fun dir memory delivered requests live ->
            Expect.equal requests.Count 2 "the tool result caused one provider continuation"
            Expect.equal (memory.readAll().Result |> List.length) 1 "the native tool call executed"
            Expect.sequenceEqual (delivered |> Seq.map snd) [ "done after tool" ] "only committed text was delivered"
            Expect.isFalse live.modelPaused "the complete continuation reached rest"

            Expect.equal
                (Store.readSemanticAfter dir (SemanticSeq 0L) |> List.map _.event |> List.length)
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
        Expect.isTrue live.modelPaused "the still-due step is operationally paused"

        Expect.equal
            (Store.readSemanticAfter dir (SemanticSeq 0L) |> List.map _.event)
            [ Input(Principal "tester", [ Text "remember this" ]) ]
            "validation failure creates no Reply"

        Expect.equal (Store.readModelAttempts dir |> List.exactlyOne).status ModelFailed "failure is operational")

let ``an output-limited provider response leaves the semantic step due`` () =
    withWiredChat [ 200, chatOutputLimit "partial answer" ] (fun dir memory delivered requests live ->
        Expect.equal requests.Count 1 "the incomplete response is not silently redispatched"
        Expect.isEmpty (memory.readAll().Result) "no tool projection ran"
        Expect.isEmpty delivered "partial provider text is never delivered as a completed reply"
        Expect.isTrue live.modelPaused "the still-due step is operationally paused"

        Expect.equal
            (Store.readSemanticAfter dir (SemanticSeq 0L) |> List.map _.event)
            [ Input(Principal "tester", [ Text "remember this" ]) ]
            "output-limit termination creates no Reply"

        Expect.equal (Store.readModelAttempts dir |> List.exactlyOne).status ModelFailed "failure is operational")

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
                    "a transient provider failure does not redispatch an unproven-idempotent request"
                    ``a transient provider failure does not redispatch an unproven-idempotent request``
                testCase
                    "real provider wire drives a native tool continuation through atomic runtime commits"
                    ``real provider wire drives a native tool continuation through atomic runtime commits``
                testCase
                    "malformed provider tool stream leaves only the input semantic and the model attempt failed"
                    ``malformed provider tool stream leaves only the input semantic and the model attempt failed``
                testCase
                    "an output-limited provider response leaves the semantic step due"
                    ``an output-limited provider response leaves the semantic step due`` ] ]
