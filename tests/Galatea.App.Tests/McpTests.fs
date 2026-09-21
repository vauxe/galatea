module Galatea.App.McpTests

open System
open System.IO
open System.Text.Json
open System.Threading.Tasks
open Expecto
open Galatea.App
open Galatea.Core
open Galatea.Runtime

let private requireOk label =
    function
    | Ok value -> value
    | Error error -> failtestf "%s failed: %A" label error

let private json (raw: string) =
    use document = JsonDocument.Parse raw
    document.RootElement.Clone()

let private limits: ContentLimits =
    { maxParts = 8
      maxInlineUtf8Bytes = 16_384L
      maxReferencedBytes = 65_536L
      maxPreviewUtf8Bytes = 1024L }

let private directory () =
    Path.Combine(Path.GetTempPath(), "galatea-mcp-test-" + Guid.NewGuid().ToString("N"))

let ``MCP pagination rejects a repeated cursor`` () =
    let mutable calls = 0

    let client: McpClient =
        { call =
            fun method _ ->
                calls <- calls + 1
                Expect.equal method "tools/list" "pagination keeps the requested method"
                Task.FromResult(json """{"tools":[],"nextCursor":"same"}""")
          notify = fun _ _ -> Task.FromResult()
          dispose = ignore }

    let failure =
        try
            McpDiscovery.listAll client "tools/list" "tools"
            |> fun pending -> pending.GetAwaiter().GetResult()
            |> ignore

            failtest "repeated MCP pagination unexpectedly completed"
        with failure ->
            failure.GetBaseException()

    Expect.stringContains failure.Message "repeated cursor" "the cycle is explicit"
    Expect.equal calls 2 "the first repeated cursor stops discovery"

let ``MCP timeout closes the physical transport`` () =
    let received =
        TaskCompletionSource<string option>(TaskCreationOptions.RunContinuationsAsynchronously)

    let mutable disposals = 0

    let transport: McpTransport =
        { send = fun _ -> Task.FromResult()
          receive = fun () -> received.Task
          dispose =
            fun () ->
                disposals <- disposals + 1
                received.TrySetResult None |> ignore }

    let client = McpJsonRpcClient.connect (TimeSpan.FromMilliseconds 50.0) transport

    let failure =
        try
            client.call "tools/list" (dict [])
            |> fun pending -> pending.GetAwaiter().GetResult()
            |> ignore

            failtest "an unanswered call unexpectedly completed"
        with failure ->
            failure.GetBaseException()

    Expect.isTrue (failure :? TimeoutException) "the unanswered call reports its deadline"
    Expect.equal disposals 1 "the transport closes before the call returns"

let ``MCP discovery publishes only server tools`` () =
    let client: McpClient =
        { call =
            fun method _ ->
                task {
                    match method with
                    | "initialize" ->
                        return
                            json
                                """{"protocolVersion":"2025-11-25","capabilities":{"tools":{},"resources":true,"prompts":"ignored"},"serverInfo":{"name":"test","version":"1"}}"""
                    | "tools/list" ->
                        return
                            json
                                """{"tools":[{"name":"echo","description":"Echo text.","inputSchema":{"type":"object"}}]}"""
                    | value -> return failwithf "unexpected MCP method %s" value
                }
          notify = fun _ _ -> Task.FromResult()
          dispose = ignore }

    let declarations, _ =
        McpDiscovery.discoverClient "remote" (TimeSpan.FromSeconds 2.0) client
        |> _.GetAwaiter().GetResult()

    let declaration = declarations |> List.exactlyOne
    Expect.equal declaration.publicName "remote_echo" "the server tool is namespaced"
    Expect.equal declaration.serverName "echo" "the declaration retains the server name"

let ``mounted MCP tools use the common capability adapter`` () =
    let path = directory ()

    use store = Store.openDirectory path |> requireOk "store"
    let mutable toolCalls = 0
    let mutable disposed = false

    let client: McpClient =
        { call =
            fun method _ ->
                task {
                    match method with
                    | "initialize" ->
                        return
                            json
                                """{"protocolVersion":"2025-11-25","capabilities":{"tools":{}},"serverInfo":{"name":"test","version":"1"}}"""
                    | "tools/list" ->
                        return
                            json
                                """{"tools":[{"name":"echo","description":"Echo text.","inputSchema":{"type":"object"}}]}"""
                    | "tools/call" ->
                        toolCalls <- toolCalls + 1

                        return
                            json
                                """{"content":[{"type":"audio","data":"AQID","mimeType":"audio/wav"},{"type":"text","text":"mounted-ok"}]}"""
                    | value -> return failwithf "unexpected MCP method %s" value
                }
          notify = fun _ _ -> Task.FromResult()
          dispose = fun () -> disposed <- true }

    let options: McpMountOptions =
        { prefix = "remote"
          auth = None
          writes = false
          discoveryTimeout = TimeSpan.FromSeconds 2.0
          callTimeout = TimeSpan.FromSeconds 2.0
          transport = McpMountTransport.Http(4096, "https://example.test/mcp") }

    let mounted =
        McpTools.mountClient limits store options client |> _.GetAwaiter().GetResult()

    try
        let handler = mounted.registrations |> List.exactlyOne

        let context =
            { session = SessionId.derive [ "mcp" ] |> requireOk "session"
              binding =
                { model = "test"
                  dialect = "test"
                  workingDirectory = path
                  tools = set [ handler.declaration.name ]
                  readScope = []
                  writeScope = [] }
              callId = CallId.derive [ "mcp" ] |> requireOk "call"
              attemptId = AttemptId.derive [ "mcp" ] |> requireOk "attempt"
              kind = AttemptKind.Execute
              deadline = Instant Int64.MaxValue
              stream = ignore
              observeUsage = ignore }

        let result =
            handler.execute
                context
                { providerCallId = "native"
                  name = handler.declaration.name
                  arguments = ExactText.tryCreate 1024L "{}" |> requireOk "arguments" }
                Threading.CancellationToken.None
            |> _.GetAwaiter().GetResult()

        match result with
        | CallOutcome.Returned(Some value) ->
            match AgentContent.content value with
            | [ ContentPart.Media audio; ContentPart.Text text ] ->
                Expect.equal (ExactText.value text) "mounted-ok" "text returns through AgentContent"
                Expect.equal (ExactContentRef.mediaType audio) "audio/wav" "audio keeps its media type"

                Expect.equal
                    (store.ReadContent(audio, 0L, 3, 1024) |> requireOk "audio bytes")
                    [| 1uy; 2uy; 3uy |]
                    "audio keeps its exact bytes"
            | content -> failtestf "unexpected MCP content: %A" content
        | other -> failtestf "unexpected MCP call result: %A" other

        Expect.equal toolCalls 1 "one committed handler call reaches MCP once"
    finally
        mounted.close ()
        Expect.isTrue disposed "the mount owns client cleanup"

let tests =
    testList
        "Galatea.App.McpTests"
        [ testList
              "unit"
              [ testCase "MCP pagination rejects a repeated cursor" ``MCP pagination rejects a repeated cursor``
                testCase "MCP timeout closes the physical transport" ``MCP timeout closes the physical transport``
                testCase "MCP discovery publishes only server tools" ``MCP discovery publishes only server tools``
                testCase
                    "mounted MCP tools use the common capability adapter"
                    ``mounted MCP tools use the common capability adapter`` ] ]
