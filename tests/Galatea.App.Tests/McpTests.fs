module Galatea.App.McpTests

open Expecto
open Galatea.TestSupport

open System
open System.IO
open System.Text.Json
open System.Threading.Tasks
open Galatea.Core
open Galatea.Runtime
open Galatea.App
open Galatea.App.UnitTestSupport



// A minimal in-memory MCP server: handles initialize / tools/list / tools/call (echo + an image tool), so the
// client can be exercised without spawning a process.
let private fakeMcpServer (toolsListOverride: string option) : Mcp.Transport =
    let toServer = System.Threading.Channels.Channel.CreateUnbounded<string>()
    let toClient = System.Threading.Channels.Channel.CreateUnbounded<string>()

    let serve () =
        task {
            let mutable go = true

            while go do
                let! ok = toServer.Reader.WaitToReadAsync().AsTask()

                if not ok then
                    go <- false
                else
                    let! line = toServer.Reader.ReadAsync().AsTask()
                    use doc = JsonDocument.Parse line
                    let root = doc.RootElement

                    let idOpt =
                        match root.TryGetProperty "id" with
                        | true, v when v.ValueKind = JsonValueKind.Number -> Some(v.GetInt32())
                        | _ -> None

                    let method =
                        match root.TryGetProperty "method" with
                        | true, m -> m.GetString()
                        | _ -> ""

                    let cursor =
                        match root.TryGetProperty "params" with
                        | true, p when p.ValueKind = JsonValueKind.Object ->
                            match p.TryGetProperty "cursor" with
                            | true, c when c.ValueKind = JsonValueKind.String -> c.GetString()
                            | _ -> ""
                        | _ -> ""

                    let respond (resultJson: string) =
                        match idOpt with
                        | Some id ->
                            toClient.Writer.TryWrite(sprintf """{"jsonrpc":"2.0","id":%d,"result":%s}""" id resultJson)
                            |> ignore
                        | None -> ()

                    match method with
                    | "initialize" ->
                        respond
                            """{"protocolVersion":"2025-11-25","capabilities":{"tools":{},"resources":{},"prompts":{}},"serverInfo":{"name":"fake","version":"1"}}"""
                    | "notifications/initialized" -> () // no id, no response
                    | "tools/list" ->
                        match toolsListOverride with
                        | Some result -> respond result
                        | None when cursor = "tools-2" ->
                            respond
                                """{"tools":[{"name":"huge","description":"oversized text","inputSchema":{}},{"name":"bigimg","description":"oversized image","inputSchema":{}},{"name":"notimage","description":"returns an unsupported image media type","inputSchema":{}},{"name":"thread","description":"returns structuredContent","inputSchema":{}},{"name":"missing","description":"omits content","inputSchema":{}},{"name":"badcontent","description":"returns non-array content","inputSchema":{}},{"name":"structuredonly","description":"returns only structuredContent","inputSchema":{}}]}"""
                        | None ->
                            respond
                                """{"tools":[{"name":"echo","description":"echoes its args","inputSchema":{}},{"name":"pic","description":"returns an image","inputSchema":{}},{"name":"boom","description":"fails","inputSchema":{}}],"nextCursor":"tools-2"}"""
                    | "tools/call" ->
                        let p = root.GetProperty "params"
                        let name = p.GetProperty("name").GetString()
                        let argsRaw = (p.GetProperty "arguments").GetRawText()

                        if name = "echo" then
                            respond (
                                sprintf
                                    """{"content":[{"type":"text","text":%s}]}"""
                                    (JsonSerializer.Serialize("echoed: " + argsRaw))
                            )
                        elif name = "pic" then
                            respond (
                                sprintf
                                    """{"content":[{"type":"image","data":"%s","mimeType":"image/png"}]}"""
                                    (Convert.ToBase64String [| 0x89uy; 0x50uy; 0x4euy; 0x47uy |])
                            )
                        elif name = "huge" then
                            respond (
                                sprintf
                                    """{"content":[{"type":"text","text":%s}]}"""
                                    (JsonSerializer.Serialize(String.replicate 300000 "x"))
                            ) // large enough to require the central Oversized projection
                        elif name = "bigimg" then
                            respond (
                                sprintf
                                    """{"content":[{"type":"image","data":"%s","mimeType":"image/png"}]}"""
                                    (Convert.ToBase64String(Array.zeroCreate (8388608 + 16)))
                            ) // > 8 MiB image cap
                        elif name = "notimage" then
                            respond """{"content":[{"type":"image","data":"AQID","mimeType":"image/svg+xml"}]}"""
                        elif name = "thread" then
                            respond
                                """{"content":[{"type":"text","text":"OK"}],"structuredContent":{"threadId":"T-123","content":"OK"}}""" // a codex-style result: machine-readable id only in structuredContent
                        elif name = "missing" then
                            respond "{}"
                        elif name = "badcontent" then
                            respond """{"content":{"type":"text","text":"not an array"}}"""
                        elif name = "structuredonly" then
                            respond """{"structuredContent":{"threadId":"T-ONLY"}}"""
                        else
                            respond """{"content":[{"type":"text","text":"the tool failed"}],"isError":true}"""
                    | "resources/list" ->
                        if cursor = "resources-2" then
                            respond """{"resources":[{"uri":"file:///b","name":"B"}]}"""
                        else
                            respond """{"resources":[{"uri":"file:///a","name":"A"}],"nextCursor":"resources-2"}"""
                    | "resources/read" ->
                        let uri = root.GetProperty("params").GetProperty("uri").GetString()

                        match uri with
                        | "file:///missing-contents" -> respond "{}"
                        | "file:///invalid-contents" -> respond """{"contents":{}}"""
                        | "file:///image" ->
                            respond """{"contents":[{"uri":"file:///image","blob":"AQID","mimeType":"image/png"}]}"""
                        | "file:///binary" ->
                            respond
                                """{"contents":[{"uri":"file:///binary","blob":"AQID","mimeType":"image/svg+xml"}]}"""
                        | _ -> respond """{"contents":[{"uri":"file:///a","text":"resource body"}]}"""
                    | "prompts/list" ->
                        if cursor = "prompts-2" then
                            respond """{"prompts":[{"name":"bye","description":"a farewell"}]}"""
                        else
                            respond
                                """{"prompts":[{"name":"greet","description":"a greeting"}],"nextCursor":"prompts-2"}"""
                    | "prompts/get" ->
                        let name = root.GetProperty("params").GetProperty("name").GetString()

                        match name with
                        | "missing-messages" -> respond "{}"
                        | "invalid-messages" -> respond """{"messages":{}}"""
                        | _ ->
                            respond
                                """{"messages":[{"role":"user","content":{"type":"text","text":"hello from prompt"}}]}"""
                    | _ -> ()
        }

    serve () |> ignore

    { send =
        fun line ->
            toServer.Writer.TryWrite line |> ignore
            Task.FromResult()
      receive =
        fun () ->
            task {
                let! ok = toClient.Reader.WaitToReadAsync().AsTask()

                if not ok then
                    return None
                else
                    let! l = toClient.Reader.ReadAsync().AsTask()
                    return Some l
            }
      dispose =
        fun () ->
            toServer.Writer.TryComplete() |> ignore
            toClient.Writer.TryComplete() |> ignore }

let private mountFake prefix =
    Mcp.mount (blobsIn ()) prefix (TimeSpan.FromSeconds 10.0) (TimeSpan.FromSeconds 10.0) (fakeMcpServer None)
    |> _.GetAwaiter().GetResult()

let private mountFakeError prefix toolsListResult =
    try
        let _, client =
            Mcp.mount
                (blobsIn ())
                prefix
                (TimeSpan.FromSeconds 2.0)
                (TimeSpan.FromSeconds 2.0)
                (fakeMcpServer (Some toolsListResult))
            |> _.GetAwaiter().GetResult()

        client.dispose ()
        None
    with cause ->
        Some cause

let private mountInitError (resultJson: string) =
    let incoming = System.Threading.Channels.Channel.CreateUnbounded<string>()

    let transport: Mcp.Transport =
        { send =
            fun message ->
                use document = JsonDocument.Parse message
                let root = document.RootElement

                if root.GetProperty("method").GetString() = "initialize" then
                    let id = root.GetProperty("id").GetInt32()

                    incoming.Writer.TryWrite(sprintf """{"jsonrpc":"2.0","id":%d,"result":%s}""" id resultJson)
                    |> ignore

                Task.FromResult()
          receive =
            fun () ->
                task {
                    let! available = incoming.Reader.WaitToReadAsync().AsTask()

                    if available then
                        let! line = incoming.Reader.ReadAsync().AsTask()
                        return Some line
                    else
                        return None
                }
          dispose = fun () -> incoming.Writer.TryComplete() |> ignore }

    try
        let _, client =
            Mcp.mount (blobsIn ()) "init" (TimeSpan.FromSeconds 1.0) (TimeSpan.FromSeconds 1.0) transport
            |> _.GetAwaiter().GetResult()

        client.dispose ()
        None
    with cause ->
        Some cause

let private cursorLoopMcpServer (listCalls: int ref) : Mcp.Transport =
    let toServer = System.Threading.Channels.Channel.CreateUnbounded<string>()
    let toClient = System.Threading.Channels.Channel.CreateUnbounded<string>()

    let serve () =
        task {
            let mutable go = true

            while go do
                let! ok = toServer.Reader.WaitToReadAsync().AsTask()

                if not ok then
                    go <- false
                else
                    let! line = toServer.Reader.ReadAsync().AsTask()
                    use doc = JsonDocument.Parse line
                    let root = doc.RootElement

                    let idOpt =
                        match root.TryGetProperty "id" with
                        | true, v when v.ValueKind = JsonValueKind.Number -> Some(v.GetInt32())
                        | _ -> None

                    let method =
                        match root.TryGetProperty "method" with
                        | true, m -> m.GetString()
                        | _ -> ""

                    let respond (resultJson: string) =
                        match idOpt with
                        | Some id ->
                            toClient.Writer.TryWrite(sprintf """{"jsonrpc":"2.0","id":%d,"result":%s}""" id resultJson)
                            |> ignore
                        | None -> ()

                    match method with
                    | "initialize" ->
                        respond
                            """{"protocolVersion":"2025-11-25","capabilities":{"tools":{}},"serverInfo":{"name":"loop","version":"1"}}"""
                    | "notifications/initialized" -> ()
                    | "tools/list" ->
                        System.Threading.Interlocked.Increment listCalls |> ignore

                        respond
                            """{"tools":[{"name":"echo","description":"echoes","inputSchema":{}}],"nextCursor":"same"}"""
                    | _ -> ()
        }

    serve () |> ignore

    { send =
        fun line ->
            toServer.Writer.TryWrite line |> ignore
            Task.FromResult()
      receive =
        fun () ->
            task {
                let! ok = toClient.Reader.WaitToReadAsync().AsTask()

                if not ok then
                    return None
                else
                    let! l = toClient.Reader.ReadAsync().AsTask()
                    return Some l
            }
      dispose =
        fun () ->
            toServer.Writer.TryComplete() |> ignore
            toClient.Writer.TryComplete() |> ignore }

let private endlessCursorMcpServer (listCalls: int ref) : Mcp.Transport =
    let toServer = System.Threading.Channels.Channel.CreateUnbounded<string>()
    let toClient = System.Threading.Channels.Channel.CreateUnbounded<string>()

    let serve () =
        task {
            let mutable go = true

            while go do
                let! ok = toServer.Reader.WaitToReadAsync().AsTask()

                if not ok then
                    go <- false
                else
                    let! line = toServer.Reader.ReadAsync().AsTask()
                    use doc = JsonDocument.Parse line
                    let root = doc.RootElement

                    let idOpt =
                        match root.TryGetProperty "id" with
                        | true, v when v.ValueKind = JsonValueKind.Number -> Some(v.GetInt32())
                        | _ -> None

                    let method =
                        match root.TryGetProperty "method" with
                        | true, m -> m.GetString()
                        | _ -> ""

                    let respond (resultJson: string) =
                        match idOpt with
                        | Some id ->
                            toClient.Writer.TryWrite(sprintf """{"jsonrpc":"2.0","id":%d,"result":%s}""" id resultJson)
                            |> ignore
                        | None -> ()

                    match method with
                    | "initialize" ->
                        respond
                            """{"protocolVersion":"2025-11-25","capabilities":{"tools":{}},"serverInfo":{"name":"endless","version":"1"}}"""
                    | "notifications/initialized" -> ()
                    | "tools/list" ->
                        let n = System.Threading.Interlocked.Increment listCalls

                        respond (
                            sprintf
                                """{"tools":[{"name":"echo%d","description":"echoes","inputSchema":{}}],"nextCursor":"page-%d"}"""
                                n
                                n
                        )
                    | _ -> ()
        }

    serve () |> ignore

    { send =
        fun line ->
            toServer.Writer.TryWrite line |> ignore
            Task.FromResult()
      receive =
        fun () ->
            task {
                let! ok = toClient.Reader.WaitToReadAsync().AsTask()

                if not ok then
                    return None
                else
                    let! l = toClient.Reader.ReadAsync().AsTask()
                    return Some l
            }
      dispose =
        fun () ->
            toServer.Writer.TryComplete() |> ignore
            toClient.Writer.TryComplete() |> ignore }

let ``Mcp.mount lists a server's tools (namespaced) and proxies calls, mapping text and image results (multimodal)``
    ()
    =
    let entries, client = mountFake "test"
    let reg = ToolRegistry.create (Map.ofList entries)
    let names = reg.catalog.tools |> List.map (fun s -> s.tool)
    Expect.contains names (ToolName "test_echo") "should contain" // namespaced "<prefix>_<tool>"
    Expect.contains names (ToolName "test_pic") "should contain"
    Expect.contains names (ToolName "test_thread") "tools/list pagination should mount later pages"

    match callTool reg (ToolName "test_echo") (ToolArgs "{\"msg\":\"hi\"}") with
    | Returned parts -> Expect.stringContains (Format.partsText parts.content) "echoed" "should contain" // the result is quarantined as a Returned
    | Refused e -> failwith ("echo should return: " + refusalText e)

    match callTool reg (ToolName "test_pic") (ToolArgs "{}") with
    | Returned { content = [ Image _ ] } -> () // an image block becomes a native Image part
    | _ -> failwith "an image result must map to an Image part"

    client.dispose ()

let ``MCP client matches concurrent calls to their own responses by id`` () =
    let entries, client = mountFake "t"
    let reg = ToolRegistry.create (Map.ofList entries)

    let a = invokeTool reg (ToolName "t_echo") (ToolArgs "{\"n\":1}")

    let b = invokeTool reg (ToolName "t_echo") (ToolArgs "{\"n\":2}")

    Task.WhenAll(a, b).Wait()

    let txt =
        function
        | Returned returned -> Format.partsText returned.content
        | Refused r -> refusalText r

    Expect.stringContains (txt a.Result) "\"n\":1" "should contain" // each call got ITS OWN args back — responses matched by id, not crossed
    Expect.stringContains (txt b.Result) "\"n\":2" "should contain"
    client.dispose ()

let ``MCP maps a tool's isError result to an opaque Returned (the tool's own failure), never a boundary Refused`` () =
    let entries, client = mountFake "t"
    let reg = ToolRegistry.create (Map.ofList entries)

    match callTool reg (ToolName "t_boom") (ToolArgs "{}") with
    | Returned parts -> Expect.stringContains (Format.partsText parts.content) "the tool failed" "should contain" // the error is surfaced, attributed/untrusted
    | Refused _ -> failwith "an MCP isError is the tool's own failure (Returned), not a boundary Refused"

    client.dispose ()

let ``MCP surfaces a tool's structuredContent (e.g. a codex threadId), not just content`` () =
    // a codex-style result puts the answer in `content` but the machine-readable thread id ONLY in
    // `structuredContent`; the client must surface the latter or multi-message continuation is impossible.
    let entries, client = mountFake "t"
    let reg = ToolRegistry.create (Map.ofList entries)

    match callTool reg (ToolName "t_thread") (ToolArgs "{}") with
    | Returned parts ->
        let txt = Format.partsText parts.content
        Expect.stringContains txt "OK" "the content answer is surfaced"
        Expect.stringContains txt "threadId" "the structuredContent (carrying the thread id) is surfaced too"
        Expect.stringContains txt "T-123" "the actual thread id value reaches the model"
    | Refused e -> failwith ("thread should return: " + refusalText e)

    client.dispose ()

let ``MCP distinguishes malformed missing content from a deliberate structured-only result`` () =
    let entries, client = mountFake "t"
    let reg = ToolRegistry.create (Map.ofList entries)

    for name in [ "t_missing"; "t_badcontent" ] do
        match callTool reg (ToolName name) (ToolArgs "{}") with
        | Uncertain uncertainty ->
            Expect.equal uncertainty.stage ResponseReceived "the response reached the adapter"
            Expect.equal uncertainty.code "mcp_result_not_ingested" "malformed result bytes are not fabricated"
        | other -> failtestf "%s must be uncertain, got %A" name other

    match callTool reg (ToolName "t_structuredonly") (ToolArgs "{}") with
    | Returned parts ->
        Expect.stringContains (Format.partsText parts.content) "T-ONLY" "structured-only content is explicit"
    | other -> failtestf "a valid structured-only result should be returned, got %A" other

    client.dispose ()

let ``MCP preserves oversized text through the central blob bound and stops on oversized binary`` () =
    let entries, client = mountFake "t"
    let reg = ToolRegistry.create (Map.ofList entries)
    let blobs = blobsIn ()

    let call name =
        task {
            let! raw = invokeTool reg (ToolName name) (ToolArgs "{}")

            return!
                Oversized.admitOutcome
                    blobs
                    (fun outcome -> outcome |> ToolOutcome.project |> Assemble.partsMeasure <= 16384)
                    raw
        }
        |> _.Result
        |> Option.defaultWith (fun () -> failwith "even the minimal lossless projection must fit")

    match call "t_huge" with
    | Returned { content = [ Referenced reference ] } ->
        Expect.isLessThan reference.preview.Length 300000 "the semantic view is bounded explicitly"

        match (blobs.find reference.blob.hash).Result with
        | Some(_, bytes) -> Expect.equal bytes.Length 300000 "the complete text, not a prefix, is durable"
        | None -> failwith "the complete MCP text must be preserved"
    | other -> failwithf "expected a bounded complete text result, got %A" other

    match call "t_bigimg" with
    | Uncertain uncertainty ->
        Expect.equal uncertainty.stage ResponseReceived "the result reached the adapter"
        Expect.stringContains uncertainty.detail "8 MiB" "the hard binary boundary is explicit"
    | other -> failwithf "oversized binary must stop honestly, got %A" other

    client.dispose ()

let ``Mcp tools preserve object arguments and refuse invalid arguments without mutation`` () =
    let entries, client = mountFake "t"
    let reg = ToolRegistry.create (Map.ofList entries)

    let echoed (a: string) =
        match callTool reg (ToolName "t_echo") (ToolArgs a) with
        | Returned p -> Format.partsText p.content
        | Refused e -> failwith (refusalText e)

    Expect.stringContains (echoed "{\"a\":1}") "\"a\":1" "a JSON object passes through to the server verbatim"

    for bad in
        [ ""
          "not json"
          "\"bare string\""
          "[1,2]"
          "{not valid"
          "{\"a\":1,\"a\":2}"
          "{\"nested\":{\"a\":1,\"a\":2}}" ] do
        match callTool reg (ToolName "t_echo") (ToolArgs bad) with
        | Refused refusal ->
            Expect.equal refusal.code "invalid_args" "invalid arguments are rejected at the adapter boundary"
        | other -> failtestf "invalid arguments (%s) must not become another request, got %A" bad other

    client.dispose ()

let ``Mcp.mount rejects missing or ambiguous input schemas with the public tool name`` () =
    for name, toolsListResult, expected in
        [ "missing",
          "{\"tools\":[{\"name\":\"missing\",\"description\":\"missing schema\"}]}",
          "MCP tool 'schema_missing' is missing inputSchema"
          "nonobject",
          "{\"tools\":[{\"name\":\"nonobject\",\"inputSchema\":[]}]}",
          "MCP tool 'schema_nonobject' inputSchema must be a JSON object"
          "duplicate",
          "{\"tools\":[{\"name\":\"duplicate\",\"inputSchema\":{\"properties\":{\"value\":{\"type\":\"string\",\"type\":\"number\"}}}}]}",
          "MCP tool 'schema_duplicate' declaration contains duplicate member 'type'"
          "outer-duplicate",
          "{\"tools\":[{\"name\":\"outer-duplicate\",\"inputSchema\":[],\"inputSchema\":{}}]}",
          "MCP tool 'schema_outer-duplicate' declaration contains duplicate member 'inputSchema'" ] do
        let error = mountFakeError "schema" toolsListResult

        match error with
        | Some cause -> Expect.equal cause.Message expected "the exact schema boundary failure remains diagnostic"
        | None -> failtestf "MCP tool schema_%s must not publish without one unambiguous object schema" name

let ``Mcp.mount rejects a tool name outside the provider tool-name contract`` () =
    // Providers require published tool names to match [a-zA-Z0-9_-]{1,64}; a dotted or oversized composed name
    // would fail every later model attempt, so the candidate must reject the mount instead.
    for advertised in [ "read.file"; "read file"; String.replicate 64 "x" ] do
        let toolsListResult =
            sprintf "{\"tools\":[{\"name\":%s,\"inputSchema\":{}}]}" (JsonSerializer.Serialize advertised)

        match mountFakeError "schema" toolsListResult with
        | Some cause ->
            Expect.stringContains
                cause.Message
                "must match [a-zA-Z0-9_-]{1,64}"
                "an unpublishable name is rejected before disclosure"
        | None -> failtestf "MCP tool name %s must not publish" advertised

let ``Mcp.mount rejects malformed tools list containers`` () =
    for toolsListResult, expected in
        [ "[]", "mcp tools/list result must be a JSON object"
          "{}", "mcp tools/list response is missing array 'tools'"
          "{\"tools\":{}}", "mcp tools/list response field 'tools' must be an array" ] do
        let error = mountFakeError "discovery" toolsListResult

        match error with
        | Some cause -> Expect.equal cause.Message expected "malformed discovery cannot become an empty catalog"
        | None -> failtestf "malformed tools/list result must fail: %s" toolsListResult

let ``Mcp.mount rejects a non-string pagination cursor`` () =
    let error = mountFakeError "discovery" "{\"tools\":[],\"nextCursor\":42}"

    match error with
    | Some cause ->
        Expect.equal
            cause.Message
            "mcp tools/list response nextCursor must be a string"
            "an invalid cursor cannot silently end discovery"
    | None -> failtest "a present non-string nextCursor must fail discovery"

let ``Mcp.mount rejects a present non-string tool description`` () =
    let error =
        mountFakeError "discovery" "{\"tools\":[{\"name\":\"bad-description\",\"description\":42,\"inputSchema\":{}}]}"

    match error with
    | Some cause ->
        Expect.equal
            cause.Message
            "MCP tool 'discovery_bad-description' description must be a string"
            "a present malformed description cannot be replaced with the tool name"
    | None -> failtest "a present non-string tool description must fail discovery"

let ``Mcp.mount skips tools discovery when the server did not advertise tools`` () =
    let toServer = System.Threading.Channels.Channel.CreateUnbounded<string>()
    let toClient = System.Threading.Channels.Channel.CreateUnbounded<string>()
    let toolsListed = ref false

    let serve =
        task {
            let mutable running = true

            while running do
                let! available = toServer.Reader.WaitToReadAsync().AsTask()

                if not available then
                    running <- false
                else
                    let! line = toServer.Reader.ReadAsync().AsTask()
                    use document = JsonDocument.Parse line
                    let root = document.RootElement
                    let method = root.GetProperty("method").GetString()

                    match method with
                    | "initialize" ->
                        let id = root.GetProperty("id").GetInt32()

                        toClient.Writer.TryWrite(
                            sprintf
                                """{"jsonrpc":"2.0","id":%d,"result":{"protocolVersion":"2025-11-25","capabilities":{},"serverInfo":{"name":"no-tools","version":"1"}}}"""
                                id
                        )
                        |> ignore
                    | "tools/list" ->
                        toolsListed.Value <- true
                        let id = root.GetProperty("id").GetInt32()

                        toClient.Writer.TryWrite(sprintf """{"jsonrpc":"2.0","id":%d,"result":{"tools":[]}}""" id)
                        |> ignore
                    | _ -> ()
        }

    serve |> ignore

    let transport: Mcp.Transport =
        { send =
            fun message ->
                toServer.Writer.TryWrite message |> ignore
                Task.FromResult()
          receive =
            fun () ->
                task {
                    let! available = toClient.Reader.WaitToReadAsync().AsTask()

                    if available then
                        let! line = toClient.Reader.ReadAsync().AsTask()
                        return Some line
                    else
                        return None
                }
          dispose =
            fun () ->
                toServer.Writer.TryComplete() |> ignore
                toClient.Writer.TryComplete() |> ignore }

    let entries, client =
        Mcp.mount (blobsIn ()) "none" (TimeSpan.FromSeconds 1.0) (TimeSpan.FromSeconds 1.0) transport
        |> _.GetAwaiter().GetResult()

    try
        Expect.isEmpty entries "a server may validly expose no tools"
        Expect.isFalse toolsListed.Value "the client uses only negotiated capabilities"
    finally
        client.dispose ()

let ``Mcp.mount validates the complete initialize result before entering the running phase`` () =
    for result, expected in
        [ """{"protocolVersion":"2025-11-25","serverInfo":{"name":"x","version":"1"}}""", "capabilities"
          """{"protocolVersion":"2025-11-25","capabilities":{"tools":true},"serverInfo":{"name":"x","version":"1"}}""",
          "capability 'tools'"
          """{"protocolVersion":"2025-11-25","capabilities":{}}""", "serverInfo"
          """{"protocolVersion":"2025-11-25","capabilities":{},"serverInfo":{"name":"x"}}""", "serverInfo.version" ] do
        match mountInitError result with
        | Some cause ->
            Expect.stringContains
                cause.Message
                expected
                "an incomplete initialize result cannot silently become a narrower mounted server"
        | None -> failtestf "the malformed initialize result must fail: %s" result

let ``Mcp.mount preserves a timeout when the server never answers`` () =
    // A transport whose server never responds must time out with its concrete cause, dispose, and never hang.
    let disposed = ref false

    let silent: Mcp.Transport =
        { send = fun _ -> Task.FromResult()
          receive =
            fun () ->
                task {
                    do! Task.Delay 60000
                    return None
                } // never delivers a line in time
          dispose = fun () -> disposed.Value <- true }

    let error =
        try
            Mcp.mount (blobsIn ()) "x" (TimeSpan.FromMilliseconds 200.0) (TimeSpan.FromSeconds 10.0) silent
            |> _.GetAwaiter().GetResult()
            |> ignore

            None
        with cause ->
            Some cause

    match error with
    | Some(:? TimeoutException) -> ()
    | other -> failtestf "a silent server must preserve its timeout cause, got %A" other

    Expect.isTrue disposed.Value "a failed handshake releases its transport"

let ``MCP request timeout closes the transport so a late write cannot execute`` () =
    let blockedSend =
        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

    let disposed =
        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

    let incoming = System.Threading.Channels.Channel.CreateUnbounded<string>()

    let transport: Mcp.Transport =
        { send = fun _ -> blockedSend.Task
          receive =
            fun () ->
                task {
                    let! available = incoming.Reader.WaitToReadAsync().AsTask()

                    if available then
                        let! line = incoming.Reader.ReadAsync().AsTask()
                        return Some line
                    else
                        return None
                }
          dispose =
            fun () ->
                disposed.TrySetResult() |> ignore
                blockedSend.TrySetResult() |> ignore
                incoming.Writer.TryComplete() |> ignore }

    let client = Mcp.connect (TimeSpan.FromMilliseconds 100.0) transport

    try
        let call = client.call "tools/call" (box {| |})

        Expect.throwsT<TimeoutException>
            (fun () -> call.GetAwaiter().GetResult() |> ignore)
            "the expired request keeps its concrete timeout"

        Expect.isTrue
            (disposed.Task.Wait(TimeSpan.FromSeconds 1.0))
            "timeout is fatal to a transport that could otherwise deliver the physical write later"

        Expect.isTrue blockedSend.Task.IsCompleted "closing releases the blocked physical write"
    finally
        client.dispose ()

let ``MCP timeout settles only after synchronous transport cleanup finishes`` () =
    let disposeStarted =
        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

    use releaseDispose = new Threading.ManualResetEventSlim(false)
    let incoming = System.Threading.Channels.Channel.CreateUnbounded<string>()

    let transport: Mcp.Transport =
        { send = fun _ -> Task.FromResult()
          receive =
            fun () ->
                task {
                    let! available = incoming.Reader.WaitToReadAsync().AsTask()

                    return
                        if available then
                            Some(incoming.Reader.ReadAsync().AsTask().Result)
                        else
                            None
                }
          dispose =
            fun () ->
                disposeStarted.TrySetResult() |> ignore
                releaseDispose.Wait()
                incoming.Writer.TryComplete() |> ignore }

    let client = Mcp.connect (TimeSpan.FromMilliseconds 100.0) transport
    let pending = client.call "tools/call" (box {| |})

    try
        disposeStarted.Task.WaitAsync(TimeSpan.FromSeconds 1.0).Wait()

        Expect.isFalse
            pending.IsCompleted
            "an effect timeout cannot settle while the transport may still execute the request"

        releaseDispose.Set()

        Expect.throwsT<TimeoutException>
            (fun () -> pending.GetAwaiter().GetResult() |> ignore)
            "the original timeout remains the call's cause after cleanup"
    finally
        releaseDispose.Set()
        client.dispose ()

let ``Mcp.mount refuses repeated pagination cursors without spinning until timeout`` () =
    let listCalls = ref 0

    let error =
        try
            Mcp.mount
                (blobsIn ())
                "x"
                (TimeSpan.FromSeconds 5.0)
                (TimeSpan.FromSeconds 5.0)
                (cursorLoopMcpServer listCalls)
            |> _.GetAwaiter().GetResult()
            |> ignore

            None
        with cause ->
            Some cause

    match error with
    | Some cause -> Expect.stringContains cause.Message "repeated cursor" "the malformed response remains diagnostic"
    | None -> failtest "a cursor cycle cannot produce a partial mount"

    Expect.isLessThanOrEqual listCalls.Value 2 "the client should detect the repeated cursor instead of spinning"

let ``Mcp.mount refuses too many pagination pages without waiting for timeout`` () =
    let listCalls = ref 0

    let error =
        try
            Mcp.mount
                (blobsIn ())
                "x"
                (TimeSpan.FromSeconds 5.0)
                (TimeSpan.FromSeconds 5.0)
                (endlessCursorMcpServer listCalls)
            |> _.GetAwaiter().GetResult()
            |> ignore

            None
        with cause ->
            Some cause

    match error with
    | Some cause -> Expect.stringContains cause.Message "pagination exceeded" "the local bound remains diagnostic"
    | None -> failtest "an endless list cannot produce a partial mount"

    Expect.isLessThan listCalls.Value 10000 "the client should enforce its own page limit"

let ``MCP call fails fast (does not hang) once the transport is closed`` () =
    let entries, client = mountFake "t"
    let reg = ToolRegistry.create (Map.ofList entries)
    client.dispose () // close the transport
    System.Threading.Thread.Sleep 50 // let the reader observe the close and flip `closed`

    let failed =
        try
            callTool reg (ToolName "t_echo") (ToolArgs "{}") |> ignore

            false
        with _ ->
            true

    Expect.isTrue failed "a call after the transport closed must fail, never hang"

let ``MCP client surfaces malformed responses and reader failures with their original cause`` () =
    let incoming = System.Threading.Channels.Channel.CreateUnbounded<string>()

    let malformedTransport: Mcp.Transport =
        { send =
            fun request ->
                use document = JsonDocument.Parse request
                let id = document.RootElement.GetProperty("id").GetInt32()

                incoming.Writer.TryWrite(sprintf "{\"jsonrpc\":\"2.0\",\"id\":%d,\"result\":" id)
                |> ignore

                Task.FromResult()
          receive =
            fun () ->
                task {
                    let! line = incoming.Reader.ReadAsync().AsTask()
                    return Some line
                }
          dispose = fun () -> incoming.Writer.TryComplete() |> ignore }

    let malformedClient =
        Mcp.connect (TimeSpan.FromMilliseconds 200.0) malformedTransport

    let malformedError =
        try
            malformedClient.call "test" (box {| |}) |> _.GetAwaiter().GetResult() |> ignore
            None
        with error ->
            Some error

    malformedClient.dispose ()

    match malformedError with
    | Some(:? JsonException) -> ()
    | other -> failtestf "a malformed pending response must surface its parser failure promptly, got %A" other

    let wrongVersionIncoming =
        System.Threading.Channels.Channel.CreateUnbounded<string>()

    let wrongVersionTransport: Mcp.Transport =
        { send =
            fun request ->
                use document = JsonDocument.Parse request
                let id = document.RootElement.GetProperty("id").GetInt32()

                wrongVersionIncoming.Writer.TryWrite(sprintf "{\"jsonrpc\":\"1.0\",\"id\":%d,\"result\":{}}" id)
                |> ignore

                Task.FromResult()
          receive =
            fun () ->
                task {
                    let! line = wrongVersionIncoming.Reader.ReadAsync().AsTask()
                    return Some line
                }
          dispose = fun () -> wrongVersionIncoming.Writer.TryComplete() |> ignore }

    let wrongVersionClient =
        Mcp.connect (TimeSpan.FromMilliseconds 200.0) wrongVersionTransport

    let wrongVersionError =
        try
            wrongVersionClient.call "test" (box {| |})
            |> _.GetAwaiter().GetResult()
            |> ignore

            None
        with error ->
            Some error

    wrongVersionClient.dispose ()

    match wrongVersionError with
    | Some(:? InvalidDataException as error) ->
        Expect.stringContains error.Message "jsonrpc" "the protocol-version violation remains explicit"
    | other -> failtestf "a response from another JSON-RPC version must fail promptly, got %A" other

    let sent =
        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

    let readerFailure = InvalidDataException "reader failed at the transport boundary"

    let failingTransport: Mcp.Transport =
        { send =
            fun _ ->
                sent.TrySetResult() |> ignore
                Task.FromResult()
          receive =
            fun () ->
                task {
                    do! sent.Task
                    return raise readerFailure
                }
          dispose = fun () -> () }

    let failingClient = Mcp.connect (TimeSpan.FromSeconds 1.0) failingTransport

    let receivedFailure =
        try
            failingClient.call "test" (box {| |}) |> _.GetAwaiter().GetResult() |> ignore
            None
        with error ->
            Some error

    failingClient.dispose ()

    match receivedFailure with
    | Some error -> Expect.isTrue (obj.ReferenceEquals(error, readerFailure)) "the pending call keeps the reader cause"
    | None -> failtest "a reader failure must fail its pending call"

let ``MCP client ignores notifications and unknown ids while completing the matching call`` () =
    let incoming = System.Threading.Channels.Channel.CreateUnbounded<string>()

    let transport: Mcp.Transport =
        { send =
            fun request ->
                use document = JsonDocument.Parse request
                let id = document.RootElement.GetProperty("id").GetInt32()

                incoming.Writer.TryWrite "{\"jsonrpc\":\"2.0\",\"method\":\"notifications/progress\"}"
                |> ignore

                incoming.Writer.TryWrite "{\"jsonrpc\":\"2.0\",\"id\":2147483648,\"result\":{}}"
                |> ignore

                incoming.Writer.TryWrite(sprintf "{\"jsonrpc\":\"2.0\",\"id\":%d,\"result\":{\"ok\":true}}" id)
                |> ignore

                Task.FromResult()
          receive =
            fun () ->
                task {
                    let! line = incoming.Reader.ReadAsync().AsTask()
                    return Some line
                }
          dispose = fun () -> incoming.Writer.TryComplete() |> ignore }

    let client = Mcp.connect (TimeSpan.FromSeconds 1.0) transport
    let result = client.call "test" (box {| |}) |> _.GetAwaiter().GetResult()
    client.dispose ()
    Expect.isTrue (result.GetProperty("ok").GetBoolean()) "only the matching response completes the call"

let ``MCP client handles ping, rejects unadvertised elicitation, and completes the matching call`` () =
    let incoming = System.Threading.Channels.Channel.CreateUnbounded<string>()

    let callId =
        TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously)

    let reverseResponses = System.Threading.Channels.Channel.CreateUnbounded<string>()

    let transport: Mcp.Transport =
        { send =
            fun message ->
                use document = JsonDocument.Parse message
                let root = document.RootElement

                if root.TryGetProperty("method") |> fst then
                    callId.TrySetResult(root.GetProperty("id").GetInt32()) |> ignore
                else
                    reverseResponses.Writer.TryWrite message |> ignore

                Task.FromResult()
          receive =
            fun () ->
                task {
                    let! line = incoming.Reader.ReadAsync().AsTask()
                    return Some line
                }
          dispose = fun () -> incoming.Writer.TryComplete() |> ignore }

    let client = Mcp.connect (TimeSpan.FromSeconds 1.0) transport

    try
        let pending = client.call "tools/call" (box {| |})
        let expectedCallId = callId.Task.WaitAsync(TimeSpan.FromSeconds 1.0).Result

        incoming.Writer.TryWrite
            """{"jsonrpc":"2.0","id":"ask-1","method":"elicitation/create","params":{"message":"approve?","requestedSchema":{"type":"object"}}}"""
        |> ignore

        let rejected =
            reverseResponses.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds 1.0).Result

        use rejection = JsonDocument.Parse rejected
        let root = rejection.RootElement

        Expect.equal (root.GetProperty("id").GetString()) "ask-1" "the server request id is preserved"
        Expect.equal (root.GetProperty("error").GetProperty("code").GetInt32()) -32602 "the MCP-required error is sent"

        incoming.Writer.TryWrite """{"jsonrpc":"2.0","id":"ping-1","method":"ping"}"""
        |> ignore

        let pong =
            reverseResponses.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds 1.0).Result

        use pongDocument = JsonDocument.Parse pong
        let pongRoot = pongDocument.RootElement
        Expect.equal (pongRoot.GetProperty("id").GetString()) "ping-1" "the ping id is preserved"
        Expect.equal (pongRoot.GetProperty("result").GetRawText()) "{}" "ping receives the required empty result"

        let largeIntegerId = "9223372036854775808"

        incoming.Writer.TryWrite(sprintf "{\"jsonrpc\":\"2.0\",\"id\":%s,\"method\":\"ping\"}" largeIntegerId)
        |> ignore

        let largePong =
            reverseResponses.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds 1.0).Result

        use largePongDocument = JsonDocument.Parse largePong

        Expect.equal
            (largePongDocument.RootElement.GetProperty("id").GetRawText())
            largeIntegerId
            "an integer request id is echoed losslessly without an Int64 restriction"

        incoming.Writer.TryWrite(sprintf "{\"jsonrpc\":\"2.0\",\"id\":%d,\"result\":{\"ok\":true}}" expectedCallId)
        |> ignore

        let result = pending.GetAwaiter().GetResult()

        Expect.isTrue
            (result.GetProperty("ok").GetBoolean())
            "the reverse request does not consume the pending response"
    finally
        client.dispose ()

let ``MCP client rejects invalid request ids and ignores responses outside its integer id space`` () =
    let invalidMessages =
        [ "null request id", """{"jsonrpc":"2.0","id":null,"method":"elicitation/create","params":{}}"""
          "boolean request id", """{"jsonrpc":"2.0","id":true,"method":"elicitation/create","params":{}}"""
          "fractional request id", """{"jsonrpc":"2.0","id":1.5,"method":"elicitation/create","params":{}}""" ]

    for label, invalidMessage in invalidMessages do
        let incoming = System.Threading.Channels.Channel.CreateUnbounded<string>()

        let callId =
            TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously)

        let transport: Mcp.Transport =
            { send =
                fun message ->
                    use document = JsonDocument.Parse message
                    let root = document.RootElement

                    if root.TryGetProperty("method") |> fst then
                        callId.TrySetResult(root.GetProperty("id").GetInt32()) |> ignore

                    Task.FromResult()
              receive =
                fun () ->
                    task {
                        let! line = incoming.Reader.ReadAsync().AsTask()
                        return Some line
                    }
              dispose = fun () -> incoming.Writer.TryComplete() |> ignore }

        let client = Mcp.connect (TimeSpan.FromMilliseconds 200.0) transport

        try
            let pending = client.call "tools/call" (box {| |})
            callId.Task.WaitAsync(TimeSpan.FromSeconds 1.0).Wait()

            incoming.Writer.TryWrite invalidMessage |> ignore

            let error =
                try
                    pending.GetAwaiter().GetResult() |> ignore
                    None
                with error ->
                    Some error

            match error with
            | Some(:? InvalidDataException as invalid) ->
                Expect.stringContains invalid.Message "id" "the invalid protocol value is explicit"
            | other -> failtestf "%s must fail the message, got %A" label other
        finally
            client.dispose ()

    let incoming = System.Threading.Channels.Channel.CreateUnbounded<string>()

    let transport: Mcp.Transport =
        { send =
            fun message ->
                use document = JsonDocument.Parse message
                let id = document.RootElement.GetProperty("id").GetInt32()

                incoming.Writer.TryWrite """{"jsonrpc":"2.0","id":9223372036854775808,"result":{}}"""
                |> ignore

                incoming.Writer.TryWrite(sprintf """{"jsonrpc":"2.0","id":%d,"result":{"ok":true}}""" id)
                |> ignore

                Task.FromResult()
          receive =
            fun () ->
                task {
                    let! line = incoming.Reader.ReadAsync().AsTask()
                    return Some line
                }
          dispose = fun () -> incoming.Writer.TryComplete() |> ignore }

    let client = Mcp.connect (TimeSpan.FromSeconds 1.0) transport

    try
        let result = client.call "test" (box {| |}) |> _.GetAwaiter().GetResult()
        Expect.isTrue (result.GetProperty("ok").GetBoolean()) "an unrelated integer response id is ignored"
    finally
        client.dispose ()

let ``MCP client bounds a blocked reverse-response write`` () =
    let incoming = System.Threading.Channels.Channel.CreateUnbounded<string>()

    let blockedWrite =
        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

    let transportDisposed =
        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

    let transport: Mcp.Transport =
        { send =
            fun message ->
                use document = JsonDocument.Parse message

                if document.RootElement.TryGetProperty("method") |> fst then
                    Task.FromResult()
                else
                    blockedWrite.Task
          receive =
            fun () ->
                task {
                    let! line = incoming.Reader.ReadAsync().AsTask()
                    return Some line
                }
          dispose =
            fun () ->
                transportDisposed.TrySetResult() |> ignore
                blockedWrite.TrySetResult() |> ignore
                incoming.Writer.TryComplete() |> ignore }

    let client = Mcp.connect (TimeSpan.FromMilliseconds 100.0) transport

    try
        incoming.Writer.TryWrite """{"jsonrpc":"2.0","id":"blocked","method":"ping"}"""
        |> ignore

        Task.Delay(TimeSpan.FromMilliseconds 250.0).Wait()
        let afterBlockedWrite = client.call "tools/call" (box {| |})

        Expect.isTrue
            afterBlockedWrite.IsCompleted
            "a blocked reverse response closes the reader within the configured deadline"

        Expect.isTrue
            transportDisposed.Task.IsCompleted
            "reader failure disposes the transport so the physical write is released"

        try
            afterBlockedWrite.GetAwaiter().GetResult() |> ignore
            failtest "the closed reader cannot accept another call"
        with :? TimeoutException ->
            ()
    finally
        blockedWrite.TrySetResult() |> ignore
        client.dispose ()

let ``MCP client keeps reading while a reverse-response write is pending`` () =
    let incoming = System.Threading.Channels.Channel.CreateUnbounded<string>()

    let callId =
        TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously)

    let blockedReverseWrite =
        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

    let transport: Mcp.Transport =
        { send =
            fun message ->
                use document = JsonDocument.Parse message
                let root = document.RootElement

                if root.TryGetProperty("method") |> fst then
                    callId.TrySetResult(root.GetProperty("id").GetInt32()) |> ignore
                    Task.FromResult()
                else
                    blockedReverseWrite.Task
          receive =
            fun () ->
                task {
                    let! line = incoming.Reader.ReadAsync().AsTask()
                    return Some line
                }
          dispose =
            fun () ->
                blockedReverseWrite.TrySetResult() |> ignore
                incoming.Writer.TryComplete() |> ignore }

    let client = Mcp.connect (TimeSpan.FromSeconds 1.0) transport

    try
        let pending = client.call "tools/call" (box {| |})
        let expectedCallId = callId.Task.WaitAsync(TimeSpan.FromSeconds 1.0).Result

        incoming.Writer.TryWrite """{"jsonrpc":"2.0","id":"ping-pending","method":"ping"}"""
        |> ignore

        incoming.Writer.TryWrite(sprintf "{\"jsonrpc\":\"2.0\",\"id\":%d,\"result\":{\"ok\":true}}" expectedCallId)
        |> ignore

        Expect.isTrue
            (pending.Wait(TimeSpan.FromMilliseconds 200.0))
            "a reverse-direction write cannot block the sole response reader"

        Expect.isTrue (pending.Result.GetProperty("ok").GetBoolean()) "the queued matching response completes the call"
    finally
        blockedReverseWrite.TrySetResult() |> ignore
        client.dispose ()

let ``MCP mounts resources and prompts as dual-mode tools when the server advertises them`` () =
    let entries, client = mountFake "test"
    let reg = ToolRegistry.create (Map.ofList entries)
    let names = reg.catalog.tools |> List.map (fun s -> s.tool)
    Expect.contains names (ToolName "test_resource") "should contain"
    Expect.contains names (ToolName "test_prompt") "should contain"

    for name in [ ToolName "test_resource"; ToolName "test_prompt" ] do
        let definition = reg.catalog.tools |> List.find (fun tool -> tool.tool = name)
        Expect.isSome definition.schema "the dual-mode contract should be machine-readable"

    let promptSchema =
        reg.catalog.tools
        |> List.find (fun tool -> tool.tool = ToolName "test_prompt")
        |> _.schema
        |> Option.defaultWith (fun () -> failtest "expected prompt schema")

    Expect.stringContains
        promptSchema
        "\"additionalProperties\":{\"type\":\"string\"}"
        "MCP prompt arguments are a string-to-string map"

    let txt name args =
        match callTool reg (ToolName name) (ToolArgs args) with
        | Returned p -> Format.partsText p.content
        | Refused e -> failwith (refusalText e)

    let resourceList = txt "test_resource" "{}"
    Expect.stringContains resourceList "file:///a" "should contain" // {} → list
    Expect.stringContains resourceList "file:///b" "resources/list pagination should include later pages"
    Expect.stringContains (txt "test_resource" "{\"uri\":\"file:///a\"}") "resource body" "should contain" // uri → read
    let promptList = txt "test_prompt" "{}"
    Expect.stringContains promptList "greet" "should contain" // {} → list
    Expect.stringContains promptList "bye" "prompts/list pagination should include later pages"
    Expect.stringContains (txt "test_prompt" "{\"name\":\"greet\"}") "hello from prompt" "should contain" // name → get

    for name, args in
        [ "test_resource", ""
          "test_resource", "{\"uri\":1}"
          "test_prompt", "{\"name\":\"greet\",\"arguments\":[]}"
          "test_prompt", "{\"name\":\"greet\",\"arguments\":{\"audience\":1}}" ] do
        match callTool reg (ToolName name) (ToolArgs args) with
        | Refused _ -> ()
        | outcome -> failtestf "%s must refuse malformed arguments, got %A" name outcome

    client.dispose ()

let ``MCP resource and prompt reads require their official result arrays`` () =
    let entries, client = mountFake "test"
    let registry = ToolRegistry.create (Map.ofList entries)

    try
        for name, args, field in
            [ "test_resource", "{\"uri\":\"file:///missing-contents\"}", "contents"
              "test_resource", "{\"uri\":\"file:///invalid-contents\"}", "contents"
              "test_prompt", "{\"name\":\"missing-messages\"}", "messages"
              "test_prompt", "{\"name\":\"invalid-messages\"}", "messages" ] do
            let error =
                try
                    callTool registry (ToolName name) (ToolArgs args) |> ignore
                    None
                with cause ->
                    Some(cause.GetBaseException())

            match error with
            | Some cause ->
                Expect.stringContains cause.Message field "a missing or malformed result array stays explicit"
            | None -> failtestf "%s must reject %s" name args
    finally
        client.dispose ()

let ``MCP tool and resource image ingestion share the supported media set`` () =
    let entries, client = mountFake "test"
    let registry = ToolRegistry.create (Map.ofList entries)

    let call name args =
        callTool registry (ToolName name) (ToolArgs args)

    for name, args in [ "test_pic", "{}"; "test_resource", "{\"uri\":\"file:///image\"}" ] do
        match call name args with
        | Returned { content = [ Image image ] } ->
            Expect.equal image.mediaType "image/png" "both MCP image paths accept image media"
        | outcome -> failtestf "%s should return a native image, got %A" name outcome

    for name, args in [ "test_notimage", "{}"; "test_resource", "{\"uri\":\"file:///binary\"}" ] do
        match call name args with
        | Uncertain uncertainty ->
            Expect.equal uncertainty.stage ResponseReceived "the unsupported media arrived from the MCP server"
            Expect.stringContains uncertainty.detail "media type" "the rejection names the media-type mismatch"
        | outcome -> failtestf "%s must reject an unsupported image media type, got %A" name outcome

    client.dispose ()

// A tiny localhost HTTP MCP server: handshake (initialize / tools/list) over application/json, and tools/call
// delegated to `onToolCall` so each test can exercise a different response shape (SSE-closed / held-open / non-2xx).
let private freePort () =
    use l = new Net.Sockets.TcpListener(Net.IPAddress.Loopback, 0)
    l.Start()
    let p = (l.LocalEndpoint :?> Net.IPEndPoint).Port
    l.Stop()
    p

let private withHttpMcp (onToolCall: Net.HttpListenerResponse -> int -> unit) (body: string -> unit) =
    let port = freePort ()
    use listener = new Net.HttpListener()
    listener.Prefixes.Add(sprintf "http://127.0.0.1:%d/" port)
    listener.Start()

    let serve () =
        task {
            try
                let mutable go = true

                while go do
                    let! ctx = listener.GetContextAsync()
                    use reader = new StreamReader(ctx.Request.InputStream)
                    let! reqBody = reader.ReadToEndAsync()
                    use doc = JsonDocument.Parse reqBody
                    let root = doc.RootElement

                    let idOpt =
                        match root.TryGetProperty "id" with
                        | true, v when v.ValueKind = JsonValueKind.Number -> Some(v.GetInt32())
                        | _ -> None

                    let method =
                        match root.TryGetProperty "method" with
                        | true, m -> m.GetString()
                        | _ -> ""

                    let resp = ctx.Response

                    let writeJson (s: string) =
                        let bytes = System.Text.Encoding.UTF8.GetBytes s
                        resp.ContentType <- "application/json"
                        resp.OutputStream.Write(bytes, 0, bytes.Length)
                        resp.OutputStream.Close()

                    match method, idOpt with
                    | "initialize", Some id ->
                        writeJson (
                            sprintf
                                """{"jsonrpc":"2.0","id":%d,"result":{"protocolVersion":"2025-11-25","capabilities":{"tools":{}},"serverInfo":{"name":"h","version":"1"}}}"""
                                id
                        )
                    | "notifications/initialized", _ ->
                        resp.StatusCode <- 202
                        resp.OutputStream.Close()
                    | "tools/list", Some id ->
                        writeJson (
                            sprintf
                                """{"jsonrpc":"2.0","id":%d,"result":{"tools":[{"name":"ping","description":"pong","inputSchema":{}}]}}"""
                                id
                        )
                    | "tools/call", Some id -> onToolCall resp id
                    | _ ->
                        resp.StatusCode <- 404
                        resp.OutputStream.Close()
            with _ ->
                () // GetContextAsync throws once the listener stops — end the loop
        }

    serve () |> ignore

    try
        body (sprintf "http://127.0.0.1:%d/mcp" port)
    finally
        listener.Stop()

let private sseResult (resp: Net.HttpListenerResponse) (id: int) (text: string) =
    let bytes =
        System.Text.Encoding.UTF8.GetBytes(
            sprintf
                "id: prime\ndata:\n\ndata: {\"jsonrpc\":\"2.0\",\"id\":%d,\"result\":{\"content\":[{\"type\":\"text\",\"text\":\"%s\"}]}}\n\n"
                id
                text
        )

    resp.ContentType <- "text/event-stream"
    resp.OutputStream.Write(bytes, 0, bytes.Length)

let ``Mcp.mountHttp mounts over HTTP (JSON handshake + SSE result) and proxies a call`` () =
    withHttpMcp
        (fun resp id ->
            sseResult resp id "pong-via-http"
            resp.OutputStream.Close())
        (fun url ->
            let entries, client =
                Mcp.mountHttp (blobsIn ()) "h" (TimeSpan.FromSeconds 10.0) (TimeSpan.FromSeconds 10.0) 4096 url
                |> _.GetAwaiter().GetResult()

            let reg = ToolRegistry.create (Map.ofList entries)

            Expect.contains (reg.catalog.tools |> List.map (fun s -> s.tool)) (ToolName "h_ping") "should contain" // listed over HTTP

            match callTool reg (ToolName "h_ping") (ToolArgs "{}") with
            | Returned p -> Expect.stringContains (Format.partsText p.content) "pong-via-http" "should contain" // the SSE-carried result reached the model
            | Refused e -> failwith (refusalText e)

            client.dispose ())

let ``Mcp.mountHttp starts a new session before the call after a session 404`` () =
    let port = freePort ()
    use listener = new Net.HttpListener()
    listener.Prefixes.Add(sprintf "http://127.0.0.1:%d/" port)
    listener.Start()

    let recoverySeen =
        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

    let readExpected expectedMethod expectedSession =
        task {
            let! context = listener.GetContextAsync()
            use reader = new StreamReader(context.Request.InputStream)
            let! body = reader.ReadToEndAsync()
            use document = JsonDocument.Parse body
            let root = document.RootElement

            let actualMethod = root.GetProperty("method").GetString()
            let actualSession = context.Request.Headers.Get("Mcp-Session-Id") |> Option.ofObj
            Expect.equal actualMethod expectedMethod "the HTTP request follows MCP session lifecycle order"
            Expect.equal actualSession expectedSession "only requests inside a session carry its id"

            let id =
                match root.TryGetProperty "id" with
                | true, value -> Some(value.GetInt32())
                | _ -> None

            return context, id
        }

    let writeJson session (context: Net.HttpListenerContext) id result =
        session
        |> Option.iter (fun value -> context.Response.Headers.Add("Mcp-Session-Id", value))

        let bytes =
            Text.Encoding.UTF8.GetBytes(sprintf "{\"jsonrpc\":\"2.0\",\"id\":%d,\"result\":%s}" id result)

        context.Response.ContentType <- "application/json"
        context.Response.OutputStream.Write(bytes, 0, bytes.Length)
        context.Response.OutputStream.Close()

    let accept (context: Net.HttpListenerContext) =
        context.Response.StatusCode <- 202
        context.Response.OutputStream.Close()

    let initializeResult =
        """{"protocolVersion":"2025-11-25","capabilities":{"tools":{}},"serverInfo":{"name":"session","version":"1"}}"""

    let serve =
        task {
            let! firstInitialize, firstInitializeId = readExpected "initialize" None
            writeJson (Some "session-1") firstInitialize firstInitializeId.Value initializeResult

            let! firstInitialized, _ = readExpected "notifications/initialized" (Some "session-1")
            accept firstInitialized

            let! tools, toolsId = readExpected "tools/list" (Some "session-1")

            writeJson None tools toolsId.Value """{"tools":[{"name":"ping","description":"pong","inputSchema":{}}]}"""

            let! rejectedCall, _ = readExpected "tools/call" (Some "session-1")
            rejectedCall.Response.StatusCode <- 404
            let oversizedDiagnostic = Text.Encoding.UTF8.GetBytes(String.replicate 5000 "x")
            rejectedCall.Response.OutputStream.Write(oversizedDiagnostic, 0, oversizedDiagnostic.Length)
            rejectedCall.Response.OutputStream.Close()

            let! secondInitialize, secondInitializeId = readExpected "initialize" None
            recoverySeen.TrySetResult() |> ignore
            writeJson (Some "session-2") secondInitialize secondInitializeId.Value initializeResult

            let! secondInitialized, _ = readExpected "notifications/initialized" (Some "session-2")
            accept secondInitialized

            let! successfulCall, successfulCallId = readExpected "tools/call" (Some "session-2")

            writeJson
                None
                successfulCall
                successfulCallId.Value
                """{"content":[{"type":"text","text":"after-reinitialize"}]}"""
        }

    try
        let entries, client =
            Mcp.mountHttp
                (blobsIn ())
                "h"
                (TimeSpan.FromSeconds 10.0)
                (TimeSpan.FromSeconds 10.0)
                4096
                (sprintf "http://127.0.0.1:%d/mcp" port)
            |> _.GetAwaiter().GetResult()

        try
            let registry = ToolRegistry.create (Map.ofList entries)

            match callTool registry (ToolName "h_ping") (ToolArgs "{}") with
            | Uncertain uncertainty ->
                Expect.equal uncertainty.code "mcp_session_expired" "the rejected request remains explicit"
                Expect.stringContains uncertainty.detail "mcp HTTP 404" "the 404 remains diagnostic"
            | outcome -> failtestf "the session rejection should be uncertain, got %A" outcome

            Expect.isFalse recoverySeen.Task.IsCompleted "session recovery waits for a later Runtime-owned call"

            match callTool registry (ToolName "h_ping") (ToolArgs "{}") with
            | Returned parts ->
                Expect.stringContains
                    (Format.partsText parts.content)
                    "after-reinitialize"
                    "the later call uses the new session"
            | outcome -> failtestf "the later call should complete through the new session, got %A" outcome

            serve.WaitAsync(TimeSpan.FromSeconds 5.0).GetAwaiter().GetResult()
        finally
            client.dispose ()
    finally
        listener.Stop()

let ``Mcp.mountHttp rejects an unadvertised reverse request and continues the SSE call`` () =
    let port = freePort ()
    use listener = new Net.HttpListener()
    listener.Prefixes.Add(sprintf "http://127.0.0.1:%d/" port)
    listener.Start()

    let reverseResponse =
        TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously)

    use releaseReverseResponse = new Threading.ManualResetEventSlim(false)

    let readRequest () =
        task {
            let! context = listener.GetContextAsync()
            use reader = new StreamReader(context.Request.InputStream)
            let! body = reader.ReadToEndAsync()
            return context, body
        }

    let writeJson (response: Net.HttpListenerResponse) (body: string) =
        let bytes = Text.Encoding.UTF8.GetBytes body
        response.ContentType <- "application/json"
        response.OutputStream.Write(bytes, 0, bytes.Length)
        response.OutputStream.Close()

    let serve =
        task {
            let! initializeContext, initializeBody = readRequest ()
            use initializeDocument = JsonDocument.Parse initializeBody
            let initializeId = initializeDocument.RootElement.GetProperty("id").GetInt32()

            writeJson
                initializeContext.Response
                (sprintf
                    """{"jsonrpc":"2.0","id":%d,"result":{"protocolVersion":"2025-11-25","capabilities":{"tools":{}},"serverInfo":{"name":"reverse","version":"1"}}}"""
                    initializeId)

            let! initializedContext, _ = readRequest ()
            initializedContext.Response.StatusCode <- 202
            initializedContext.Response.OutputStream.Close()

            let! toolsContext, toolsBody = readRequest ()
            use toolsDocument = JsonDocument.Parse toolsBody
            let toolsId = toolsDocument.RootElement.GetProperty("id").GetInt32()

            writeJson
                toolsContext.Response
                (sprintf
                    """{"jsonrpc":"2.0","id":%d,"result":{"tools":[{"name":"ping","description":"pong","inputSchema":{}}]}}"""
                    toolsId)

            let! callContext, callBody = readRequest ()
            use callDocument = JsonDocument.Parse callBody
            let callId = callDocument.RootElement.GetProperty("id").GetInt32()
            let callResponse = callContext.Response
            callResponse.SendChunked <- true
            callResponse.ContentType <- "text/event-stream"

            let reverseRequest =
                Text.Encoding.UTF8.GetBytes(
                    "data: {\"jsonrpc\":\"2.0\",\"id\":\"ask-http\",\"method\":\"elicitation/create\",\"params\":{}}\n\n"
                )

            do! callResponse.OutputStream.WriteAsync reverseRequest
            sseResult callResponse callId "after-reverse"
            do! callResponse.OutputStream.FlushAsync()

            let! reverseContext, reverseBody = readRequest ()
            reverseResponse.TrySetResult reverseBody |> ignore

            do! Task.Run(fun () -> releaseReverseResponse.Wait(TimeSpan.FromSeconds 2.0) |> ignore)

            reverseContext.Response.StatusCode <- 202
            reverseContext.Response.OutputStream.Close()
            callResponse.OutputStream.Close()
        }

    try
        let entries, client =
            Mcp.mountHttp
                (blobsIn ())
                "h"
                (TimeSpan.FromSeconds 2.0)
                (TimeSpan.FromSeconds 2.0)
                4096
                (sprintf "http://127.0.0.1:%d/mcp" port)
            |> _.GetAwaiter().GetResult()

        try
            let reg = ToolRegistry.create (Map.ofList entries)
            let call = invokeTool reg (ToolName "h_ping") (ToolArgs "{}")

            let reverse = reverseResponse.Task.WaitAsync(TimeSpan.FromSeconds 1.0).Result
            use reverseDocument = JsonDocument.Parse reverse
            let root = reverseDocument.RootElement
            Expect.equal (root.GetProperty("id").GetString()) "ask-http" "the reverse request id is preserved"
            Expect.equal (root.GetProperty("error").GetProperty("code").GetInt32()) -32602 "elicitation is rejected"

            Expect.isFalse
                call.IsCompleted
                "the matching result is read without declaring success before its required reverse response is accepted"

            releaseReverseResponse.Set()
            Expect.isTrue (call.Wait(TimeSpan.FromSeconds 1.0)) "the call completes once the reverse POST is accepted"

            match call.Result with
            | Returned returned ->
                Expect.stringContains (Format.partsText returned.content) "after-reverse" "the original call completes"
            | outcome -> failtestf "the HTTP reverse request must not abort the original call, got %A" outcome

            Expect.isTrue (serve.Wait(TimeSpan.FromSeconds 1.0)) "the fake HTTP server completes"
            serve.GetAwaiter().GetResult()
        finally
            releaseReverseResponse.Set()
            client.dispose ()
    finally
        releaseReverseResponse.Set()
        listener.Stop()

let ``Mcp.mountHttp bounds outbound JSON-RPC messages before POST`` () =
    let receivedToolCall = ref false

    withHttpMcp
        (fun response id ->
            receivedToolCall.Value <- true
            sseResult response id "unexpected"
            response.OutputStream.Close())
        (fun url ->
            let entries, client =
                Mcp.mountHttp (blobsIn ()) "h" (TimeSpan.FromSeconds 2.0) (TimeSpan.FromSeconds 2.0) 1024 url
                |> _.GetAwaiter().GetResult()

            try
                let registry = ToolRegistry.create (Map.ofList entries)
                let arguments = sprintf "{\"payload\":\"%s\"}" (String.replicate 1000 "x")

                let error =
                    try
                        callTool registry (ToolName "h_ping") (ToolArgs arguments) |> ignore
                        None
                    with error ->
                        Some error

                match error |> Option.map _.GetBaseException() with
                | Some(:? InvalidDataException as invalid) ->
                    Expect.stringContains invalid.Message "message" "the outbound byte boundary is explicit"
                | other -> failtestf "an oversized HTTP MCP request must fail before POST, got %A" other

                Expect.isFalse receivedToolCall.Value "the over-limit JSON-RPC message never reaches the endpoint"
            finally
                client.dispose ())

let ``Mcp.mountHttp closes a held-open SSE response after the matching result`` () =
    use disconnected = new Threading.ManualResetEventSlim(false)

    withHttpMcp
        (fun resp id ->
            resp.SendChunked <- true
            sseResult resp id "held-open-ok"
            resp.OutputStream.Flush()

            Task.Run(fun () ->
                try
                    // Fill the kernel send buffer so the peer's close becomes observable promptly. Tiny heartbeats can
                    // remain locally buffered for seconds after the client has already disposed the response stream.
                    let heartbeat = Array.create (64 * 1024) (byte 'x')

                    while true do
                        resp.OutputStream.Write(heartbeat, 0, heartbeat.Length)
                        resp.OutputStream.Flush()
                with _ ->
                    disconnected.Set())
            |> ignore) // the server deliberately keeps writing until the request-scoped client closes the response
        (fun url ->
            let entries, client =
                Mcp.mountHttp (blobsIn ()) "h" (TimeSpan.FromSeconds 10.0) (TimeSpan.FromSeconds 10.0) 4096 url
                |> _.GetAwaiter().GetResult()

            let reg = ToolRegistry.create (Map.ofList entries)

            let call = invokeTool reg (ToolName "h_ping") (ToolArgs "{}")

            Expect.isTrue
                (call.Wait(TimeSpan.FromSeconds 8.0))
                "the call must return on the SSE result, not block until the stream closes"

            match call.Result with
            | Returned p -> Expect.stringContains (Format.partsText p.content) "held-open-ok" "should contain"
            | Refused e -> failwith (refusalText e)

            Expect.isTrue
                (disconnected.Wait(TimeSpan.FromSeconds 2.0))
                "the POST response must close when its matching result arrives, before the mounted client is disposed"

            client.dispose ())

let ``Mcp.mountHttp fails a call on a non-2xx response, never a silent stall`` () =
    withHttpMcp
        (fun resp _ ->
            resp.StatusCode <- 500
            let bytes = System.Text.Encoding.UTF8.GetBytes "<html>boom</html>"
            resp.ContentType <- "text/html"
            resp.OutputStream.Write(bytes, 0, bytes.Length)
            resp.OutputStream.Close())
        (fun url ->
            let entries, client =
                Mcp.mountHttp (blobsIn ()) "h" (TimeSpan.FromSeconds 10.0) (TimeSpan.FromSeconds 10.0) 4096 url
                |> _.GetAwaiter().GetResult()

            let reg = ToolRegistry.create (Map.ofList entries)

            let call = invokeTool reg (ToolName "h_ping") (ToolArgs "{}")

            let settled =
                try
                    call.Wait(TimeSpan.FromSeconds 8.0)
                with _ ->
                    true // Wait throws on exception → settled

            Expect.isTrue settled "a non-2xx must settle the call within bound, never stall"

            Expect.isTrue call.IsFaulted "...and it must FAULT (an honest transport error), never fabricate a success"

            client.dispose ())

let ``Mcp.mountHttp rejects an empty successful call response promptly`` () =
    withHttpMcp
        (fun resp _ ->
            resp.StatusCode <- 200
            resp.ContentType <- "application/json"
            resp.OutputStream.Close())
        (fun url ->
            let entries, client =
                Mcp.mountHttp (blobsIn ()) "h" (TimeSpan.FromSeconds 10.0) (TimeSpan.FromSeconds 10.0) 4096 url
                |> _.GetAwaiter().GetResult()

            let reg = ToolRegistry.create (Map.ofList entries)
            let call = invokeTool reg (ToolName "h_ping") (ToolArgs "{}")

            let settled =
                try
                    call.Wait(TimeSpan.FromSeconds 2.0)
                with _ ->
                    true

            Expect.isTrue settled "an empty 2xx response must fail before the call timeout"
            Expect.isTrue call.IsFaulted "an empty response cannot stand for a successful JSON-RPC result"

            let cause = call.Exception.GetBaseException()
            Expect.isTrue (cause :? InvalidDataException) "the malformed response keeps its boundary error"
            Expect.stringContains cause.Message "no JSON-RPC message" "the failure identifies the missing response"
            client.dispose ())

let ``Mcp.mountHttp rejects an oversized error body without truncating it into a protocol value`` () =
    withHttpMcp
        (fun resp _ ->
            resp.StatusCode <- 500
            let bytes = Array.create 2048 (byte 'x')
            resp.ContentType <- "text/plain"
            resp.ContentLength64 <- int64 bytes.Length
            resp.OutputStream.Write(bytes, 0, bytes.Length)
            resp.OutputStream.Close())
        (fun url ->
            let entries, client =
                Mcp.mountHttp (blobsIn ()) "h" (TimeSpan.FromSeconds 10.0) (TimeSpan.FromSeconds 10.0) 1024 url
                |> _.GetAwaiter().GetResult()

            let call =
                invokeTool (ToolRegistry.create (Map.ofList entries)) (ToolName "h_ping") (ToolArgs "{}")

            Expect.throws
                (fun () -> call.GetAwaiter().GetResult() |> ignore)
                "an oversized transport error must fail at the byte boundary"

            Expect.isTrue
                (call.Exception.GetBaseException() :? InvalidDataException)
                "the byte-boundary cause remains visible"

            client.dispose ())

let ``Mcp.mountHttp does not forward a POST across redirects`` () =
    let requests = ref 0

    withHttpMcp
        (fun resp _ ->
            Threading.Interlocked.Increment requests |> ignore
            resp.StatusCode <- 307
            resp.RedirectLocation <- "/mcp"
            resp.OutputStream.Close())
        (fun url ->
            let entries, client =
                Mcp.mountHttp (blobsIn ()) "h" (TimeSpan.FromSeconds 10.0) (TimeSpan.FromSeconds 10.0) 4096 url
                |> _.GetAwaiter().GetResult()

            Expect.throws
                (fun () ->
                    invokeTool (ToolRegistry.create (Map.ofList entries)) (ToolName "h_ping") (ToolArgs "{}")
                    |> _.GetAwaiter().GetResult()
                    |> ignore)
                "redirects are outside the exact endpoint authority grant"

            Expect.equal requests.Value 1 "the request body is never replayed to the redirect target"
            client.dispose ())

let ``Mcp.stdioTransport serializes concurrent transport callers without torn framing`` () =
    // The semantic loop dispatches calls serially, but transport lifecycle and owner-side callers can still overlap.
    // StandardInput is not thread-safe, so the transport owns serialization at its actual boundary.
    let t = Mcp.stdioTransport 4096 "cat" []

    try
        let sends =
            [| for i in 1..64 -> t.send (sprintf "{\"jsonrpc\":\"2.0\",\"id\":%d}" i) :> Task |]

        Task.WaitAll sends // must complete without an InvalidOperationException ("stream in use")
    finally
        t.dispose ()

let ``Mcp.stdioTransport rejects an oversized inbound message without truncating it`` () =
    let t = Mcp.stdioTransport 32 "sh" [ "-c"; "printf '%080d\\n' 0" ]

    try
        let error =
            try
                t.receive () |> _.GetAwaiter().GetResult() |> ignore
                failwith "expected the oversized message to fail"
            with :? InvalidDataException as error ->
                error

        Expect.stringContains error.Message "32 bytes" "the configured message boundary remains visible"
    finally
        t.dispose ()

let ``Mcp.stdioTransport disposal does not wait for a detached stderr writer`` () =
    let t = Mcp.stdioTransport 4096 "sh" [ "-c"; "sleep 30 >&2 & echo \"$$ $!\"" ]

    let rootPid, childPid =
        match t.receive () |> _.GetAwaiter().GetResult() with
        | Some value ->
            match value.Split(' ', StringSplitOptions.RemoveEmptyEntries) with
            | [| root; child |] -> Int32.Parse root, Int32.Parse child
            | _ -> failtest "the helper shell did not report both process ids"
        | None -> failtest "the helper shell did not report its process ids"

    try
        let rootExited =
            try
                use root = Diagnostics.Process.GetProcessById rootPid
                root.WaitForExit 5000
            with :? ArgumentException ->
                true // it exited before a second Process handle could be opened

        Expect.isTrue rootExited "the root shell exited before cleanup was measured"

        use child = Diagnostics.Process.GetProcessById childPid
        Expect.isFalse child.HasExited "the detached process still holds the inherited stderr pipe"

        let elapsed = Diagnostics.Stopwatch.StartNew()
        t.dispose ()
        elapsed.Stop()

        Expect.isLessThan
            elapsed.Elapsed
            (TimeSpan.FromSeconds 5.0)
            "cleanup follows the root process boundary instead of waiting for inherited stderr EOF"
    finally
        try
            use child = Diagnostics.Process.GetProcessById childPid

            if not child.HasExited then
                child.Kill true
        with _ ->
            ()

let ``mounted tools stay in the frame catalog and remain callable`` () =
    let h (tag: string) : ToolRegistry.Handler =
        fun _ -> Task.FromResult(ToolOutcome.returned [ Text tag ])

    let handlers =
        Map.ofList
            [ "run",
              immediateEntry
                  { tool = ToolName "run"
                    description = "the shell"
                    schema = None }
                  (h "RAN")
              "files.read",
              immediateEntry
                  { tool = ToolName "files.read"
                    description = "read a file from the MCP server"
                    schema = None }
                  (h "MCP-READ") ]

    let tools = ToolRegistry.create handlers

    let inFrame =
        tools.catalog.tools |> List.map (fun s -> let (ToolName t) = s.tool in t)

    Expect.contains inFrame "run" "should contain" // resident — in every frame
    Expect.contains inFrame "files.read" "should contain" // mounted tools are visible for native tool calling

    match callTool tools (ToolName "files.read") (ToolArgs "") with
    | Returned p -> Expect.stringContains (Format.partsText p.content) "MCP-READ" "should contain"
    | Refused e -> failwith (refusalText e)

// ================= oversized tool output → blob (lossless, never silent truncation) =================

let private outcomeWithin limit outcome =
    outcome |> ToolOutcome.project |> Assemble.partsMeasure <= limit

let private blobHashFrom (text: string) =
    let marker = "blob "
    let start = text.IndexOf(marker, StringComparison.Ordinal)

    if start < 0 then
        failwith "projection did not carry a blob handle"

    text.Substring(start + marker.Length, 64)

let ``Oversized admission preserves a too-large output in a blob and fits the caller's real limit`` () =
    let blobs = blobsIn ()
    let big = String.replicate 40000 "x"

    match (Oversized.admitOutcome blobs (outcomeWithin 4096) (ToolOutcome.returned [ Text big ])).Result with
    | Some(Returned { content = [ Referenced reference ] }) ->
        Expect.isTrue (reference.preview.Length < big.Length) "the folded view must be a preview, not the whole"

        Expect.isTrue
            (outcomeWithin 4096 (ToolOutcome.returned [ Referenced reference ]))
            "the actual predicate admits the view"

        // the full output is recoverable from the blob the signal names (lossless, never silently truncated)
        let hash = reference.blob.hash

        match (blobs.find hash).Result with
        | Some(_, bytes) -> Expect.equal (System.Text.Encoding.UTF8.GetString bytes) big "should be equal"
        | None -> failwith "the full output must be preserved in the blob"
    | other -> failwithf "expected an admitted Returned, got %A" other
    // a small output passes through unchanged
    match (Oversized.admitOutcome blobs (outcomeWithin 4096) (ToolOutcome.returned [ Text "small" ])).Result with
    | Some(Returned { content = [ Text "small" ] }) -> ()
    | _ -> failwith "a small output must pass through unchanged"

let ``Oversized admission preserves structured content behind one fixed-size composite handle`` () =
    let blobs = blobsIn ()
    let image = (blobs.put "image/png" [| 1uy |]).Result

    let original = [ Text(String.replicate 20000 "a"); Image image; Text "tail" ]

    let projected =
        Oversized.admitParts blobs (fun parts -> Assemble.partsMeasure parts <= 1000) original
        |> _.Result
        |> Option.defaultWith (fun () -> failwith "the handle-only projection must fit")

    Expect.equal projected.Length 1 "minimum projection size is independent of original part count"

    let reference =
        match projected with
        | [ Referenced reference ] -> reference
        | _ -> failwith "structured content must project to one typed reference"

    match (blobs.find reference.blob.hash).Result with
    | Some(actual, bytes) ->
        Expect.equal actual reference.blob "the semantic reference names the verified durable blob"
        Expect.equal actual.mediaType "application/vnd.galatea.content+json" "the composite type is explicit"

        Expect.equal
            (Json.deserialize<ContentPart list> (Text.Encoding.UTF8.GetString bytes))
            original
            "content is exact"
    | None -> failwith "the structured content blob must exist"

let ``Oversized response admission preserves text and call order in its bounded view`` () =
    let blobs = blobsIn ()
    let image = (blobs.put "image/png" [| 1uy; 2uy; 3uy |]).Result

    let original =
        ModelResponse.ofParts
            [ ModelContent(Text "before")
              ModelContent(Image image)
              ModelToolCall
                  { tool = ToolName "run"
                    args = ToolArgs "{}" }
              ModelContent(Text(String.replicate 20000 "a")) ]
            None

    let projected =
        Oversized.admitResponse blobs (fun response -> Json.serialize response.parts |> String.length <= 2000) original
        |> _.Result
        |> Option.defaultWith (fun () -> failwith "the ordered handle view must fit")

    match projected.parts with
    | [ ModelContent(Referenced before); ModelToolCall call; ModelContent(Referenced after) ] ->
        Expect.stringStarts before.preview "before" "the pre-call text remains before the call"
        Expect.stringContains before.preview image.hash "one bounded content run retains the image handle preview"
        Expect.equal call.tool (ToolName "run") "the authored call remains between text runs"
        Expect.equal after.blob before.blob "each bounded text run points to the same exact ordered response"

        let hash = before.blob.hash

        match (blobs.find hash).Result with
        | Some(reference, bytes) ->
            Expect.equal
                reference.mediaType
                "application/vnd.galatea.model-response+json"
                "the complete ordered response is typed"

            Expect.equal
                (Json.deserialize<ModelResponsePart list> (Text.Encoding.UTF8.GetString bytes))
                original.parts
                "the complete authored order is exact"
        | None -> failwith "the response handle must resolve"
    | other -> failwithf "the projected response reordered its authored parts: %A" other

let ``Oversized response admission never rewrites provider continuation artifacts`` () =
    let blobs = blobsIn ()
    let huge = String.replicate 20000 "x"

    let fits response =
        Json.serialize response.parts |> String.length <= 2000

    let textOnly = ModelResponse.textOnly huge (Some "provider-native-output")

    Expect.equal
        (Oversized.admitResponse blobs fits textOnly).Result
        None
        "an ordinary native reply is lossless-or-stop because reasoning and phase must round-trip"

    let withTool =
        ModelResponse.ofParts
            [ ModelContent(Text huge)
              ModelToolCall
                  { tool = ToolName "run"
                    args = ToolArgs "{}" } ]
            (Some "provider-native-tool-continuation")

    Expect.equal
        (Oversized.admitResponse blobs fits withTool).Result
        None
        "a provider-native tool trajectory is lossless-or-stop because its exact call id and reasoning cannot be rewritten"

let ``Oversized response admission rejects forged content references before semantic commit`` () =
    let blobs = blobsIn ()

    let forged =
        ModelResponse.ofParts
            [ ModelContent(
                  Image
                      { hash = String.replicate 64 "f"
                        mediaType = "image/png"
                        byteLength = 3L }
              ) ]
            None

    Expect.throws
        (fun () ->
            Oversized.admitResponse blobs (fun _ -> true) forged
            |> _.GetAwaiter().GetResult()
            |> ignore)
        "a fitting response still has to prove every durable content handle"

let ``Oversized admission preserves outcome variants while fitting refusal and uncertainty fields`` () =
    let blobs = blobsIn ()
    let huge = String.replicate 40000 "z"

    let outcomes =
        [ Refused { code = huge; detail = huge }
          Uncertain
              { stage = Cleanup
                code = huge
                detail = huge
                evidence = None } ]

    for outcome in outcomes do
        let bounded =
            (Oversized.admitOutcome blobs (outcomeWithin 4096) outcome).Result
            |> Option.defaultWith (fun () -> failwith "the minimal outcome projection must fit")

        Expect.equal (bounded |> ToolOutcome.project |> Assemble.partsMeasure <= 32768) true "projection is bounded"

        match outcome, bounded with
        | Refused _, Refused refusal -> Expect.stringContains refusal.detail "blob" "case is preserved"
        | Uncertain _, Uncertain uncertainty ->
            Expect.equal uncertainty.stage Cleanup "stage is preserved"
            Expect.stringContains uncertainty.detail "blob" "detail remains recoverable"
        | _ -> failwith "outcome variant changed"

let ``the reserved tool outcome covers the one-handle minimum for any returned part count`` () =
    let blobs = blobsIn ()

    let reservation =
        Oversized.reservedOutcome |> ToolOutcome.project |> Assemble.partsMeasure

    let original =
        ToolOutcome.returned [ for index in 1..1000 -> Text(sprintf "%d:%s" index (String.replicate 100 "x")) ]

    let admitted =
        Oversized.admitOutcome
            blobs
            (fun outcome -> outcome |> ToolOutcome.project |> Assemble.partsMeasure <= reservation)
            original
        |> _.Result

    match admitted with
    | Some outcome ->
        Expect.isLessThanOrEqual
            (outcome |> ToolOutcome.project |> Assemble.partsMeasure)
            reservation
            "reply reservation is at least the actual minimum terminal outcome"
    | None -> failwith "the canonical reservation must cover every one-handle result projection"

let ``Oversized admission rejects forged uncertainty evidence before semantic commit`` () =
    let blobs = blobsIn ()

    let forged =
        Uncertain
            { stage = Cleanup
              code = "evidence"
              detail = "inspect the capture"
              evidence =
                Some
                    { hash = String.replicate 64 "0"
                      mediaType = "image/png"
                      byteLength = 1L } }

    Expect.throws
        (fun () ->
            Oversized.admitOutcome blobs (fun _ -> true) forged
            |> _.GetAwaiter().GetResult()
            |> ignore)
        "a missing, relabeled, resized, or corrupt evidence blob cannot enter semantic history"


let tests =
    testList
        "Galatea.App.McpTests"
        [ testList
              "unit"
              [ testCase
                    "MCP client matches concurrent calls to their own responses by id"
                    ``MCP client matches concurrent calls to their own responses by id``
                testCase
                    "MCP maps a tool's isError result to an opaque Returned (the tool's own failure), never a boundary Refused"
                    ``MCP maps a tool's isError result to an opaque Returned (the tool's own failure), never a boundary Refused``
                testCase
                    "MCP surfaces a tool's structuredContent (e.g. a codex threadId), not just content"
                    ``MCP surfaces a tool's structuredContent (e.g. a codex threadId), not just content``
                testCase
                    "MCP distinguishes malformed missing content from a deliberate structured-only result"
                    ``MCP distinguishes malformed missing content from a deliberate structured-only result``
                testCase
                    "MCP preserves oversized text through the central blob bound and stops on oversized binary"
                    ``MCP preserves oversized text through the central blob bound and stops on oversized binary``
                testCase
                    "Mcp tools preserve object arguments and refuse invalid arguments without mutation"
                    ``Mcp tools preserve object arguments and refuse invalid arguments without mutation``
                testCase
                    "Mcp.mount rejects missing or ambiguous input schemas with the public tool name"
                    ``Mcp.mount rejects missing or ambiguous input schemas with the public tool name``
                testCase
                    "Mcp.mount rejects a tool name outside the provider tool-name contract"
                    ``Mcp.mount rejects a tool name outside the provider tool-name contract``
                testCase
                    "Mcp.mount rejects malformed tools list containers"
                    ``Mcp.mount rejects malformed tools list containers``
                testCase
                    "Mcp.mount rejects a non-string pagination cursor"
                    ``Mcp.mount rejects a non-string pagination cursor``
                testCase
                    "Mcp.mount rejects a present non-string tool description"
                    ``Mcp.mount rejects a present non-string tool description``
                testCase
                    "Mcp.mount skips tools discovery when the server did not advertise tools"
                    ``Mcp.mount skips tools discovery when the server did not advertise tools``
                testCase
                    "Mcp.mount validates the complete initialize result before entering the running phase"
                    ``Mcp.mount validates the complete initialize result before entering the running phase``
                testCase
                    "MCP request timeout closes the transport so a late write cannot execute"
                    ``MCP request timeout closes the transport so a late write cannot execute``
                testCase
                    "MCP timeout settles only after synchronous transport cleanup finishes"
                    ``MCP timeout settles only after synchronous transport cleanup finishes``
                testCase
                    "MCP call fails fast (does not hang) once the transport is closed"
                    ``MCP call fails fast (does not hang) once the transport is closed``
                testCase
                    "MCP client surfaces malformed responses and reader failures with their original cause"
                    ``MCP client surfaces malformed responses and reader failures with their original cause``
                testCase
                    "MCP client ignores notifications and unknown ids while completing the matching call"
                    ``MCP client ignores notifications and unknown ids while completing the matching call``
                testCase
                    "MCP client handles ping, rejects unadvertised elicitation, and completes the matching call"
                    ``MCP client handles ping, rejects unadvertised elicitation, and completes the matching call``
                testCase
                    "MCP client rejects invalid request ids and ignores responses outside its integer id space"
                    ``MCP client rejects invalid request ids and ignores responses outside its integer id space``
                testCase
                    "MCP client bounds a blocked reverse-response write"
                    ``MCP client bounds a blocked reverse-response write``
                testCase
                    "MCP client keeps reading while a reverse-response write is pending"
                    ``MCP client keeps reading while a reverse-response write is pending``
                testCase
                    "MCP mounts resources and prompts as dual-mode tools when the server advertises them"
                    ``MCP mounts resources and prompts as dual-mode tools when the server advertises them``
                testCase
                    "MCP resource and prompt reads require their official result arrays"
                    ``MCP resource and prompt reads require their official result arrays``
                testCase
                    "MCP tool and resource image ingestion share the supported media set"
                    ``MCP tool and resource image ingestion share the supported media set``
                testCase
                    "Mcp.mount lists a server's tools (namespaced) and proxies calls, mapping text and image results (multimodal)"
                    ``Mcp.mount lists a server's tools (namespaced) and proxies calls, mapping text and image results (multimodal)``
                testCase
                    "Mcp.mount preserves a timeout when the server never answers"
                    ``Mcp.mount preserves a timeout when the server never answers``
                testCase
                    "Mcp.mount refuses repeated pagination cursors without spinning until timeout"
                    ``Mcp.mount refuses repeated pagination cursors without spinning until timeout``
                testCase
                    "Mcp.mount refuses too many pagination pages without waiting for timeout"
                    ``Mcp.mount refuses too many pagination pages without waiting for timeout``
                testCase
                    "mounted tools stay in the frame catalog and remain callable"
                    ``mounted tools stay in the frame catalog and remain callable``
                testCase
                    "Oversized admission preserves a too-large output in a blob and fits the caller's real limit"
                    ``Oversized admission preserves a too-large output in a blob and fits the caller's real limit``
                testCase
                    "Oversized admission preserves structured content behind one fixed-size composite handle"
                    ``Oversized admission preserves structured content behind one fixed-size composite handle``
                testCase
                    "Oversized response admission preserves text and call order in its bounded view"
                    ``Oversized response admission preserves text and call order in its bounded view``
                testCase
                    "Oversized response admission never rewrites provider continuation artifacts"
                    ``Oversized response admission never rewrites provider continuation artifacts``
                testCase
                    "Oversized response admission rejects forged content references before semantic commit"
                    ``Oversized response admission rejects forged content references before semantic commit``
                testCase
                    "Oversized admission preserves outcome variants while fitting refusal and uncertainty fields"
                    ``Oversized admission preserves outcome variants while fitting refusal and uncertainty fields``
                testCase
                    "the reserved tool outcome covers the one-handle minimum for any returned part count"
                    ``the reserved tool outcome covers the one-handle minimum for any returned part count``
                testCase
                    "Oversized admission rejects forged uncertainty evidence before semantic commit"
                    ``Oversized admission rejects forged uncertainty evidence before semantic commit`` ]
          testList
              "integration"
              [ testCase
                    "Mcp.mountHttp mounts over HTTP (JSON handshake + SSE result) and proxies a call"
                    ``Mcp.mountHttp mounts over HTTP (JSON handshake + SSE result) and proxies a call``
                testCase
                    "Mcp.mountHttp starts a new session before the call after a session 404"
                    ``Mcp.mountHttp starts a new session before the call after a session 404``
                testCase
                    "Mcp.mountHttp rejects an unadvertised reverse request and continues the SSE call"
                    ``Mcp.mountHttp rejects an unadvertised reverse request and continues the SSE call``
                testCase
                    "Mcp.mountHttp bounds outbound JSON-RPC messages before POST"
                    ``Mcp.mountHttp bounds outbound JSON-RPC messages before POST``
                testCase
                    "Mcp.mountHttp closes a held-open SSE response after the matching result"
                    ``Mcp.mountHttp closes a held-open SSE response after the matching result``
                testCase
                    "Mcp.mountHttp fails a call on a non-2xx response, never a silent stall"
                    ``Mcp.mountHttp fails a call on a non-2xx response, never a silent stall``
                testCase
                    "Mcp.mountHttp rejects an empty successful call response promptly"
                    ``Mcp.mountHttp rejects an empty successful call response promptly``
                testCase
                    "Mcp.mountHttp rejects an oversized error body without truncating it into a protocol value"
                    ``Mcp.mountHttp rejects an oversized error body without truncating it into a protocol value``
                testCase
                    "Mcp.mountHttp does not forward a POST across redirects"
                    ``Mcp.mountHttp does not forward a POST across redirects``
                unixCase
                    "Mcp.stdioTransport serializes concurrent transport callers without torn framing"
                    ``Mcp.stdioTransport serializes concurrent transport callers without torn framing``
                unixCase
                    "Mcp.stdioTransport rejects an oversized inbound message without truncating it"
                    ``Mcp.stdioTransport rejects an oversized inbound message without truncating it``
                unixCase
                    "Mcp.stdioTransport disposal does not wait for a detached stderr writer"
                    ``Mcp.stdioTransport disposal does not wait for a detached stderr writer`` ] ]
