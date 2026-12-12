module Galatea.App.McpHttpTests

open Galatea.Core
open System
open System.Collections.Concurrent
open System.IO
open System.Net
open System.Net.Http
open System.Runtime.ExceptionServices
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.Agent
open Galatea.App.Common
open Galatea.App.Tools
open Galatea.Protocol
open Galatea.TestSupport

let private maximum = 4 * 1024 * 1024

let private mountOptions transport =
    {
        prefix = "fixture"
        required = true
        readOnly = false
        discoveryTimeout = TimeSpan.FromSeconds 3.
        callTimeout = TimeSpan.FromSeconds 3.
        transport = transport
    }

let private context: ToolContext =
    {
        isChild = false
        session = SessionId "test"
        turn = MessageId "turn"
        settings =
            {
                providerProfile = None
                instructions = None
                model = ""
                effort = None
                workspace = Galatea.Agent.Workspace.Dir(Path.GetTempPath(), WorkspaceAccess.ReadWrite)
                extraDirs = []
                profile = None
                rawPrompt = false
                tools = Set.empty
                mode = PermissionMode.Default
                escalation = EscalationPolicy.Auto
            }
        directory = Some "/"
        sessionDirectory = "/"
        worktreeReads = fun _ -> Task.FromResult(Ok(None, []))
        reviewedPath = None
        reviewedRevision = None
        offeredTools = fun () -> []
        commitObservation = fun commit -> commit ()
        yieldTurn = ignore
        write = ignore
        save = fun _ _ -> failtest "This fixture returns text."
    }

let private noImages _ = failtest "This fixture returns text."

let private bearer value =
    Some(CredentialSource.Environment value)

let private headerFixtures variable file : McpHeaderDto list =
    [
        {
            name = "X-Fixture-Static"
            value = McpHeaderValueDto.Value "static value"
        }
        {
            name = "X-Fixture-Env"
            value = McpHeaderValueDto.Environment variable
        }
        {
            name = "X-Fixture-File"
            value = McpHeaderValueDto.File file
        }
    ]

let private writeHeaderFile file =
    File.WriteAllText(file, "from-file")
    File.SetUnixFileMode(file, UnixFileMode.UserRead ||| UnixFileMode.UserWrite)

let private expectHeaders present (request: HttpListenerRequest) =
    for name, value in
        [
            "X-Fixture-Static", "static value"
            "X-Fixture-Env", "from-environment"
            "X-Fixture-File", "from-file"
        ] do
        Expect.equal request.Headers[name] (if present then value else null) $"header {name} on {request.RawUrl}"

let private credentials =
    testCase "MCP bearer credentials require a nonempty visible ASCII token"
    <| fun () ->
        let variable = "GALATEA_MCP_TEST_" + Guid.NewGuid().ToString("N")
        let file = Path.GetTempFileName()

        try
            let current () =
                McpToolAdapters.credential (bearer variable)

            Expect.isError (current ()) "missing environment credential"
            Environment.SetEnvironmentVariable(variable, "visible.token")
            Expect.equal (current ()) (Ok(Some "visible.token")) "environment credential"

            for invalid in [ "two words"; "x\ny"; "x\u007f"; "中文"; String('a', 16_385) ] do
                Environment.SetEnvironmentVariable(variable, invalid)
                Expect.isError (current ()) "invalid environment credential"

            let fromFile () =
                McpToolAdapters.credential (Some(CredentialSource.File file))

            let limit = String('x', 16_384)
            File.WriteAllText(file, limit + "\r\n")
            Expect.equal (fromFile ()) (Ok(Some limit)) "file credentials allow a trailing newline"
            File.WriteAllText(file, "one\ntwo")
            Expect.isError (fromFile ()) "multiple lines are invalid"
            File.WriteAllText(file, "\n")
            Expect.isError (fromFile ()) "a blank token is invalid"
        finally
            Environment.SetEnvironmentVariable(variable, null)
            File.Delete file

let private credentialFilePaths =
    testCase "MCP credential file paths must name an absolute file"
    <| fun () ->
        for field, config in
            [
                "auth.file", fun file -> $""""auth":{{"file":{file}}}"""
                "headers[0].file", fun file -> $""""headers":[{{"name":"X-Fixture","file":{file}}}]"""
            ] do
            let parse (file: string) =
                let options = TestJson.text file |> config
                Config.parse $"""{{"mcp":[{{"prefix":"fixture","url":"https://example.test/mcp",{options}}}]}}"""

            Expect.isOk (parse "/folder/../secret") $"{field} accepts an absolute file path"

            for file in [ "/"; "/folder/"; "/folder/.." ] do
                match parse file with
                | Error reason -> Expect.stringContains reason $"$.mcp[0].{field}" file
                | Ok _ -> failtestf "Accepted %s as %s." file field

let private responseLimit =
    testCaseTask "MCP HTTP enforces the 4 MiB limit with and without Content-Length"
    <| fun () ->
        task {
            let endpoint = Uri "https://example.test/mcp"

            for declared in [ true; false ] do
                use inner =
                    { new HttpMessageHandler() with
                        override _.SendAsync(_, _) =
                            let streamed =
                                { new MemoryStream(Array.zeroCreate<byte>(maximum + 1), false) with
                                    override _.CanSeek = false
                                }

                            let content = new StreamContent(streamed)

                            if declared then
                                content.Headers.ContentLength <- Nullable(int64 maximum + 1L)

                            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK, Content = content))
                    }

                use handler =
                    new McpToolAdapters.ResponseHandler(maximum, endpoint, None, [], inner)

                use http = new HttpClient(handler, false)

                do!
                    throwsTask<InvalidDataException>
                        (fun () ->
                            task {
                                use! response = http.GetAsync(endpoint, HttpCompletionOption.ResponseHeadersRead)
                                use! body = response.Content.ReadAsStreamAsync()
                                let! _ = body.ReadExactlyAsync(Array.zeroCreate<byte>(maximum + 1)).AsTask()
                                return ()
                            })
                        "oversized content is refused"

        }

let private contentHeaders =
    testCase "MCP configuration rejects content headers"
    <| fun () ->
        for name in
            [
                "Content-Type"
                "Content-Language"
                "cOnTeNt-Fixture"
                "Allow"
                "Expires"
                "Last-Modified"
            ] do
            let options =
                $"""{{"mcp":[{{"prefix":"fixture","url":"https://example.test/mcp","headers":[{{"name":"{name}","value":"fixture"}}]}}]}}"""

            match Config.parse options with
            | Error reason -> Expect.stringContains reason "$.mcp[0].headers[0].name is reserved" name
            | Ok _ -> failtestf "Accepted %s as an MCP request header." name

let private declaration =
    """{"name":"echo","description":"Echo.","inputSchema":{ "type": "object" }}"""

let private initialization =
    """{"protocolVersion":"2025-11-25","capabilities":{"tools":{}},"serverInfo":{"name":"fixture","version":"1"}}"""

let private echoResult = """{"content":[{"type":"text","text":"echoed"}]}"""

let private stdioScript =
    """
reply() { printf '{"jsonrpc":"2.0","id":%s,"result":%s}\n' "$id" "$1"; }
while IFS= read -r line; do
    id=$(printf '%s' "$line" | sed -n 's/.*"id":\([0-9][0-9]*\).*/\1/p')
    case "$line" in
        *'"initialize"'*) reply 'INITIALIZATION' ;;
        *'"tools/list"'*) reply "$1" ;;
        *'"disconnect":true'*) exit 0 ;;
        *'"oversized":true'*) head -c 4194305 /dev/zero | tr '\0' x; printf '\n' ;;
        *'"tools/call"'*) reply 'ECHO_RESULT' ;;
    esac
done
"""
        .Replace("INITIALIZATION", initialization)
        .Replace("ECHO_RESULT", echoResult)

let private listResult declarations =
    "{\"tools\":[" + String.concat "," declarations + "]}"

let private stdio declarations =
    mountOptions (
        McpMountTransport.Stdio(
            maximum,
            "/bin/sh",
            [ "-c"; stdioScript; "mcp-fixture"; listResult declarations ],
            Set.empty
        )
    )

let private validateTool (tool: ToolAdapter) =
    Expect.equal tool.spec.name "mcp__fixture__echo" "tool names include the mount prefix"
    Expect.equal tool.spec.schema """{"type":"object"}""" "input schema is normalized"
    Expect.equal tool.spec.description "Echo." "description is published"
    Expect.equal tool.effect ToolEffect.HostOrExternal "MCP tools require external authority"
    Expect.equal (tool.inlineWait "{}") (ToolInlineWait.milliseconds 30000u) "inline wait"

let private stdioCases =
    [
        testCaseTask "only configured MCP read_only grants workspace-free read access"
        <| fun () ->
            task {
                let annotated =
                    """{"name":"echo","inputSchema":{"type":"object"},"annotations":{"readOnlyHint":true}}"""

                let scope: Scope =
                    {
                        directory = None
                        sessionDirectory = "/session"
                        projectMemory = None
                        worktreeRoot = None
                        readablePaths = []
                        deniedPaths = []
                        extraDirs = []
                        readOnlyExtraPaths = []
                        protectedPaths = []
                        home = "/home"
                    }

                for trusted in [ false; true ] do
                    let entry =
                        TestJson.objectValue
                            [
                                "prefix", box "fixture"
                                "command", box "/bin/sh"
                                "args", box [ "-c"; stdioScript; "fixture"; listResult [ annotated ] ]
                                if trusted then
                                    "read_only", box true
                            ]

                    let configuration =
                        TestJson.objectValue [ "mcp", box [ entry ] ]
                        |> TestJson.text
                        |> Config.parse
                        |> Result.defaultWith failtest

                    let! mounted =
                        McpToolAdapters.mount
                            (ExecutionEnvironment.keepEnvironment Set.empty)
                            noImages
                            configuration.mcp.Head
                            CancellationToken.None

                    use mount = mounted |> Result.defaultWith failtest
                    let tool = List.exactlyOne mount.tools

                    Expect.equal
                        tool.effect
                        (if trusted then
                             ToolEffect.ReadOnly
                         else
                             ToolEffect.HostOrExternal)
                        "user-controlled effect"

                    Expect.equal tool.requiresWorkspace (not trusted) "workspace requirement"

                    let subject =
                        {
                            tool = tool.spec.name
                            effect = tool.effect
                            target = Target.Nothing
                        }

                    for mode in [ PermissionMode.Plan; PermissionMode.Default ] do
                        let caps =
                            {
                                workspace = Workspace.None
                                mode = mode
                                isChild = false
                                allowUnsandboxed = false
                            }

                        let tools = ToolCatalog.SelectAdapters(ToolSnapshot.defaults mount.tools, caps)

                        Expect.equal
                            (tools.ContainsKey tool.spec.name)
                            trusted
                            "only trusted mounts advertised without a workspace"

                        let child =
                            { caps with
                                workspace = Workspace.Dir("/work", WorkspaceAccess.ReadWrite)
                                isChild = true
                            }

                        Expect.isEmpty
                            (ToolCatalog.SelectAdapters(ToolSnapshot.defaults mount.tools, child))
                            "external tools stay root-only"

                        let decision =
                            Permissions.decide mode EscalationPolicy.Ask Permissions.empty scope subject

                        Expect.equal
                            decision
                            (if trusted then Decision.Allow else Decision.Ask)
                            "server hints grant no trust"

                    do! mount.close ()
            }

        testCaseTask "MCP stdio forwards only the configured host variable names"
        <| fun () ->
            task {
                let passed = "GALATEA_STDIO_PASSED"
                let hidden = "GALATEA_STDIO_HIDDEN"

                let script =
                    """test "$GALATEA_STDIO_PASSED" = "fixture value" && test -z "${GALATEA_STDIO_HIDDEN+x}" || exit 31"""
                    + "\n"
                    + stdioScript

                let raw =
                    TestJson.text (
                        TestJson.objectValue
                            [
                                "mcp",
                                box (
                                    [
                                        (TestJson.objectValue
                                            [
                                                "prefix", box ("fixture")
                                                "required", box (true)
                                                "command", box ("/bin/sh")
                                                "args", box ([ "-c"; script; "fixture"; listResult [ declaration ] ])
                                                "env", box ([ passed ])
                                            ])
                                    ]
                                )
                            ]
                    )

                let configuration = Config.parse raw |> Result.defaultWith failtest

                let previous =
                    Environment.GetEnvironmentVariable passed, Environment.GetEnvironmentVariable hidden

                try
                    Environment.SetEnvironmentVariable(passed, "fixture value")
                    Environment.SetEnvironmentVariable(hidden, "hidden")

                    let environment =
                        ExecutionEnvironment.keepEnvironment (Config.secretEnvironment configuration)

                    let! mounted =
                        McpToolAdapters.mount environment noImages configuration.mcp.Head CancellationToken.None

                    use mount = mounted |> Result.defaultWith failtest
                    validateTool (List.exactlyOne mount.tools)
                    do! mount.close ()
                finally
                    Environment.SetEnvironmentVariable(passed, fst previous)
                    Environment.SetEnvironmentVariable(hidden, snd previous)
            }

        testCaseTask "MCP stdio discovers tools, reconnects after exit, and bounds server messages"
        <| fun () ->
            task {
                let! result =
                    McpToolAdapters.mount
                        (ExecutionEnvironment.keepEnvironment Set.empty)
                        noImages
                        (stdio [ declaration ])
                        CancellationToken.None

                use mount = Result.defaultWith failtest result
                let tool = List.exactlyOne mount.tools
                validateTool tool

                let run arguments =
                    tool.run context arguments CancellationToken.None

                let! echoed = run "{}"
                Expect.equal echoed.outcome (Outcome.Returned [ Part.Text "echoed" ]) "stdio invocation"
                let! dropped = run """{"disconnect":true}"""

                match dropped.outcome with
                | Outcome.Failed _ -> ()
                | other -> failtestf "Expected a connection failure but received %O." other

                let! reconnected = run "{}"
                Expect.equal reconnected echoed "the next call reconnects"
                let! oversized = run """{"oversized":true}"""

                match oversized.outcome with
                | Outcome.Failed reason -> Expect.stringContains reason "4194304-byte limit" "stdio bounds each message"
                | other -> failtestf "Expected an oversized response failure but received %O." other
            }
        testCaseTask "MCP discovery refuses duplicate names, invalid names, and invalid schemas"
        <| fun () ->
            task {
                for declarations in
                    [
                        [ declaration; declaration ]
                        [ declaration.Replace("echo", "bad name") ]
                        [ declaration.Replace("{ \"type\": \"object\" }", "[]") ]
                    ] do
                    let! result =
                        McpToolAdapters.mount
                            (ExecutionEnvironment.keepEnvironment Set.empty)
                            noImages
                            (stdio declarations)
                            CancellationToken.None

                    match result with
                    | Error _ -> ()
                    | Ok mount ->
                        do! mount.close ()
                        failtest "Invalid tool metadata was published."
            }
    ]

let private serveSessions
    (listener: HttpListener)
    (arguments: string)
    withholdDelete
    (cancellation: CancellationToken)
    =
    task {
        use expected = JsonDocument.Parse arguments
        let mutable session = 0
        let mutable calls = 0

        let post (request: HttpListenerContext) =
            task {
                let response = request.Response

                use! body =
                    JsonDocument.ParseAsync(request.Request.InputStream, cancellationToken = cancellation)

                let root = body.RootElement
                let methodName = root.GetProperty("method").GetString()

                let respond result stream =
                    task {
                        let envelope =
                            "{\"jsonrpc\":\"2.0\",\"id\":"
                            + root.GetProperty("id").GetRawText()
                            + ",\"result\":"
                            + result
                            + "}"

                        let bytes = Utf8.encode (if stream then "data: " + envelope + "\n\n" else envelope)

                        response.ContentType <- if stream then "text/event-stream" else "application/json"

                        response.ContentLength64 <- int64 bytes.Length
                        do! response.OutputStream.WriteAsync(bytes, cancellation)
                    }

                match methodName with
                | "server/discover" -> response.StatusCode <- 400
                | "initialize" ->
                    session <- session + 1
                    response.Headers["Mcp-Session-Id"] <- string session
                    do! respond initialization false
                | "notifications/initialized" -> response.StatusCode <- 202
                | "tools/list" -> do! respond (listResult [ declaration ]) false
                | "tools/call" ->
                    calls <- calls + 1

                    Expect.equal request.Request.Headers["Mcp-Session-Id"] (string session) "SDK tracks the session"

                    let actual = root.GetProperty("params").GetProperty("arguments")

                    Expect.isTrue
                        (JsonElement.DeepEquals(actual, expected.RootElement))
                        "argument JSON types are preserved"

                    if calls = 2 then
                        Expect.equal session 1 "call two uses the expired session"
                        response.StatusCode <- 404
                    else
                        do! respond echoResult true
                | other -> failtestf "Unexpected MCP method %s." other
            }

        let mutable heldDelete: HttpListenerResponse option = None
        let mutable closed = false

        try
            while not closed do
                let! request = listener.GetContextAsync().WaitAsync cancellation
                let response = request.Response

                try
                    Expect.equal
                        request.Request.Headers["Authorization"]
                        "Bearer fixture-token"
                        "configured bearer header"

                    expectHeaders true request.Request
                    response.ContentLength64 <- 0L
                    let id = request.Request.Headers["Mcp-Session-Id"]

                    match request.Request.HttpMethod with
                    | "DELETE" when withholdDelete && id = "1" ->
                        Expect.isNone heldDelete "the expired session is deleted once"
                        heldDelete <- Some response
                    | methodName ->
                        match methodName with
                        | "POST" -> do! post request
                        | "GET" -> response.StatusCode <- 405
                        | "DELETE" ->
                            response.StatusCode <- 204
                            closed <- id = "2"
                        | other -> failtestf "Unexpected HTTP method %s." other

                        response.Close()
                with failure ->
                    response.Abort()
                    return ExceptionDispatchInfo.Throw failure

            Expect.equal calls 3 "no tool call was replayed"
            Expect.equal session 2 "an expired session is initialized once, on the next call"
            Expect.equal heldDelete.IsSome withholdDelete "the expired session DELETE was received"
        finally
            heldDelete |> Option.iter _.Abort()
    }

let private streamableHttp withholdDelete =
    task {
        let httpListener, url = Fixtures.listenHttp ()
        use listener = httpListener
        use stop = new CancellationTokenSource(TimeSpan.FromSeconds 10.)
        let authorization = "GALATEA_MCP_TEST_" + Guid.NewGuid().ToString("N")
        let headerVariable = "GALATEA_MCP_HEADER_" + Guid.NewGuid().ToString("N")
        let storage = Directory.CreateTempSubdirectory("mcp-http-")
        let headerFile = Path.Combine(storage.FullName, "header")
        Environment.SetEnvironmentVariable(authorization, "fixture-token")
        Environment.SetEnvironmentVariable(headerVariable, "from-environment")

        try
            writeHeaderFile headerFile

            let options =
                mountOptions (
                    McpMountTransport.Http(maximum, url, bearer authorization, headerFixtures headerVariable headerFile)
                )

            let arguments = """{"number":3.25,"flag":true,"list":[0,null],"object":{"x":"y"}}"""

            let server = serveSessions listener arguments withholdDelete stop.Token

            let client =
                task {
                    let! mounted =
                        McpToolAdapters.mount
                            (ExecutionEnvironment.keepEnvironment Set.empty)
                            noImages
                            options
                            stop.Token

                    use mount = Result.defaultWith failtest mounted
                    let tool = List.exactlyOne mount.tools
                    validateTool tool

                    let run () =
                        tool.run
                            { context with
                                sessionDirectory = storage.FullName
                            }
                            arguments
                            stop.Token

                    let! first = run ()
                    Expect.equal first.outcome (Outcome.Returned [ Part.Text "echoed" ]) "SSE tool response"
                    let! expired = run ()

                    Expect.equal
                        expired.outcome
                        (Outcome.Failed "MCP HTTP request failed with status 404.")
                        "the second call received the expiry response"

                    let! recovered = (run ()).WaitAsync(options.callTimeout)
                    Expect.equal recovered first "the next call succeeds after reconnect"
                    do! mount.close ()
                }

            let joined = Task.WhenAll([| server :> Task; client :> Task |])
            let! first = Task.WhenAny(server, client)

            if not first.IsCompletedSuccessfully then
                stop.Cancel()

            try
                do! joined
            with _ when joined.IsFaulted ->
                return raise (nonNull joined.Exception)
        finally
            Environment.SetEnvironmentVariable(authorization, null)
            Environment.SetEnvironmentVariable(headerVariable, null)
            storage.Delete(true)
    }

let private runHost environment data root =
    task {
        let executable =
            Environment.GetEnvironmentVariable "GALATEA_TEST_MCP_EXECUTABLE" |> Option.ofObj

        use child = Fixtures.startAppWith executable environment data root [ "host" ]
        use stop = new CancellationTokenSource(TimeSpan.FromSeconds 12.)
        let output = child.StandardOutput.ReadToEndAsync stop.Token
        let errors = child.StandardError.ReadToEndAsync stop.Token
        child.StandardInput.Close()

        try
            do! child.WaitForExitAsync stop.Token
            let! _ = output
            let! stderr = errors
            return child.ExitCode, stderr
        with :? OperationCanceledException when stop.IsCancellationRequested ->
            if not child.HasExited then
                child.Kill true
                do! TestWait.Exit child

            return failtest "The MCP fixture host exceeded its subprocess deadline."
    }

let private startServing (listener: HttpListener) handle =
    let stop = new CancellationTokenSource()

    let serve =
        task {
            try
                while not stop.IsCancellationRequested do
                    let! request = listener.GetContextAsync().WaitAsync stop.Token

                    try
                        handle request
                        request.Response.ContentLength64 <- 0L
                        request.Response.Close()
                    // boundary: propagate fixture failures after releasing the HTTP request.
                    with failure ->
                        request.Response.Abort()
                        ExceptionDispatchInfo.Throw failure
            with :? OperationCanceledException when stop.IsCancellationRequested ->
                ()
        }

    { new IAsyncDisposable with
        member _.DisposeAsync() =
            ValueTask(
                task {
                    use _stop = stop
                    stop.Cancel()
                    do! serve
                }
            )
    }

let private headerBoundaries =
    testCaseTask "MCP HTTP headers stay on the original request and refuse unsafe values"
    <| fun () ->
        Fixtures.withDirectory "mcp-headers-" (fun root ->
            task {
                let data = Path.Combine(root, "data")
                let headerFile = Path.Combine(root, "header")
                let headerVariable = "GALATEA_MCP_HEADER_FIXTURE"
                let bearerVariable = "GALATEA_FIXTURE_MCP_BEARER"

                let variables =
                    [ bearerVariable, "fixture-bearer"; headerVariable, "from-environment" ]

                Fixtures.createPrivateDirectory data
                writeHeaderFile headerFile
                let destinationListener, destination = Fixtures.listenHttp ()
                use destinationListener = destinationListener
                let originListener, origin = Fixtures.listenHttp ()
                use originListener = originListener
                let originalRequests = ConcurrentQueue<string>()
                let unexpectedRequests = ConcurrentQueue<string>()

                let redirected (request: HttpListenerContext) =
                    unexpectedRequests.Enqueue(nonNull request.Request.RawUrl)
                    expectHeaders false request.Request
                    Expect.isNull request.Request.Headers["Authorization"] "redirect targets receive no bearer"
                    request.Response.StatusCode <- 404

                let original (request: HttpListenerContext) =
                    match (nonNull request.Request.Url).AbsolutePath with
                    | "/same"
                    | "/cross" as path ->
                        originalRequests.Enqueue path
                        expectHeaders true request.Request

                        Expect.equal
                            request.Request.Headers["Authorization"]
                            "Bearer fixture-bearer"
                            "MCP origin receives the bearer"

                        request.Response.RedirectLocation <-
                            (if path = "/same" then origin else destination) + "redirected"

                        request.Response.StatusCode <- 307
                    | _ -> redirected request

                use _originalServer = startServing originListener original
                use _redirectServer = startServing destinationListener redirected

                let configure suffix headers =
                    let mount =
                        TestJson.objectValue
                            [
                                "prefix", box "fixture"
                                "url", box (origin + suffix)
                                "required", box true
                                "auth", box (TestJson.objectValue [ "env", box bearerVariable ])
                                "headers",
                                box (
                                    JsonCodec.encodeToString (JsonCodec.list ProtocolCodecs.mcpHeaderDto) headers
                                    |> Fixtures.parseJson
                                )
                            ]

                    File.WriteAllText(
                        Config.configurationPath data,
                        TestJson.text (TestJson.objectValue [ "mcp", box [ mount ] ])
                    )

                for suffix in [ "same"; "cross" ] do
                    configure suffix (headerFixtures headerVariable headerFile)
                    let! code, errors = runHost variables data root
                    Expect.notEqual code 0 (suffix + " redirects fail the required mount")
                    Expect.stringContains errors "MCP" "HTTP startup explains the failed mount"
                    Expect.contains originalRequests ("/" + suffix) "the original request was sent"
                    Expect.isEmpty unexpectedRequests "the redirect is not followed"

                let count = originalRequests.Count
                File.WriteAllText(headerFile, "from-file\n")
                let! malformed, malformedError = runHost variables data root
                Expect.notEqual malformed 0 "a newline in a header file is refused"
                Expect.stringContains malformedError "MCP header" "runtime refusal identifies the header"
                Expect.equal originalRequests.Count count "malformed values stop the request"

                configure
                    "cross"
                    [
                        {
                            name = "authorization"
                            value = McpHeaderValueDto.Value "conflict"
                        }
                    ]

                let! conflict, conflictError = runHost variables data root
                Expect.notEqual conflict 0 "custom Authorization conflicts with bearer configuration"
                Expect.stringContains conflictError ".headers[0].name" "the invalid configuration points to the header"
                Expect.equal originalRequests.Count count "conflicting authorization stops the request"
            })

let tests =
    testList
        "MCP SDK adapters"
        [
            testList "unit" [ credentials; credentialFilePaths; responseLimit; contentHeaders ]
            testList
                "integration"
                [
                    headerBoundaries
                    testCaseTask
                        "MCP Streamable HTTP preserves typed arguments and reconnects after session expiry"
                        (fun () -> streamableHttp false)
                    testCaseTask "MCP reconnect finishes while the expired session DELETE withholds headers" (fun () ->
                        streamableHttp true)
                    yield! stdioCases
                ]
        ]
