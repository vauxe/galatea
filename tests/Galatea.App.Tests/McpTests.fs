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
                            (match p.TryGetProperty "cursor" with
                             | true, c when c.ValueKind = JsonValueKind.String -> c.GetString()
                             | _ -> "")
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
                                """{"tools":[{"name":"huge","description":"oversized text"},{"name":"bigimg","description":"oversized image"},{"name":"thread","description":"returns structuredContent"}]}"""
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
                            ) // > 256 KiB text cap
                        elif name = "bigimg" then
                            respond (
                                sprintf
                                    """{"content":[{"type":"image","data":"%s","mimeType":"image/png"}]}"""
                                    (Convert.ToBase64String(Array.zeroCreate (8388608 + 16)))
                            ) // > 8 MiB image cap
                        elif name = "thread" then
                            respond
                                """{"content":[{"type":"text","text":"OK"}],"structuredContent":{"threadId":"T-123","content":"OK"}}""" // a codex-style result: machine-readable id only in structuredContent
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
        (fun line ->
            toServer.Writer.TryWrite line |> ignore
            Task.FromResult())
      receive =
        (fun () ->
            task {
                let! ok = toClient.Reader.WaitToReadAsync().AsTask()

                if not ok then
                    return None
                else
                    let! l = toClient.Reader.ReadAsync().AsTask()
                    return Some l
            })
      dispose =
        (fun () ->
            toServer.Writer.TryComplete() |> ignore
            toClient.Writer.TryComplete() |> ignore) }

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
        (fun line ->
            toServer.Writer.TryWrite line |> ignore
            Task.FromResult())
      receive =
        (fun () ->
            task {
                let! ok = toClient.Reader.WaitToReadAsync().AsTask()

                if not ok then
                    return None
                else
                    let! l = toClient.Reader.ReadAsync().AsTask()
                    return Some l
            })
      dispose =
        (fun () ->
            toServer.Writer.TryComplete() |> ignore
            toClient.Writer.TryComplete() |> ignore) }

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
        (fun line ->
            toServer.Writer.TryWrite line |> ignore
            Task.FromResult())
      receive =
        (fun () ->
            task {
                let! ok = toClient.Reader.WaitToReadAsync().AsTask()

                if not ok then
                    return None
                else
                    let! l = toClient.Reader.ReadAsync().AsTask()
                    return Some l
            })
      dispose =
        (fun () ->
            toServer.Writer.TryComplete() |> ignore
            toClient.Writer.TryComplete() |> ignore) }

let ``Mcp.mount lists a server's tools (namespaced) and proxies calls, mapping text and image results (multimodal)``
    ()
    =
    let entries, client = mountFake "test"
    let reg = ToolRegistry.create (Map.ofList entries)
    let names = (reg.catalog ()).tools |> List.map (fun s -> s.tool)
    Expect.contains (names) (ToolName "test.echo") "should contain" // namespaced "<prefix>.<tool>"
    Expect.contains (names) (ToolName "test.pic") "should contain"
    Expect.contains (names) (ToolName "test.thread") "tools/list pagination should mount later pages"

    match
        (reg.call
            { tool = ToolName "test.echo"
              args = Args "{\"msg\":\"hi\"}" })
            .Result
    with
    | Returned parts -> Expect.stringContains (Format.partsText parts) ("echoed") "should contain" // the result is quarantined as a Returned
    | Refused e -> failwith ("echo should return: " + e)

    match
        (reg.call
            { tool = ToolName "test.pic"
              args = Args "{}" })
            .Result
    with
    | Returned [ Image _ ] -> () // an image block becomes a native Image part
    | _ -> failwith "an image result must map to an Image part"

    client.dispose ()

let ``MCP client matches concurrent calls to their own responses by id`` () =
    let entries, client = mountFake "t"
    let reg = ToolRegistry.create (Map.ofList entries)

    let a =
        reg.call
            { tool = ToolName "t.echo"
              args = Args "{\"n\":1}" }

    let b =
        reg.call
            { tool = ToolName "t.echo"
              args = Args "{\"n\":2}" }

    Task.WhenAll(a, b).Wait()

    let txt =
        function
        | Returned ps -> Format.partsText ps
        | Refused r -> r

    Expect.stringContains (txt a.Result) ("\"n\":1") "should contain" // each call got ITS OWN args back — responses matched by id, not crossed
    Expect.stringContains (txt b.Result) ("\"n\":2") "should contain"
    client.dispose ()

let ``MCP maps a tool's isError result to an opaque Returned (the tool's own failure), never a boundary Refused`` () =
    let entries, client = mountFake "t"
    let reg = ToolRegistry.create (Map.ofList entries)

    match
        (reg.call
            { tool = ToolName "t.boom"
              args = Args "{}" })
            .Result
    with
    | Returned parts -> Expect.stringContains (Format.partsText parts) ("the tool failed") "should contain" // the error is surfaced, attributed/untrusted
    | Refused _ -> failwith "an MCP isError is the tool's own failure (Returned), not a boundary Refused"

    client.dispose ()

let ``MCP surfaces a tool's structuredContent (e.g. a codex threadId), not just content`` () =
    // a codex-style result puts the answer in `content` but the machine-readable thread id ONLY in
    // `structuredContent`; the client must surface the latter or multi-message continuation is impossible.
    let entries, client = mountFake "t"
    let reg = ToolRegistry.create (Map.ofList entries)

    match
        (reg.call
            { tool = ToolName "t.thread"
              args = Args "{}" })
            .Result
    with
    | Returned parts ->
        let txt = Format.partsText parts
        Expect.stringContains txt "OK" "the content answer is surfaced"
        Expect.stringContains txt "threadId" "the structuredContent (carrying the thread id) is surfaced too"
        Expect.stringContains txt "T-123" "the actual thread id value reaches the model"
    | Refused e -> failwith ("thread should return: " + e)

    client.dispose ()

let ``MCP bounds an oversized result — text capped, an oversized image dropped (a compromised server can't OOM/fill disk)``
    ()
    =
    let entries, client = mountFake "t"
    let reg = ToolRegistry.create (Map.ofList entries)
    // a > 256 KiB text result is truncated to the cap before it can land whole in State / ledger / a blob
    match
        (reg.call
            { tool = ToolName "t.huge"
              args = Args "{}" })
            .Result
    with
    | Returned parts ->
        let len =
            parts
            |> List.sumBy (function
                | Text t -> t.Length
                | _ -> 0)

        Expect.isTrue (len <= 262144) (sprintf "text must be capped at 256 KiB, got %d chars" len)
    | Refused e -> failwith ("huge should return bounded text: " + e)
    // a > 8 MiB image is dropped (never decoded-and-stored, never fabricated) → the result degrades to no-content
    match
        (reg.call
            { tool = ToolName "t.bigimg"
              args = Args "{}" })
            .Result
    with
    | Returned parts ->
        Expect.isFalse
            (parts
             |> List.exists (function
                 | Image _ -> true
                 | _ -> false))
            "an oversized image must be dropped, never ingested"
    | Refused e -> failwith ("bigimg should return with the image dropped: " + e)

    client.dispose ()

let ``Mcp.parseArguments: a JSON object passes through; empty / bare / array / malformed coerce to {}`` () =
    let entries, client = mountFake "t"
    let reg = ToolRegistry.create (Map.ofList entries)

    let echoed (a: string) =
        match
            (reg.call
                { tool = ToolName "t.echo"
                  args = Args a })
                .Result
        with
        | Returned p -> Format.partsText p
        | Refused e -> failwith e

    Expect.stringContains (echoed "{\"a\":1}") ("\"a\":1") "a JSON object passes through to the server verbatim"

    for bad in [ ""; "not json"; "\"bare string\""; "[1,2]"; "{not valid" ] do
        Expect.stringContains
            (echoed bad)
            ("echoed: {}")
            (sprintf "non-object args (%s) must coerce to {} — the server validates, never a crash" bad)

    client.dispose ()

let ``Mcp.mount returns None (no hang) when the server never answers within the timeout`` () =
    // a transport whose server never responds — mount must time out to None, dispose the transport, and not hang.
    let silent: Mcp.Transport =
        { send = (fun _ -> Task.FromResult())
          receive =
            (fun () ->
                task {
                    do! Task.Delay 60000
                    return None
                }) // never delivers a line in time
          dispose = (fun () -> ()) }

    let r =
        (Mcp.mount (blobsIn ()) "x" (TimeSpan.FromMilliseconds 200.0) (TimeSpan.FromSeconds 10.0) silent).Result

    Expect.isTrue (Option.isNone r) ("a silent server must time out to None, never hang or mount")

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
            (reg.call
                { tool = ToolName "t.echo"
                  args = Args "{}" })
                .Result
            |> ignore

            false
        with _ ->
            true

    Expect.isTrue (failed) ("a call after the transport closed must fail, never hang")

let ``MCP mounts resources and prompts as dual-mode tools when the server advertises them`` () =
    let entries, client = mountFake "test"
    let reg = ToolRegistry.create (Map.ofList entries)
    let names = (reg.catalog ()).tools |> List.map (fun s -> s.tool)
    Expect.contains (names) (ToolName "test.resource") "should contain"
    Expect.contains (names) (ToolName "test.prompt") "should contain"

    let txt name args =
        match
            (reg.call
                { tool = ToolName name
                  args = Args args })
                .Result
        with
        | Returned p -> Format.partsText p
        | Refused e -> failwith e

    let resourceList = txt "test.resource" ""
    Expect.stringContains (resourceList) ("file:///a") "should contain" // no arg → list
    Expect.stringContains (resourceList) ("file:///b") "resources/list pagination should include later pages"
    Expect.stringContains (txt "test.resource" "{\"uri\":\"file:///a\"}") ("resource body") "should contain" // uri → read
    let promptList = txt "test.prompt" ""
    Expect.stringContains (promptList) ("greet") "should contain" // no arg → list
    Expect.stringContains (promptList) ("bye") "prompts/list pagination should include later pages"
    Expect.stringContains (txt "test.prompt" "{\"name\":\"greet\"}") ("hello from prompt") "should contain" // name → get
    client.dispose ()

// A tiny localhost HTTP MCP server: handshake (initialize / tools/list) over application/json, and tools/call
// delegated to `onToolCall` so each test can exercise a different response shape (SSE-closed / held-open / non-2xx).
let private freePort () =
    use l = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0)
    l.Start()
    let p = (l.LocalEndpoint :?> System.Net.IPEndPoint).Port
    l.Stop()
    p

let private withHttpMcp (onToolCall: System.Net.HttpListenerResponse -> int -> unit) (body: string -> unit) =
    let port = freePort ()
    use listener = new System.Net.HttpListener()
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

let private sseResult (resp: System.Net.HttpListenerResponse) (id: int) (text: string) =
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

                Expect.contains
                    ((reg.catalog ()).tools |> List.map (fun s -> s.tool))
                    (ToolName "h.ping")
                    "should contain" // listed over HTTP

                match
                    (reg.call
                        { tool = ToolName "h.ping"
                          args = Args "{}" })
                        .Result
                with
                | Returned p -> Expect.stringContains (Format.partsText p) ("pong-via-http") "should contain" // the SSE-carried result reached the model
                | Refused e -> failwith e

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

                let call =
                    reg.call
                        { tool = ToolName "h.ping"
                          args = Args "{}" }

                Expect.isTrue
                    (call.Wait(TimeSpan.FromSeconds 8.0))
                    ("the call must return on the SSE result, not block until the stream closes")

                match call.Result with
                | Returned p -> Expect.stringContains (Format.partsText p) ("held-open-ok") "should contain"
                | Refused e -> failwith e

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

                let call =
                    reg.call
                        { tool = ToolName "h.ping"
                          args = Args "{}" }

                let settled =
                    try
                        call.Wait(TimeSpan.FromSeconds 8.0)
                    with _ ->
                        true // Wait throws on exception → settled

                Expect.isTrue (settled) ("a non-2xx must settle the call within bound, never stall")

                Expect.isTrue
                    (call.IsFaulted)
                    ("...and it must FAULT (an honest transport error), never fabricate a success")

                client.dispose ()
            | None -> failwith "http mount should succeed")

let ``Mcp.stdioTransport serializes concurrent sends — no torn framing under the parallel-call design`` () =
    // the runtime overlaps one reply's several CallTools, so two calls to one stdio server hit `send` at once. The
    // non-thread-safe StandardInput StreamWriter must be serialized; without the gate, concurrent WriteLineAsync
    // throws "stream is currently in use". `cat` is a stdin→stdout echo, enough to drive the write side concurrently.
    let t = Mcp.stdioTransport "cat" []

    try
        let sends =
            [| for i in 1..64 -> t.send (sprintf "{\"jsonrpc\":\"2.0\",\"id\":%d}" i) :> Task |]

        Task.WaitAll(sends) // must complete without an InvalidOperationException ("stream in use")
    finally
        t.dispose ()

// ================= find_tool (the inward catalog search) =================

let ``find_tool searches the external tool catalog by keyword — exact substring, honest-empty`` () =
    let mem = FileMemory.create (tmpDir ()) clock
    let h: ToolRegistry.Handler = fun _ -> Task.FromResult(Returned [ Text "x" ])

    let externalTools =
        Map.ofList
            [ "files.read",
              ({ tool = ToolName "files.read"
                 description = "read a file from the server"
                 schema = None },
               h)
              "weather.now",
              ({ tool = ToolName "weather.now"
                 description = "the current weather"
                 schema = None },
               h) ]

    let tools = BuiltinTools.registry mem clock ignore None None externalTools
    Expect.contains ((tools.catalog ()).tools |> List.map (fun s -> s.tool)) (BuiltinTools.findToolRef) "should contain" // always present

    let find q =
        match
            (tools.call
                { tool = BuiltinTools.findToolRef
                  args = Args q })
                .Result
        with
        | Returned p -> Format.partsText p
        | Refused e -> failwith e

    Expect.stringContains (find "{\"query\":\"weather\"}") ("weather.now") "should contain" // by name
    Expect.stringContains (find "{\"query\":\"WEATHER\"}") ("weather.now") "should contain" // case-insensitive substring (the documented behavior)
    Expect.stringContains (find "{\"query\":\"file\"}") ("files.read") "should contain" // by description
    Expect.isFalse ((find "{\"query\":\"file\"}").Contains("weather")) "should not contain" // only the match
    Expect.stringContains (find "{\"query\":\"zzzznope\"}") ("no tool matches") "should contain" // honest-empty

let ``mounted tools stay in the frame catalog and remain callable`` () =
    let h (tag: string) : ToolRegistry.Handler =
        fun _ -> Task.FromResult(Returned [ Text tag ])

    let handlers =
        Map.ofList
            [ "run",
              ({ tool = ToolName "run"
                 description = "the shell"
                 schema = None },
               h "RAN")
              "files.read",
              ({ tool = ToolName "files.read"
                 description = "read a file from the MCP server"
                 schema = None },
               h "MCP-READ") ]

    let tools = ToolRegistry.create handlers

    let inFrame =
        (tools.catalog ()).tools |> List.map (fun s -> let (ToolName t) = s.tool in t)

    Expect.contains (inFrame) ("run") "should contain" // resident — in every frame
    Expect.contains (inFrame) ("files.read") "should contain" // mounted tools are visible for native tool calling

    match
        (tools.call
            { tool = ToolName "files.read"
              args = Args "" })
            .Result
    with
    | Returned p -> Expect.stringContains (Format.partsText p) ("MCP-READ") "should contain"
    | Refused e -> failwith e

// ================= oversized tool output → blob (lossless, never silent truncation) =================

let ``Oversized.bound preserves a too-large output in a blob, returning preview + ref + an honest signal`` () =
    let blobs = blobsIn ()
    let big = String.replicate 40000 "x" // > the 16384 threshold

    match (Oversized.bound blobs (Returned [ Text big ])).Result with
    | Returned [ Text t ] ->
        Expect.stringContains (t) ("too large") "should contain"
        Expect.isTrue (t.Length < big.Length) ("the folded view must be a preview, not the whole")
        // the full output is recoverable from the blob the signal names (lossless, never silently truncated)
        let hash = t.Substring(t.IndexOf "preserved at blob " + 18, 64) // SHA-256 = 64 hex chars; anchored on the unique phrase

        match (blobs.get hash).Result with
        | Some bytes -> Expect.equal (System.Text.Encoding.UTF8.GetString bytes) (big) "should be equal"
        | None -> failwith "the full output must be preserved in the blob"
    | other -> failwithf "expected a bounded Returned, got %A" other
    // a small output passes through unchanged
    match (Oversized.bound blobs (Returned [ Text "small" ])).Result with
    | Returned [ Text "small" ] -> ()
    | _ -> failwith "a small output must pass through unchanged"

let ``Oversized.bound is idempotent — bounding an already-bounded output changes nothing`` () =
    // a bounded result is itself <= threshold, so wrapping twice is a true no-op: the model is never handed a ref to a
    // truncated preview (the double-wrap regression class is impossible by construction).
    let blobs = blobsIn ()
    let big = String.replicate 40000 "x"
    let once = (Oversized.bound blobs (Returned [ Text big ])).Result
    let twice = (Oversized.bound blobs once).Result
    Expect.equal (twice) (once) "should be equal"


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
                    "MCP bounds an oversized result — text capped, an oversized image dropped (a compromised server can't OOM/fill disk)"
                    ``MCP bounds an oversized result — text capped, an oversized image dropped (a compromised server can't OOM/fill disk)``
                testCase
                    "Mcp.parseArguments: a JSON object passes through; empty / bare / array / malformed coerce to {}"
                    ``Mcp.parseArguments: a JSON object passes through; empty / bare / array / malformed coerce to {}``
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
                    "Mcp.stdioTransport serializes concurrent sends — no torn framing under the parallel-call design"
                    ``Mcp.stdioTransport serializes concurrent sends — no torn framing under the parallel-call design``
                testCase
                    "find_tool searches the external tool catalog by keyword — exact substring, honest-empty"
                    ``find_tool searches the external tool catalog by keyword — exact substring, honest-empty``
                testCase
                    "mounted tools stay in the frame catalog and remain callable"
                    ``mounted tools stay in the frame catalog and remain callable``
                testCase
                    "Oversized.bound preserves a too-large output in a blob, returning preview + ref + an honest signal"
                    ``Oversized.bound preserves a too-large output in a blob, returning preview + ref + an honest signal``
                testCase
                    "Oversized.bound is idempotent — bounding an already-bounded output changes nothing"
                    ``Oversized.bound is idempotent — bounding an already-bounded output changes nothing`` ] ]
