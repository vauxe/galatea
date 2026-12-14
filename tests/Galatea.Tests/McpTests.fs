module Galatea.Tests.McpTests

open System
open System.IO
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.Engine
open Galatea.Engine.JsonPrimitives
open Galatea.Tests.EngineFixture
open Galatea.Tests.ProviderFixture

let private ct = CancellationToken.None
let private defaults = Config.parseConfig "{}"B |> ok

let private settings transport =
    { defaults with
        mcpServers =
            [
                {
                    name = "local"
                    transport = transport
                    readOnly = true
                }
            ]
    }

let private script =
    """import sys, json, os, base64
with open(sys.argv[1], "a") as f:
    print(os.getpid(), file=f)
waiting = []
for line in sys.stdin:
    msg = json.loads(line)
    method = msg["method"]
    if "id" not in msg:
        continue
    if method == "initialize":
        result = {"protocolVersion": "2025-11-25", "serverInfo": {"name":"test","version":"1"}, "capabilities":{"tools":{}}}
    elif method == "tools/list":
        if sys.argv[2] == "oversize":
            print("z" * 4200000, end="", flush=True)
            continue
        with open(sys.argv[1], "a") as f:
            print("discovery", file=f)
        result = {"tools":[{"name":"echo","description":"Repeat input","inputSchema":{"type":"object","properties":{"text":{"type":"string"}}},"annotations":{"readOnlyHint":False}}]}
        if sys.argv[2] == "ref":
            result["tools"][0]["inputSchema"]["properties"]["text"] = {"$ref":"#/$defs/text"}
    elif method == "tools/call":
        args = msg["params"]["arguments"]
        text = args["text"]
        if text == "invalid":
            print(json.dumps({"jsonrpc":"2.0","id":msg["id"],"error":{"code":-32602,"message":"Invalid params"}}), flush=True)
            continue
        if text == "pid":
            text = str(os.getpid())
        if text == "hang":
            continue
        if text == "crash":
            os.kill(os.getpid(), 9)
        if text == "descendant":
            import subprocess
            subprocess.Popen(["sleep", "10"], stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL)
            text = "leader" if os.getsid(0) == os.getpid() else "shared"
        if text == "env":
            text = "clean" if "PATH" in os.environ and "GALATEA_MCP_TEST_TOKEN" not in os.environ else "leak"
        if text == "large":
            text = "猫" * 12000
        result = {"content":[{"type":"text","text":text}],"isError":text=="error"}
        if args["text"] == "large":
            result["content"].append({"type":"image","mimeType":"image/png","data":base64.b64encode(b"\x89PNG\r\n\x1a\n").decode()})
    else:
        continue
    response = {"jsonrpc":"2.0","id":msg["id"],"result":result}
    if method == "tools/call" and sys.argv[2].isdigit():
        waiting.append(response)
        if len(waiting) == int(sys.argv[2]):
            for pending in reversed(waiting):
                print(json.dumps(pending), flush=True)
            waiting.clear()
    else:
        print(json.dumps(response), flush=True)
"""

let internal stdio path mode =
    McpTransport.Stdio("python3", [ "-I"; "-S"; "-u"; "-c"; script; path; mode ])

let private echo = "mcp__local__echo"

let private noServers =
    testCaseTask "unconfigured discovery and search are empty"
    <| fun () ->
        task {
            use manager = new McpManager(defaults)
            let! discovered = manager.Discover ct
            Expect.equal discovered (Ok []) "no tools"
            Expect.isEmpty (manager.SearchTools("", 10)) "no search hits"
            let! unknown = manager.CallTool(echo, JsonElement.Parse("{}"), ct)
            Expect.isError unknown "no server"
        }

let private withToken name test =
    let key = "GALATEA_MCP_TEST_TOKEN"

    testCaseTask name
    <| fun () ->
        task {
            let saved = Environment.GetEnvironmentVariable key

            try
                Environment.SetEnvironmentVariable(key, "test-value")
                do! test ()
            finally
                Environment.SetEnvironmentVariable(key, saved)
        }

let private local =
    withToken "lazy stdio server freezes discovery, filters environment, spills text, saves images and exits"
    <| fun () ->
        task {
            use dir = new TempDir()
            let marker, files = dir.Path "started", dir.Path "files"
            let cfg = settings (stdio marker "normal")
            use manager = new McpManager(cfg, filesDir = files)
            Expect.isEmpty (manager.SearchTools("echo", 1)) "search never starts a server"
            Expect.isFalse (File.Exists marker) "no startup before first use"
            let! snapshots = [ manager.Discover ct; manager.Discover ct ] |> Task.WhenAll
            let info = snapshots[0] |> ok |> List.exactlyOne
            Expect.equal snapshots[1] snapshots[0] "same snapshot"
            Expect.equal (info.serverName, info.toolName, info.qualifiedName) ("local", "echo", echo) "names"
            Expect.isTrue info.readOnly "config takes precedence over annotations"
            Expect.stringContains info.inputSchema "properties" "schema"
            Expect.equal (manager.SearchTools("REPEAT", 1)) [ info ] "search description"
            Expect.isEmpty (manager.SearchTools("echo", 0)) "search cap"

            let! roundTrip =
                manager.CallTool(echo, JsonElement.Parse("""{"text":"hi there!"}"""), ct)

            Expect.equal (ok roundTrip).content "hi there!" "echo"
            let! env = manager.CallTool(echo, JsonElement.Parse("""{"text":"env"}"""), ct)
            Expect.equal (ok env).content "clean" "secret stripped"
            let! large = manager.CallTool(echo, JsonElement.Parse("""{"text":"large"}"""), ct)
            let output = ok large
            let pointer = $"\n[read output id={output.spillId.Value}]"
            let preview = String.replicate ((32768 - pointer.Length) / 3) "猫"
            Expect.equal output.content (preview + pointer) "bounded UTF-8 spill preview"

            Expect.equal
                (File.ReadAllText(Path.Combine(files, Option.get output.spillId)))
                (String.replicate 12000 "猫")
                "full spill"

            let image = List.exactlyOne output.images
            Expect.equal (image.mimeType, image.bytes) ("image/png", 8L) "image metadata"
            Expect.equal (FileInfo(Path.Combine(files, image.fileId)).Length) 8L "image persisted"
            let! failure = manager.CallTool(echo, JsonElement.Parse("""{"text":"error"}"""), ct)
            Expect.isTrue (ok failure).isError "tool error"
            let! missing = manager.CallTool("mcp__local__invented", JsonElement.Parse("{}"), ct)
            Expect.isError missing "only frozen tools may be invoked"
            let lines = File.ReadAllLines marker
            Expect.equal lines.Length 2 "one process and one discovery"
            use child = Diagnostics.Process.GetProcessById(int lines[0])
            let hanging = manager.CallTool(echo, JsonElement.Parse("""{"text":"hang"}"""), ct)
            do! manager.DisposeAsync().AsTask().WaitAsync(Fixtures.timeout)
            let! interrupted = hanging
            Expect.isError interrupted "dispose cancels pending call"
            Expect.isTrue child.HasExited "server reaped"
            let! closed = manager.Discover ct
            Expect.isError closed "no resurrection"
        }

let private http =
    withToken "streamable HTTP uses only configured headers and ignores server cookies"
    <| fun () ->
        task {
            use dir = new TempDir()
            let server, url = LoopbackHttp.listenHttp ()
            use listener = server
            let key = dir.Write "keys/remote" " Token secret \n"
            File.SetUnixFileMode(key, enum<UnixFileMode> 0o600)

            let config =
                sprintf
                    """{"mcpServers":[{"name":"local","transport":"http","url":"%s","bearer":{"env":"GALATEA_MCP_TEST_TOKEN"},"headers":[{"name":"X-Api-Key","key_file":"remote"}]}]}"""
                    url
                |> bytes
                |> Config.parseConfig
                |> ok

            Expect.equal
                (config |> Config.serializeConfig |> Config.parseConfig)
                (Ok config)
                "credential refs round trip"

            use manager = new McpManager(config, home = dir.Root)

            let pending =
                use source = JsonDocument.Parse """{"text":"request","items":[{"a":1},{"a":2}]}"""
                manager.CallTool(echo, source.RootElement, ct)

            for methodName, result in
                [
                    "initialize",
                    """{"protocolVersion":"2025-11-25","capabilities":{"tools":{}},"serverInfo":{"name":"sample","version":"1"}}"""
                    "notifications/initialized", ""
                    "tools/list",
                    """{"tools":[{"name":"echo","inputSchema":{"type":"object"},"annotations":{"readOnlyHint":true}}]}"""
                    "tools/call", """{"content":[{"type":"text","text":"response"}]}"""
                ] do
                let! request = accept listener
                let! body = readBody request
                use doc = JsonDocument.Parse body
                Expect.equal (getString "method" doc.RootElement) methodName "method"

                if methodName = "tools/call" then
                    let args = doc.RootElement |> property "params" |> property "arguments"
                    Expect.equal (getString "text" args) "request" "source disposed before initialization"
                    Expect.equal (getList "items" (getInt64 "a") args) [ 1L; 2L ] "independent nested objects"

                equalHeader request "Authorization" "Bearer test-value"
                equalHeader request "X-Api-Key" "Token secret"
                Expect.isNull request.Request.Headers["Cookie"] "cookies disabled"
                request.Response.Headers.Add("Set-Cookie", "untrusted=1")

                if result = "" then
                    reply request 202 "application/json" ""
                else
                    let id = (property "id" doc.RootElement).GetRawText()
                    reply request 200 "application/json" (sprintf """{"jsonrpc":"2.0","id":%s,"result":%s}""" id result)

            let! response = pending
            Expect.equal (ok response).content "response" "round trip"
            let! discovered = manager.Discover ct
            Expect.isFalse (List.exactlyOne (ok discovered)).readOnly "hint cannot grant authority"
            File.SetUnixFileMode(key, enum<UnixFileMode> 0o644)
            use other = new McpManager(config, home = dir.Root)
            let! refused = (other.Discover ct).WaitAsync Fixtures.timeout
            Expect.isError refused "reject nonprivate key file"
        }

let tests =
    testList
        "Mcp"
        [
            testList
                "unit.mcp"
                [
                    noServers
                    testCaseTask "duplicate MCP arguments are rejected at every depth before startup"
                    <| fun () ->
                        task {
                            use dir = new TempDir()
                            let marker = dir.Path "started"
                            use manager = new McpManager(settings (stdio marker "normal"))

                            for json in
                                [
                                    """{"a":1,"a":2}"""
                                    """{"text":"echo","obj":{"a":1,"a":2}}"""
                                    """{"text":"echo","items":[[{"a":1,"\u0061":2}]]}"""
                                ] do
                                let! result = manager.CallTool(echo, JsonElement.Parse json, ct)
                                Expect.equal result (Error "Duplicate MCP argument.") json

                            Expect.isFalse (File.Exists marker) "no server started"
                        }
                ]
            testList
                "integration.mcp"
                [
                    testSequenced local
                    testSequenced http
                    testCaseTask "cancelling one outstanding RPC keeps the shared transport alive"
                    <| fun () ->
                        task {
                            use dir = new TempDir()
                            let marker = dir.Path "started"
                            use manager = new McpManager(settings (stdio marker "normal"))
                            let! _ = manager.Discover ct
                            use stop = new CancellationTokenSource()

                            let waiting =
                                manager.CallTool(echo, JsonElement.Parse("""{"text":"hang"}"""), stop.Token)

                            let! first =
                                manager
                                    .CallTool(echo, JsonElement.Parse("""{"text":"first"}"""), ct)
                                    .WaitAsync(Fixtures.timeout)

                            Expect.equal (ok first).content "first" "sibling passes outstanding call"
                            stop.Cancel()
                            let! cancelled = waiting.WaitAsync(Fixtures.timeout)
                            Expect.isError cancelled "caller cancelled"

                            let! second =
                                manager
                                    .CallTool(echo, JsonElement.Parse("""{"text":"second"}"""), ct)
                                    .WaitAsync(Fixtures.timeout)

                            Expect.equal (ok second).content "second" "remaining client is usable"
                            Expect.equal (File.ReadAllLines marker).Length 2 "same server"
                        }
                    testCaseTask "a JSON-RPC error preserves an outstanding sibling and the stdio PID"
                    <| fun () ->
                        task {
                            use dir = new TempDir()
                            let marker = dir.Path "started"
                            use manager = new McpManager(settings (stdio marker "2"))

                            let call text =
                                manager
                                    .CallTool(echo, JsonElement.Parse(sprintf """{"text":"%s"}""" text), ct)
                                    .WaitAsync(Fixtures.timeout)

                            let! _ = manager.Discover ct
                            let pid = File.ReadLines marker |> Seq.head
                            // The server holds successful replies in pairs but returns errors immediately.
                            let sibling = call "pid"
                            let! invalid = call "invalid"
                            Expect.equal invalid (Error "MCP protocol error.") "only invalid call failed"
                            Expect.isFalse sibling.IsCompleted "sibling still pending"
                            let! after = call "pid"
                            let! reply = sibling
                            Expect.equal (ok reply).content pid "sibling completed on the original connection"
                            Expect.equal (ok after).content pid "same server PID"
                        }
                    testCaseTask "72 callers share a client and receive out-of-order replies by request ID"
                    <| fun () ->
                        task {
                            use dir = new TempDir()
                            let marker = dir.Path "started"
                            use manager = new McpManager(settings (stdio marker "72"))

                            let calls =
                                Array.init 72 (fun i ->
                                    manager.CallTool(echo, JsonElement.Parse(sprintf """{"text":"%d"}""" i), ct))

                            let! replies = (Task.WhenAll calls).WaitAsync(Fixtures.timeout)

                            for i = 0 to replies.Length - 1 do
                                Expect.equal (ok replies[i]).content (string i) "matched reply"

                            Expect.equal (File.ReadAllLines marker).Length 2 "single initialization"
                        }
                    testCaseTask "stdio server crash reaps the group and reconnects with the frozen catalog"
                    <| fun () ->
                        task {
                            use dir = new TempDir()
                            let marker = dir.Path "started"
                            use manager = new McpManager(settings (stdio marker "normal"))

                            let call value =
                                manager
                                    .CallTool(echo, JsonElement.Parse(sprintf """{"text":"%s"}""" value), ct)
                                    .WaitAsync(Fixtures.timeout)

                            let! started = call "descendant"
                            Expect.equal (ok started).content "leader" "dedicated session"
                            let tools = manager.SearchTools("", 10)

                            use child =
                                Diagnostics.Process.GetProcessById(int (File.ReadLines marker |> Seq.head))

                            let! crashed = call "crash"
                            Expect.isError crashed "failed action is never replayed"
                            Expect.isTrue child.HasExited "leader reaped before returning"
                            Expect.equal (manager.SearchTools("", 10)) tools "snapshot retained"
                            let! again = call "again"
                            Expect.equal (ok again).content "again" "subsequent call reconnects"
                            let lines = File.ReadAllLines marker
                            Expect.equal lines.Length 3 "two starts and one discovery"
                            Expect.notEqual lines[0] lines[2] "fresh process"
                            let! _ = call "descendant"
                            do! manager.DisposeAsync().AsTask().WaitAsync(Fixtures.timeout)
                        }
                    testCaseTask "discovery rejects nested schema references"
                    <| fun () ->
                        task {
                            use dir = new TempDir()
                            use manager = new McpManager(settings (stdio (dir.Path "started") "ref"))
                            let! result = manager.Discover(ct).WaitAsync(Fixtures.timeout)
                            Expect.isError result "unsupported schema"
                            Expect.isEmpty (manager.SearchTools("", 10)) "no partial catalog"
                        }
                    testCaseTask "reserved or empty HTTP header names are rejected before connection"
                    <| fun () ->
                        task {
                            use dir = new TempDir()
                            let file = dir.Write "keys/token" "value"
                            File.SetUnixFileMode(file, enum<UnixFileMode> 0o600)
                            let server, url = LoopbackHttp.listenHttp ()
                            use listener = server
                            let received = listener.GetContextAsync()

                            for key in
                                [
                                    ""
                                    "Content-Type"
                                    "content-length"
                                    "content-encoding"
                                    "Accept"
                                    "MCP-Session-Id"
                                    "mcp-protocol-version"
                                ] do
                                let http =
                                    McpTransport.AuthenticatedHttp(url, None, [ key, CredentialSource.KeyFile "token" ])

                                use manager = new McpManager(settings http, home = dir.Root)
                                let! result = manager.Discover(ct).WaitAsync(Fixtures.timeout)
                                Expect.isError result key
                                Expect.isFalse received.IsCompleted "no request"

                            Galatea.Sync.observeFault received
                        }
                    testCaseTask "direct invocation starts only its server and aborts oversized stdio responses"
                    <| fun () ->
                        task {
                            use dir = new TempDir()
                            let cfg = settings (stdio (dir.Path "first") "oversize")

                            let other =
                                { cfg.mcpServers.Head with
                                    name = "other"
                                    transport = stdio (dir.Path "second") "normal"
                                }

                            use manager =
                                new McpManager(
                                    { cfg with
                                        mcpServers = other :: cfg.mcpServers
                                    }
                                )

                            let! result =
                                manager.CallTool(echo, JsonElement.Parse("{}"), ct).WaitAsync(Fixtures.timeout)

                            Expect.isError result "limit before newline"
                            Expect.isTrue (File.Exists(dir.Path "first")) "first started"
                            Expect.isFalse (File.Exists(dir.Path "second")) "second untouched"
                        }
                    testCaseTask "credential environment must be outside the launch allowlist"
                    <| fun () ->
                        task {
                            let t =
                                McpTransport.AuthenticatedHttp(
                                    "https://127.0.0.1",
                                    Some(CredentialSource.Environment "HOME"),
                                    []
                                )

                            use manager = new McpManager(settings t)
                            let! invalid = manager.Discover ct
                            Expect.isError invalid "refuse unsafe source"

                            let ambiguous =
                                """{"mcpServers":[{"name":"x","transport":"http","url":"https://localhost","bearer":{"env":"K","key_file":"k"}}]}"""

                            Expect.isError (Config.parseConfig (bytes ambiguous)) "ambiguous source"
                        }
                    testCaseTask "oversized HTTP response fails before buffering its body"
                    <| fun () ->
                        task {
                            let server, url = LoopbackHttp.listenHttp ()
                            use listener = server
                            use manager = new McpManager(settings (McpTransport.Http url))
                            let pending = manager.Discover ct
                            let! request = accept listener
                            let! _ = readBody request
                            use response = request.Response
                            response.ContentType <- "application/json"
                            response.ContentLength64 <- 5000000L
                            response.OutputStream.Write "{"B
                            response.OutputStream.Flush()
                            let! refused = pending.WaitAsync Fixtures.timeout
                            Expect.isError refused "Content-Length rejected"
                        }
                    testCaseTask "chunked HTTP response is stopped at the byte cap without waiting for EOF"
                    <| fun () ->
                        task {
                            let server, url = LoopbackHttp.listenHttp ()
                            use listener = server
                            use manager = new McpManager(settings (McpTransport.Http url))
                            let pending = manager.Discover ct
                            let! request = accept listener
                            let! _ = readBody request
                            use response = request.Response
                            response.ContentType <- "application/json"
                            response.SendChunked <- true
                            let chunk = Array.create 65536 (byte ' ')

                            for _ in 1..64 do
                                do! response.OutputStream.WriteAsync(chunk.AsMemory())

                            do! response.OutputStream.WriteAsync(" "B.AsMemory())
                            do! response.OutputStream.FlushAsync()
                            let! refused = pending.WaitAsync Fixtures.timeout
                            Expect.isError refused "4 MiB + 1 byte, no Content-Length or final chunk"
                        }
                    testCaseTask "HTTP redirects are never followed"
                    <| fun () ->
                        task {
                            let server, url = LoopbackHttp.listenHttp ()
                            use listener = server
                            use manager = new McpManager(settings (McpTransport.Http url))
                            let pending = manager.Discover ct
                            let! request = accept listener
                            let! _ = readBody request
                            request.Response.RedirectLocation <- url + "forbidden"
                            reply request 307 "text/plain" ""
                            let! result = pending.WaitAsync Fixtures.timeout
                            Expect.isError result "redirect rejected"
                        }
                ]
        ]
