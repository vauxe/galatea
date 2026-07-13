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
let private fakeMcpServer () : Mcp.Transport =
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
                            """{"protocolVersion":"2025-06-18","capabilities":{"resources":{},"prompts":{}},"serverInfo":{"name":"fake","version":"1"}}"""
                    | "notifications/initialized" -> () // no id, no response
                    | "tools/list" ->
                        if cursor = "tools-2" then
                            respond
                                """{"tools":[{"name":"huge","description":"oversized text"},{"name":"bigimg","description":"oversized image"},{"name":"thread","description":"returns structuredContent"},{"name":"missing","description":"omits content"},{"name":"badcontent","description":"returns non-array content"},{"name":"structuredonly","description":"returns only structuredContent"}]}"""
                        else
                            respond
                                """{"tools":[{"name":"echo","description":"echoes its args"},{"name":"pic","description":"returns an image"},{"name":"boom","description":"fails"}],"nextCursor":"tools-2"}"""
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
                    | "resources/read" -> respond """{"contents":[{"uri":"file:///a","text":"resource body"}]}"""
                    | "prompts/list" ->
                        if cursor = "prompts-2" then
                            respond """{"prompts":[{"name":"bye","description":"a farewell"}]}"""
                        else
                            respond
                                """{"prompts":[{"name":"greet","description":"a greeting"}],"nextCursor":"prompts-2"}"""
                    | "prompts/get" ->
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
    match
        (Mcp.mount (blobsIn ()) prefix (TimeSpan.FromSeconds 10.0) (TimeSpan.FromSeconds 10.0) (fakeMcpServer ()))
            .Result
    with
    | Some r -> r
    | None -> failwith "mount should succeed against the fake server"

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
                            """{"protocolVersion":"2025-06-18","capabilities":{},"serverInfo":{"name":"loop","version":"1"}}"""
                    | "notifications/initialized" -> ()
                    | "tools/list" ->
                        System.Threading.Interlocked.Increment listCalls |> ignore
                        respond """{"tools":[{"name":"echo","description":"echoes"}],"nextCursor":"same"}"""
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
                            """{"protocolVersion":"2025-06-18","capabilities":{},"serverInfo":{"name":"endless","version":"1"}}"""
                    | "notifications/initialized" -> ()
                    | "tools/list" ->
                        let n = System.Threading.Interlocked.Increment listCalls

                        respond (
                            sprintf
                                """{"tools":[{"name":"echo%d","description":"echoes"}],"nextCursor":"page-%d"}"""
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
    Expect.contains names (ToolName "test.echo") "should contain" // namespaced "<prefix>.<tool>"
    Expect.contains names (ToolName "test.pic") "should contain"
    Expect.contains names (ToolName "test.thread") "tools/list pagination should mount later pages"

    match callTool reg (ToolName "test.echo") (ToolArgs "{\"msg\":\"hi\"}") with
    | Returned parts -> Expect.stringContains (Format.partsText parts.content) "echoed" "should contain" // the result is quarantined as a Returned
    | Refused e -> failwith ("echo should return: " + refusalText e)

    match callTool reg (ToolName "test.pic") (ToolArgs "{}") with
    | Returned { content = [ Image _ ] } -> () // an image block becomes a native Image part
    | _ -> failwith "an image result must map to an Image part"

    client.dispose ()

let ``MCP client matches concurrent calls to their own responses by id`` () =
    let entries, client = mountFake "t"
    let reg = ToolRegistry.create (Map.ofList entries)

    let a = invokeTool reg (ToolName "t.echo") (ToolArgs "{\"n\":1}")

    let b = invokeTool reg (ToolName "t.echo") (ToolArgs "{\"n\":2}")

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

    match callTool reg (ToolName "t.boom") (ToolArgs "{}") with
    | Returned parts -> Expect.stringContains (Format.partsText parts.content) "the tool failed" "should contain" // the error is surfaced, attributed/untrusted
    | Refused _ -> failwith "an MCP isError is the tool's own failure (Returned), not a boundary Refused"

    client.dispose ()

let ``MCP surfaces a tool's structuredContent (e.g. a codex threadId), not just content`` () =
    // a codex-style result puts the answer in `content` but the machine-readable thread id ONLY in
    // `structuredContent`; the client must surface the latter or multi-message continuation is impossible.
    let entries, client = mountFake "t"
    let reg = ToolRegistry.create (Map.ofList entries)

    match callTool reg (ToolName "t.thread") (ToolArgs "{}") with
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

    for name in [ "t.missing"; "t.badcontent" ] do
        match callTool reg (ToolName name) (ToolArgs "{}") with
        | Uncertain uncertainty ->
            Expect.equal uncertainty.stage ResponseReceived "the response reached the adapter"
            Expect.equal uncertainty.code "mcp_result_not_ingested" "malformed result bytes are not fabricated"
        | other -> failtestf "%s must be uncertain, got %A" name other

    match callTool reg (ToolName "t.structuredonly") (ToolArgs "{}") with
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
                    (fun outcome -> outcome |> ToolOutcome.project |> Assemble.partsLength <= 16384)
                    raw
        }
        |> _.Result
        |> Option.defaultWith (fun () -> failwith "even the minimal lossless projection must fit")

    match call "t.huge" with
    | Returned { content = [ Referenced reference ] } ->
        Expect.isLessThan reference.preview.Length 300000 "the semantic view is bounded explicitly"

        match (blobs.find reference.blob.hash).Result with
        | Some(_, bytes) -> Expect.equal bytes.Length 300000 "the complete text, not a prefix, is durable"
        | None -> failwith "the complete MCP text must be preserved"
    | other -> failwithf "expected a bounded complete text result, got %A" other

    match call "t.bigimg" with
    | Uncertain uncertainty ->
        Expect.equal uncertainty.stage ResponseReceived "the result reached the adapter"
        Expect.stringContains uncertainty.detail "8 MiB" "the hard binary boundary is explicit"
    | other -> failwithf "oversized binary must stop honestly, got %A" other

    client.dispose ()

let ``Mcp tools preserve object arguments and refuse invalid arguments without mutation`` () =
    let entries, client = mountFake "t"
    let reg = ToolRegistry.create (Map.ofList entries)

    let echoed (a: string) =
        match callTool reg (ToolName "t.echo") (ToolArgs a) with
        | Returned p -> Format.partsText p.content
        | Refused e -> failwith (refusalText e)

    Expect.stringContains (echoed "{\"a\":1}") "\"a\":1" "a JSON object passes through to the server verbatim"

    for bad in
        [ ""
          "not json"
          "\"bare string\""
          "[1,2]"
          "{not valid"
          "{\"a\":1,\"a\":2}" ] do
        match callTool reg (ToolName "t.echo") (ToolArgs bad) with
        | Refused refusal ->
            Expect.equal refusal.code "invalid_arguments" "invalid arguments are rejected at the adapter boundary"
        | other -> failtestf "invalid arguments (%s) must not become another request, got %A" bad other

    client.dispose ()

let ``Mcp.mount returns None (no hang) when the server never answers within the timeout`` () =
    // a transport whose server never responds — mount must time out to None, dispose the transport, and not hang.
    let silent: Mcp.Transport =
        { send = fun _ -> Task.FromResult()
          receive =
            fun () ->
                task {
                    do! Task.Delay 60000
                    return None
                } // never delivers a line in time
          dispose = fun () -> () }

    let r =
        (Mcp.mount (blobsIn ()) "x" (TimeSpan.FromMilliseconds 200.0) (TimeSpan.FromSeconds 10.0) silent).Result

    Expect.isTrue (Option.isNone r) "a silent server must time out to None, never hang or mount"

let ``Mcp.mount refuses repeated pagination cursors without spinning until timeout`` () =
    let listCalls = ref 0

    let r =
        (Mcp.mount
            (blobsIn ())
            "x"
            (TimeSpan.FromSeconds 5.0)
            (TimeSpan.FromSeconds 5.0)
            (cursorLoopMcpServer listCalls))
            .Result

    Expect.isTrue (Option.isNone r) "a cursor cycle is a malformed list response, not a partial mount"
    Expect.isLessThanOrEqual listCalls.Value 2 "the client should detect the repeated cursor instead of spinning"

let ``Mcp.mount refuses too many pagination pages without waiting for timeout`` () =
    let listCalls = ref 0

    let r =
        (Mcp.mount
            (blobsIn ())
            "x"
            (TimeSpan.FromSeconds 5.0)
            (TimeSpan.FromSeconds 5.0)
            (endlessCursorMcpServer listCalls))
            .Result

    Expect.isTrue (Option.isNone r) "an endless list is malformed, not an unbounded mount"
    Expect.isLessThan listCalls.Value 10000 "the client should enforce its own page limit"

let ``MCP call fails fast (does not hang) once the transport is closed`` () =
    let entries, client = mountFake "t"
    let reg = ToolRegistry.create (Map.ofList entries)
    client.dispose () // close the transport
    System.Threading.Thread.Sleep 50 // let the reader observe the close and flip `closed`

    let failed =
        try
            callTool reg (ToolName "t.echo") (ToolArgs "{}") |> ignore

            false
        with _ ->
            true

    Expect.isTrue failed "a call after the transport closed must fail, never hang"

let ``MCP mounts resources and prompts as dual-mode tools when the server advertises them`` () =
    let entries, client = mountFake "test"
    let reg = ToolRegistry.create (Map.ofList entries)
    let names = reg.catalog.tools |> List.map (fun s -> s.tool)
    Expect.contains names (ToolName "test.resource") "should contain"
    Expect.contains names (ToolName "test.prompt") "should contain"

    for name in [ ToolName "test.resource"; ToolName "test.prompt" ] do
        let definition = reg.catalog.tools |> List.find (fun tool -> tool.tool = name)
        Expect.isSome definition.schema "the dual-mode contract should be machine-readable"

    let txt name args =
        match callTool reg (ToolName name) (ToolArgs args) with
        | Returned p -> Format.partsText p.content
        | Refused e -> failwith (refusalText e)

    let resourceList = txt "test.resource" "{}"
    Expect.stringContains resourceList "file:///a" "should contain" // {} → list
    Expect.stringContains resourceList "file:///b" "resources/list pagination should include later pages"
    Expect.stringContains (txt "test.resource" "{\"uri\":\"file:///a\"}") "resource body" "should contain" // uri → read
    let promptList = txt "test.prompt" "{}"
    Expect.stringContains promptList "greet" "should contain" // {} → list
    Expect.stringContains promptList "bye" "prompts/list pagination should include later pages"
    Expect.stringContains (txt "test.prompt" "{\"name\":\"greet\"}") "hello from prompt" "should contain" // name → get

    for name, args in
        [ "test.resource", ""
          "test.resource", "{\"uri\":1}"
          "test.prompt", "{\"name\":\"greet\",\"arguments\":[]}" ] do
        match callTool reg (ToolName name) (ToolArgs args) with
        | Refused _ -> ()
        | outcome -> failtestf "%s must refuse malformed arguments, got %A" name outcome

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
                                """{"jsonrpc":"2.0","id":%d,"result":{"protocolVersion":"2025-06-18","capabilities":{},"serverInfo":{"name":"h","version":"1"}}}"""
                                id
                        )
                    | "notifications/initialized", _ ->
                        resp.StatusCode <- 202
                        resp.OutputStream.Close()
                    | "tools/list", Some id ->
                        writeJson (
                            sprintf
                                """{"jsonrpc":"2.0","id":%d,"result":{"tools":[{"name":"ping","description":"pong"}]}}"""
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
                "data: {\"jsonrpc\":\"2.0\",\"id\":%d,\"result\":{\"content\":[{\"type\":\"text\",\"text\":\"%s\"}]}}\n\n"
                id
                text
        )

    resp.ContentType <- "text/event-stream"
    resp.OutputStream.Write(bytes, 0, bytes.Length)

let ``Mcp.httpTransport mounts over HTTP (JSON handshake + SSE result) and proxies a call`` () =
    withHttpMcp
        (fun resp id ->
            sseResult resp id "pong-via-http"
            resp.OutputStream.Close())
        (fun url ->
            match
                (Mcp.mount
                    (blobsIn ())
                    "h"
                    (TimeSpan.FromSeconds 10.0)
                    (TimeSpan.FromSeconds 10.0)
                    (Mcp.httpTransport url))
                    .Result
            with
            | Some(entries, client) ->
                let reg = ToolRegistry.create (Map.ofList entries)

                Expect.contains (reg.catalog.tools |> List.map (fun s -> s.tool)) (ToolName "h.ping") "should contain" // listed over HTTP

                match callTool reg (ToolName "h.ping") (ToolArgs "{}") with
                | Returned p -> Expect.stringContains (Format.partsText p.content) "pong-via-http" "should contain" // the SSE-carried result reached the model
                | Refused e -> failwith (refusalText e)

                client.dispose ()
            | None -> failwith "http mount should succeed")

let ``Mcp.httpTransport returns on the SSE result even when the server holds the stream open (no hang)`` () =
    withHttpMcp
        (fun resp id ->
            resp.SendChunked <- true
            sseResult resp id "held-open-ok"
            resp.OutputStream.Flush()) // deliberately NOT closed — the stream stays open
        (fun url ->
            match
                (Mcp.mount
                    (blobsIn ())
                    "h"
                    (TimeSpan.FromSeconds 10.0)
                    (TimeSpan.FromSeconds 10.0)
                    (Mcp.httpTransport url))
                    .Result
            with
            | Some(entries, client) ->
                let reg = ToolRegistry.create (Map.ofList entries)

                let call = invokeTool reg (ToolName "h.ping") (ToolArgs "{}")

                Expect.isTrue
                    (call.Wait(TimeSpan.FromSeconds 8.0))
                    "the call must return on the SSE result, not block until the stream closes"

                match call.Result with
                | Returned p -> Expect.stringContains (Format.partsText p.content) "held-open-ok" "should contain"
                | Refused e -> failwith (refusalText e)

                client.dispose () // cancels the still-open read — no leaked connection
            | None -> failwith "http mount should succeed")

let ``Mcp.httpTransport fails a call on a non-2xx response, never a silent stall`` () =
    withHttpMcp
        (fun resp _ ->
            resp.StatusCode <- 500
            let bytes = System.Text.Encoding.UTF8.GetBytes "<html>boom</html>"
            resp.ContentType <- "text/html"
            resp.OutputStream.Write(bytes, 0, bytes.Length)
            resp.OutputStream.Close())
        (fun url ->
            match
                (Mcp.mount
                    (blobsIn ())
                    "h"
                    (TimeSpan.FromSeconds 10.0)
                    (TimeSpan.FromSeconds 10.0)
                    (Mcp.httpTransport url))
                    .Result
            with
            | Some(entries, client) ->
                let reg = ToolRegistry.create (Map.ofList entries)

                let call = invokeTool reg (ToolName "h.ping") (ToolArgs "{}")

                let settled =
                    try
                        call.Wait(TimeSpan.FromSeconds 8.0)
                    with _ ->
                        true // Wait throws on exception → settled

                Expect.isTrue settled "a non-2xx must settle the call within bound, never stall"

                Expect.isTrue
                    call.IsFaulted
                    "...and it must FAULT (an honest transport error), never fabricate a success"

                client.dispose ()
            | None -> failwith "http mount should succeed")

let ``Mcp.stdioTransport serializes concurrent transport callers without torn framing`` () =
    // The semantic loop dispatches calls serially, but transport lifecycle and owner-side callers can still overlap.
    // StandardInput is not thread-safe, so the transport owns serialization at its actual boundary.
    let t = Mcp.stdioTransport "cat" []

    try
        let sends =
            [| for i in 1..64 -> t.send (sprintf "{\"jsonrpc\":\"2.0\",\"id\":%d}" i) :> Task |]

        Task.WaitAll sends // must complete without an InvalidOperationException ("stream in use")
    finally
        t.dispose ()

// ================= find_tool (the inward catalog search) =================

let ``find_tool searches the external tool catalog by keyword — exact substring, honest-empty`` () =
    let mem = FileMemory.create (tmpDir ()) clock

    let h: ToolRegistry.Handler =
        fun _ -> Task.FromResult(ToolOutcome.returned [ Text "x" ])

    let externalTools =
        Map.ofList
            [ "files.read",
              immediateEntry
                  { tool = ToolName "files.read"
                    description = "read a file from the server"
                    schema = None }
                  h
              "weather.now",
              immediateEntry
                  { tool = ToolName "weather.now"
                    description = "the current weather"
                    schema = None }
                  h ]

    let tools = BuiltinTools.registry mem clock None None externalTools
    Expect.contains (tools.catalog.tools |> List.map (fun s -> s.tool)) BuiltinTools.findToolRef "should contain" // always present

    let find q =
        match callTool tools BuiltinTools.findToolRef (ToolArgs q) with
        | Returned p -> Format.partsText p.content
        | Refused e -> failwith (refusalText e)

    Expect.stringContains (find "{\"query\":\"weather\"}") "weather.now" "should contain" // by name
    Expect.stringContains (find "{\"query\":\"WEATHER\"}") "weather.now" "should contain" // case-insensitive substring (the documented behavior)
    Expect.stringContains (find "{\"query\":\"file\"}") "files.read" "should contain" // by description
    Expect.isFalse ((find "{\"query\":\"file\"}").Contains "weather") "should not contain" // only the match
    Expect.stringContains (find "{\"query\":\"zzzznope\"}") "no tool matches" "should contain" // honest-empty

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
    outcome |> ToolOutcome.project |> Assemble.partsLength <= limit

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
        Oversized.admitParts blobs (fun parts -> Assemble.partsLength parts <= 1000) original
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

let ``Oversized admission is idempotent once the actual predicate is satisfied`` () =
    let blobs = blobsIn ()
    let big = String.replicate 40000 "x"

    let once =
        (Oversized.admitOutcome blobs (outcomeWithin 4096) (ToolOutcome.returned [ Text big ])).Result

    let twice =
        once
        |> Option.bind (fun value -> (Oversized.admitOutcome blobs (outcomeWithin 4096) value).Result)

    Expect.equal twice once "should be equal"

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

        Expect.equal (bounded |> ToolOutcome.project |> Assemble.partsLength <= 32768) true "projection is bounded"

        match outcome, bounded with
        | Refused _, Refused refusal -> Expect.stringContains refusal.detail "blob" "case is preserved"
        | Uncertain _, Uncertain uncertainty ->
            Expect.equal uncertainty.stage Cleanup "stage is preserved"
            Expect.stringContains uncertainty.detail "blob" "detail remains recoverable"
        | _ -> failwith "outcome variant changed"

let ``the reserved tool outcome covers the one-handle minimum for any returned part count`` () =
    let blobs = blobsIn ()

    let reservation =
        Oversized.reservedOutcome |> ToolOutcome.project |> Assemble.partsLength

    let original =
        ToolOutcome.returned [ for index in 1..1000 -> Text(sprintf "%d:%s" index (String.replicate 100 "x")) ]

    let admitted =
        Oversized.admitOutcome
            blobs
            (fun outcome -> outcome |> ToolOutcome.project |> Assemble.partsLength <= reservation)
            original
        |> _.Result

    match admitted with
    | Some outcome ->
        Expect.isLessThanOrEqual
            (outcome |> ToolOutcome.project |> Assemble.partsLength)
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
                    "MCP call fails fast (does not hang) once the transport is closed"
                    ``MCP call fails fast (does not hang) once the transport is closed``
                testCase
                    "MCP mounts resources and prompts as dual-mode tools when the server advertises them"
                    ``MCP mounts resources and prompts as dual-mode tools when the server advertises them`` ]
          testList
              "integration"
              [ testCase
                    "Mcp.mount lists a server's tools (namespaced) and proxies calls, mapping text and image results (multimodal)"
                    ``Mcp.mount lists a server's tools (namespaced) and proxies calls, mapping text and image results (multimodal)``
                testCase
                    "Mcp.mount returns None (no hang) when the server never answers within the timeout"
                    ``Mcp.mount returns None (no hang) when the server never answers within the timeout``
                testCase
                    "Mcp.mount refuses repeated pagination cursors without spinning until timeout"
                    ``Mcp.mount refuses repeated pagination cursors without spinning until timeout``
                testCase
                    "Mcp.mount refuses too many pagination pages without waiting for timeout"
                    ``Mcp.mount refuses too many pagination pages without waiting for timeout``
                testCase
                    "Mcp.httpTransport mounts over HTTP (JSON handshake + SSE result) and proxies a call"
                    ``Mcp.httpTransport mounts over HTTP (JSON handshake + SSE result) and proxies a call``
                testCase
                    "Mcp.httpTransport returns on the SSE result even when the server holds the stream open (no hang)"
                    ``Mcp.httpTransport returns on the SSE result even when the server holds the stream open (no hang)``
                testCase
                    "Mcp.httpTransport fails a call on a non-2xx response, never a silent stall"
                    ``Mcp.httpTransport fails a call on a non-2xx response, never a silent stall``
                unixCase
                    "Mcp.stdioTransport serializes concurrent transport callers without torn framing"
                    ``Mcp.stdioTransport serializes concurrent transport callers without torn framing``
                testCase
                    "find_tool searches the external tool catalog by keyword — exact substring, honest-empty"
                    ``find_tool searches the external tool catalog by keyword — exact substring, honest-empty``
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
                    "Oversized response admission rejects forged content references before semantic commit"
                    ``Oversized response admission rejects forged content references before semantic commit``
                testCase
                    "Oversized admission is idempotent once the actual predicate is satisfied"
                    ``Oversized admission is idempotent once the actual predicate is satisfied``
                testCase
                    "Oversized admission preserves outcome variants while fitting refusal and uncertainty fields"
                    ``Oversized admission preserves outcome variants while fitting refusal and uncertainty fields``
                testCase
                    "the reserved tool outcome covers the one-handle minimum for any returned part count"
                    ``the reserved tool outcome covers the one-handle minimum for any returned part count``
                testCase
                    "Oversized admission rejects forged uncertainty evidence before semantic commit"
                    ``Oversized admission rejects forged uncertainty evidence before semantic commit`` ] ]
