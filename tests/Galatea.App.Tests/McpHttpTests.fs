module Galatea.App.McpHttpTests

open System
open System.IO
open System.Net
open System.Net.Http
open System.Net.Sockets
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.Agent
open Galatea.App.Common
open Galatea.App.Tools
open Galatea.TestSupport

let private maximum = 4 * 1024 * 1024

let private mountOptions transport =
    { prefix = "fixture"
      required = true
      auth = None
      discoveryTimeout = TimeSpan.FromSeconds 3.
      callTimeout = TimeSpan.FromSeconds 3.
      transport = transport }

let private context: ToolContext =
    { session = SessionId "test"
      turn = MessageId "turn"
      settings =
        { providerProfile = None
          instructions = None
          model = ""
          effort = None
          directory = Path.GetTempPath()
          tools = Set.empty
          mode = PermissionMode.Auto }
      directory = "/"
      sessionDirectory = "/"
      reviewedPath = None
      commitObservation = fun commit -> commit ()
      yieldTurn = ignore
      write = ignore
      save = fun _ _ -> failtest "This fixture returns text." }

let private noImages _ = failtest "This fixture returns text."
let private bearer value = Some(McpAuth.Environment value)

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
                McpToolAdapters.credential (Some(McpAuth.File file))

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
                                { new MemoryStream(Array.zeroCreate<byte> (maximum + 1), false) with
                                    override _.CanSeek = false }

                            let content = new StreamContent(streamed)

                            if declared then
                                content.Headers.ContentLength <- Nullable(int64 maximum + 1L)

                            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK, Content = content)) }

                use handler = new McpToolAdapters.ResponseHandler(maximum, endpoint, None, inner)
                use http = new HttpClient(handler, false)

                do!
                    throwsTask<InvalidDataException>
                        (fun () ->
                            task {
                                use! response = http.GetAsync(endpoint, HttpCompletionOption.ResponseHeadersRead)
                                use! body = response.Content.ReadAsStreamAsync()
                                let! _ = body.ReadExactlyAsync(Array.zeroCreate<byte> (maximum + 1)).AsTask()
                                return ()
                            })
                        "oversized content is refused"

        }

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
    Expect.equal tool.kind ToolKind.External "MCP tools require external authority"
    Expect.equal (tool.inlineWait "{}") (TimeSpan.FromSeconds 30.) "inline wait"

let private stdioCases =
    [ testCaseTask "MCP stdio forwards only the configured host variable names"
      <| fun () ->
          task {
              let passed = "GALATEA_STDIO_PASSED"
              let hidden = "GALATEA_STDIO_HIDDEN"

              let script =
                  """test "$GALATEA_STDIO_PASSED" = "fixture value" && test -z "${GALATEA_STDIO_HIDDEN+x}" || exit 31"""
                  + "\n"
                  + stdioScript

              let raw =
                  JsonSerializer.Serialize
                      {| mcp =
                          [ {| prefix = "fixture"
                               required = true
                               command = "/bin/sh"
                               args = [ "-c"; script; "fixture"; listResult [ declaration ] ]
                               env = [ passed ] |} ] |}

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
              Expect.equal echoed (Outcome.Returned [ Part.Text "echoed" ]) "stdio invocation"
              let! dropped = run """{"disconnect":true}"""

              match dropped with
              | Outcome.Failed _ -> ()
              | other -> failtestf "Expected a connection failure but received %A." other

              let! reconnected = run "{}"
              Expect.equal reconnected echoed "the next call reconnects"
              let! oversized = run """{"oversized":true}"""

              match oversized with
              | Outcome.Failed reason -> Expect.stringContains reason "4194304-byte limit" "stdio bounds each message"
              | other -> failtestf "Expected an oversized response failure but received %A." other
          }
      testCaseTask "MCP discovery refuses duplicate names, invalid names, and invalid schemas"
      <| fun () ->
          task {
              for declarations in
                  [ [ declaration; declaration ]
                    [ declaration.Replace("echo", "bad name") ]
                    [ declaration.Replace("{ \"type\": \"object\" }", "[]") ] ] do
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
          } ]

let private streamableHttp =
    testCaseTask "MCP Streamable HTTP preserves typed arguments and reconnects after session expiry"
    <| fun () ->
        task {
            use port = new TcpListener(IPAddress.Loopback, 0)
            port.Start()
            let number = (port.LocalEndpoint :?> IPEndPoint).Port
            port.Stop()
            let url = $"http://127.0.0.1:%d{number}/"
            use listener = new HttpListener()
            listener.Prefixes.Add url
            listener.Start()
            use stop = new CancellationTokenSource(TimeSpan.FromSeconds 10.)
            let authorization = "GALATEA_MCP_TEST_" + Guid.NewGuid().ToString("N")
            let storage = Directory.CreateTempSubdirectory("mcp-http-")
            Environment.SetEnvironmentVariable(authorization, "fixture-token")

            try
                let options =
                    { mountOptions (McpMountTransport.Http(maximum, url)) with
                        auth = bearer authorization }

                let arguments = """{"number":3.25,"flag":true,"list":[0,null],"object":{"x":"y"}}"""

                let server =
                    task {
                        let mutable session = 0
                        let mutable calls = 0

                        let mutable closed = false

                        while not closed do
                            let! request = listener.GetContextAsync().WaitAsync stop.Token
                            use response = request.Response
                            response.ContentLength64 <- 0L

                            Expect.equal
                                request.Request.Headers["Authorization"]
                                "Bearer fixture-token"
                                "configured bearer header"

                            if request.Request.HttpMethod = "POST" then
                                use! body =
                                    JsonDocument.ParseAsync(request.Request.InputStream, cancellationToken = stop.Token)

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

                                        let bytes =
                                            Utf8.encode (if stream then "data: " + envelope + "\n\n" else envelope)

                                        response.ContentType <-
                                            if stream then "text/event-stream" else "application/json"

                                        response.ContentLength64 <- int64 bytes.Length
                                        do! response.OutputStream.WriteAsync(bytes, stop.Token)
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

                                    Expect.equal
                                        request.Request.Headers["Mcp-Session-Id"]
                                        (string session)
                                        "SDK tracks the session"

                                    let actual = root.GetProperty("params").GetProperty("arguments")
                                    use expected = JsonDocument.Parse arguments

                                    Expect.isTrue
                                        (JsonElement.DeepEquals(actual, expected.RootElement))
                                        "argument JSON types are preserved"

                                    if calls = 2 then
                                        response.StatusCode <- 404
                                    else
                                        do! respond echoResult true
                                | other -> failtestf "Unexpected MCP method %s." other
                            elif request.Request.HttpMethod = "DELETE" then
                                response.StatusCode <- 204
                                closed <- calls = 3 && request.Request.Headers["Mcp-Session-Id"] = string session
                            else
                                response.StatusCode <- 405

                        Expect.equal session 2 "an expired session is initialized once, on the next call"
                    }

                let! mounted =
                    McpToolAdapters.mount (ExecutionEnvironment.keepEnvironment Set.empty) noImages options stop.Token

                use mount = Result.defaultWith failtest mounted
                let tool = List.exactlyOne mount.tools
                validateTool tool

                let run () =
                    tool.run
                        { context with
                            sessionDirectory = storage.FullName }
                        arguments
                        stop.Token

                let! first = run ()
                Expect.equal first (Outcome.Returned [ Part.Text "echoed" ]) "SSE tool response"
                let! expired = run ()

                match expired with
                | Outcome.Failed _ -> ()
                | other -> failtestf "Expected session expiry but received %A." other

                let! recovered = run ()
                Expect.equal recovered first "the next call succeeds after reconnect"
                do! mount.close ()
                do! server
            finally
                Environment.SetEnvironmentVariable(authorization, null)
                storage.Delete(true)
        }

let tests =
    testList
        "MCP SDK adapters"
        [ testList "unit" [ credentials; responseLimit ]
          testList "integration" (streamableHttp :: stdioCases) ]
