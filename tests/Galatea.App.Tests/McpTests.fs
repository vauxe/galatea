module Galatea.App.McpTests

open System
open System.IO
open System.Text.Json
open System.Threading
open System.Threading.Channels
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

let ``an MCP client and its transport dispose once through IDisposable`` () =
    let mutable transportDisposals = 0

    let closed =
        TaskCompletionSource<string option>(TaskCreationOptions.RunContinuationsAsynchronously)

    let transport: McpTransport =
        { send = fun _ -> Task.FromResult()
          receive = fun () -> closed.Task
          dispose =
            fun () ->
                transportDisposals <- transportDisposals + 1
                closed.TrySetResult None |> ignore }

    do
        use client = McpJsonRpcClient.connect (TimeSpan.FromSeconds 1.0) transport
        Expect.isFalse (client.isClosed ()) "the client starts open"

    Expect.equal transportDisposals 1 "leaving scope disposes the transport once"

let ``MCP pagination rejects a repeated cursor`` () =
    task {
        let mutable calls = 0

        let client: McpClient =
            { call =
                fun method _ _ ->
                    calls <- calls + 1
                    Expect.equal method "tools/list" "pagination keeps the requested method"
                    Task.FromResult(json """{"tools":[],"nextCursor":"same"}""")
              notify = fun _ _ -> Task.FromResult()
              isClosed = fun () -> false
              dispose = ignore }

        let! failure =
            task {
                try
                    let! awaited1 = (McpDiscovery.listAll client "tools/list" "tools" CancellationToken.None)
                    awaited1 |> ignore
                    return failtest "repeated MCP pagination unexpectedly completed"
                with failure ->
                    return failure.GetBaseException()
            }

        Expect.stringContains failure.Message "repeated cursor" "the cycle is explicit"
        Expect.isTrue (failure :? InvalidDataException) "invalid pagination is a protocol failure"
        return Expect.equal calls 2 "the first repeated cursor stops discovery"
    }

let ``MCP closes oversized stdio without waiting for a newline`` () =
    task {
        if OperatingSystem.IsWindows() then
            skiptest "Unix stdio fixture"

        let transport =
            McpStdioTransport.stdioTransport
                1024
                "/bin/sh"
                [ "-c"; "printf '%01025d' 0; IFS= read -r request; IFS= read -r heldopen" ]

        use client = McpJsonRpcClient.connect (TimeSpan.FromSeconds 30.) transport

        do!
            Galatea.TestSupport.throwsTask<InvalidDataException>
                (fun () ->
                    task {
                        let! _ =
                            (client.call "tools/list" McpJsonRpcClient.emptyObj CancellationToken.None)
                                .WaitAsync(TimeSpan.FromSeconds 5.)

                        return ()
                    })
                "the protocol failure precedes the call deadline while the server holds stdout open"

        Expect.isTrue (client.isClosed ()) "oversized unterminated output closes the failed transport"
    }

let ``MCP handshake validation returns protocol refusals`` () =
    for raw in
        [ "[]"
          "{}"
          """{"protocolVersion":"older"}"""
          """{"protocolVersion":"2025-11-25","capabilities":[]}"""
          """{"protocolVersion":"2025-11-25","capabilities":{},"serverInfo":{}}"""
          """{"protocolVersion":"2025-11-25","capabilities":{"tools":true},"serverInfo":{"name":"test","version":"1"}}""" ] do
        Expect.isError (McpHandshake.validateInitializeResult (json raw)) "malformed server data is a Result"

let ``MCP rejects an oversized schema before publishing and closes the acquired client`` () =
    task {
        let path = directory ()
        use store = Store.openDirectory path |> requireOk "store"
        let mutable disposals = 0
        let mutable published = 0

        let client: McpClient =
            { call =
                fun method _ _ ->
                    Task.FromResult(
                        match method with
                        | "initialize" ->
                            json
                                """{"protocolVersion":"2025-11-25","capabilities":{"tools":{}},"serverInfo":{"name":"test","version":"1"}}"""
                        | "tools/list" ->
                            JsonSerializer.SerializeToElement
                                {| tools =
                                    [| {| name = "valid"
                                          inputSchema = {| padding = "" |} |}
                                       {| name = "large"
                                          inputSchema = {| padding = String.replicate 65_537 "x" |} |} |] |}
                        | _ -> failtest "unexpected MCP request"
                    )
              notify = fun _ _ -> Task.FromResult()
              isClosed = fun () -> false
              dispose = fun () -> disposals <- disposals + 1 }

        let options: McpMountOptions =
            { prefix = "schema"
              required = false
              auth = None
              discoveryTimeout = TimeSpan.FromSeconds 2.
              callTimeout = TimeSpan.FromSeconds 2.
              transport = McpMountTransport.Stdio(1_048_576, "unused", []) }

        let! failure =
            task {
                try
                    let! mounted = McpTools.mountClient limits store options (fun () -> client) CancellationToken.None
                    published <- mounted.registrations.Length
                    mounted.close ()
                    return failtest "an oversized schema unexpectedly mounted"
                with failure ->
                    return failure
            }

        Expect.isTrue (failure :? InvalidDataException) "the invalid declaration reports a protocol failure"
        Expect.stringContains failure.Message "schema_large' inputSchema" "the diagnostic names the rejected schema"
        Expect.equal published 0 "a preceding valid declaration cannot publish a partial catalog"
        return Expect.equal disposals 1 "bounded setup retains cleanup ownership until validation succeeds"
    }

let ``failed MCP discovery retains protocol and cleanup failures`` () =
    task {
        let client: McpClient =
            { call = fun _ _ _ -> Task.FromResult(json "[]")
              notify = fun _ _ -> Task.FromResult()
              isClosed = fun () -> false
              dispose = fun () -> raise (TimeoutException "fixture cleanup did not finish") }

        let! failure =
            task {
                try
                    let! _ =
                        McpDiscovery.discoverClient "broken" (TimeSpan.FromSeconds 2.) client CancellationToken.None

                    return failtest "invalid discovery unexpectedly completed"
                with failure ->
                    return failure
            }

        match failure with
        | :? AggregateException as aggregate ->
            Expect.equal aggregate.InnerExceptions.Count 2 "setup and cleanup retain separate failures"
            Expect.isTrue (aggregate.InnerExceptions[0] :? InvalidDataException) "protocol failure remains primary"

            Expect.stringContains
                aggregate.InnerExceptions[1].Message
                "fixture cleanup did not finish"
                "cleanup remains visible"
        | _ -> failtestf "expected both discovery and cleanup failures, received %A" failure
    }

let ``an MCP mount refuses a missing credential before connecting`` () =
    task {
        let path = directory ()
        use store = Store.openDirectory path |> requireOk "store"

        let options: McpMountOptions =
            { prefix = "credential"
              required = false
              auth = Some(McpAuth.Environment("GALATEA_MISSING_MCP_" + Guid.NewGuid().ToString("N")))
              discoveryTimeout = TimeSpan.FromSeconds 2.
              callTimeout = TimeSpan.FromSeconds 2.
              transport = McpMountTransport.Http(4096, "http://127.0.0.1:1/") }

        match! McpTools.mount limits store options CancellationToken.None with
        | Ok mounted ->
            mounted.close ()
            return failtest "a missing credential unexpectedly mounted"
        | Error reason ->
            return Expect.equal reason "MCP credential environment variable is missing." "the refusal precedes HTTP I/O"
    }

let ``an MCP deadline ends one call and keeps the connection`` () =
    task {
        let received =
            TaskCompletionSource<string option>(TaskCreationOptions.RunContinuationsAsynchronously)

        let ended =
            TaskCompletionSource<string option>(TaskCreationOptions.RunContinuationsAsynchronously)

        let sent = Collections.Concurrent.ConcurrentQueue<JsonElement>()
        let mutable disposals = 0

        let transport: McpTransport =
            { send =
                fun line ->
                    let message = json line
                    sent.Enqueue message

                    // Answer only the second request, after the first has expired.
                    match message.TryGetProperty "id", message.TryGetProperty "method" with
                    | (true, id), (true, methodName) when methodName.GetString() = "tools/list" && id.GetInt32() = 2 ->
                        task {
                            do! Task.Yield()

                            received.TrySetResult(Some """{"jsonrpc":"2.0","id":2,"result":{"tools":[]}}""")
                            |> ignore
                        }
                    | _ -> Task.FromResult()
              receive =
                let mutable first = true

                fun () ->
                    if first then
                        first <- false
                        received.Task
                    else
                        ended.Task
              dispose =
                fun () ->
                    disposals <- disposals + 1
                    received.TrySetResult None |> ignore
                    ended.TrySetResult None |> ignore }

        let client = McpJsonRpcClient.connect (TimeSpan.FromSeconds 1.0) transport

        use _cleanup =
            { new IDisposable with
                member _.Dispose() = client.dispose () }

        let! failure =
            task {
                try
                    let! awaited3 = (client.call "tools/list" (dict []) Threading.CancellationToken.None)
                    awaited3 |> ignore
                    return failtest "an unanswered call unexpectedly completed"
                with failure ->
                    return failure.GetBaseException()
            }

        Expect.isTrue (failure :? TimeoutException) "the unanswered call reports its deadline"
        Expect.equal disposals 0 "one slow call does not close the connection"
        Expect.isFalse (client.isClosed ()) "the connection remains usable"

        let cancelled =
            sent
            |> Seq.tryFind (fun message ->
                match message.TryGetProperty "method" with
                | true, methodName -> methodName.GetString() = "notifications/cancelled"
                | false, _ -> false)
            |> Option.defaultWith (fun () -> failtest "the server was not told to cancel the expired request")

        Expect.equal
            (cancelled.GetProperty("params").GetProperty("requestId").GetInt32())
            1
            "cancellation names the request"

        let! result = client.call "tools/list" (dict []) Threading.CancellationToken.None
        return Expect.equal (result.GetProperty("tools").GetArrayLength()) 0 "a later call still receives its response"
    }

let ``a failed transport cleanup does not replace the reason calls failed`` () =
    task {
        let received =
            TaskCompletionSource<string option>(TaskCreationOptions.RunContinuationsAsynchronously)

        let transport: McpTransport =
            { send = fun _ -> Task.FromResult()
              receive = fun () -> received.Task
              dispose = fun () -> raise (TimeoutException "process did not stop") }

        let client = McpJsonRpcClient.connect (TimeSpan.FromSeconds 5.0) transport
        let pending = client.call "tools/list" (dict []) Threading.CancellationToken.None
        received.TrySetException(IOException "server pipe closed") |> ignore

        let! failure =
            task {
                try
                    let! awaited6 = pending
                    awaited6 |> ignore
                    return failtest "the call unexpectedly completed"
                with failure ->
                    return failure
            }

        Expect.isTrue (failure :? IOException) "the caller receives the transport failure itself"
        Expect.isTrue (client.isClosed ()) "the client is closed despite the cleanup failure"

        return
            Expect.throwsT<TimeoutException>
                client.dispose
                "explicit disposal reports cleanup failure without rewriting the call result"
    }

// Public so System.Text.Json invokes the property while serializing the request.
type SerializedParameters(read: unit -> string) =
    member _.value = read ()

let ``cancellation during serialization sends neither a request nor a cancellation`` () =
    task {
        use entered = new ManualResetEventSlim()
        use release = new ManualResetEventSlim()
        use cancellation = new CancellationTokenSource()
        let received = Channel.CreateUnbounded<string option>()
        let sent = Collections.Concurrent.ConcurrentQueue<JsonElement>()

        let transport: McpTransport =
            { send =
                fun line ->
                    let request = json line
                    sent.Enqueue request

                    received.Writer.TryWrite(
                        Some(
                            JsonSerializer.Serialize
                                {| jsonrpc = "2.0"
                                   id = request.GetProperty("id")
                                   result = {| tools = ([||]: obj array) |} |}
                        )
                    )
                    |> ignore

                    Task.FromResult()
              receive = fun () -> received.Reader.ReadAsync().AsTask()
              dispose = fun () -> received.Writer.TryWrite None |> ignore }

        let client = McpJsonRpcClient.connect (TimeSpan.FromSeconds 5.) transport

        try
            let parameters =
                SerializedParameters(fun () ->
                    entered.Set()

                    if not (release.Wait(TimeSpan.FromSeconds 5.)) then
                        failwith "Serialization was not released."

                    "payload")

            let call =
                Task.Run<JsonElement>(
                    Func<Task<JsonElement>>(fun () -> client.call "tools/call" parameters cancellation.Token)
                )

            let! awaited1 = Galatea.TestSupport.TestWait.ForSignal(entered.WaitHandle, TimeSpan.FromSeconds 5.)
            Expect.isTrue (awaited1) "serialization reached its synchronization point"
            cancellation.Cancel()
            release.Set()

            do!
                (Galatea.TestSupport.throwsTask<OperationCanceledException>
                    (fun () ->
                        task {
                            let! _ = call.WaitAsync(TimeSpan.FromSeconds 5.)
                            return ()
                        })
                    "cancellation is checked before dispatch")

            Expect.isEmpty (sent.ToArray()) "no request identity reached the server"
            let! _ = (client.call "tools/list" (dict []) CancellationToken.None).WaitAsync(TimeSpan.FromSeconds 5.)
            Expect.equal sent.Count 1 "a later call still receives its response"
            return Expect.isFalse (client.isClosed ()) "pre-dispatch cancellation preserves the connection"
        finally
            release.Set()
            client.dispose ()
    }

let ``cancellation waits for the request write without delaying the caller`` () =
    task {
        for cancelInSend, failWrite in [ false, false; false, true; true, false; true, true ] do
            use cancellation = new CancellationTokenSource()
            let received = Channel.CreateUnbounded<string option>()
            let sent = Collections.Concurrent.ConcurrentQueue<JsonElement>()

            let release =
                TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

            let settled =
                TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

            let transport: McpTransport =
                { send =
                    fun line ->
                        task {
                            let request = json line

                            if request.GetProperty("method").GetString() = "tools/call" then
                                if cancelInSend then
                                    cancellation.Cancel()

                                do! release.Task

                            sent.Enqueue request

                            if request.GetProperty("method").GetString() = "notifications/cancelled" then
                                settled.TrySetResult() |> ignore
                        }
                  receive = fun () -> received.Reader.ReadAsync().AsTask()
                  dispose =
                    fun () ->
                        received.Writer.TryWrite None |> ignore
                        settled.TrySetResult() |> ignore }

            let client = McpJsonRpcClient.connect (TimeSpan.FromSeconds 5.) transport

            try
                let call = client.call "tools/call" (dict []) cancellation.Token
                cancellation.Cancel()

                do!
                    (Galatea.TestSupport.throwsTask<OperationCanceledException>
                        (fun () ->
                            task {
                                let! _ = call.WaitAsync(TimeSpan.FromSeconds 5.)
                                return ()
                            })
                        "the caller stops waiting while the physical write remains pending")

                Expect.isEmpty (sent.ToArray()) "no cancellation can overtake the pending write"
                Expect.isFalse (client.isClosed ()) "cancellation alone keeps the connection"

                if failWrite then
                    release.TrySetException(IOException "write failed") |> ignore
                else
                    release.TrySetResult() |> ignore

                do! settled.Task.WaitAsync(TimeSpan.FromSeconds 5.)

                if failWrite then
                    Expect.isTrue (client.isClosed ()) "a late physical write failure still closes the transport"
                    Expect.isEmpty (sent.ToArray()) "failed writes send no cancellation"
                else
                    let messages = sent.ToArray()

                    Expect.equal
                        (messages |> Array.map (fun message -> message.GetProperty("method").GetString()))
                        [| "tools/call"; "notifications/cancelled" |]
                        "the cancellation follows the request on the wire"

                    Expect.equal
                        (messages[1].GetProperty("params").GetProperty("requestId").GetInt32())
                        (messages[0].GetProperty("id").GetInt32())
                        "cancellation identifies the original request"

                    Expect.isFalse (client.isClosed ()) "the connection remains available"
            finally
                release.TrySetResult() |> ignore
                client.dispose ()

        return ()
    }

let private executePrepared (adapter: ToolAdapter) (context: OperationContext) request cancellation =
    match adapter.prepare context.callId request with
    | Ok prepared -> prepared.run context cancellation
    | Error reason ->
        Task.FromResult(CallOutcome.Refused(Problem.create (Content.text limits reason |> requireOk "reason")))

let ``a closed MCP mount reconnects with a fresh handshake`` () =
    task {
        let path = directory ()
        use store = Store.openDirectory path |> requireOk "store"
        let methods = Collections.Generic.List<int * string>()
        let mutable connections = 0

        let connect () =
            connections <- connections + 1
            let connection = connections
            let mutable closed = false

            { call =
                fun method _ _ ->
                    task {
                        methods.Add((connection, method))

                        match method with
                        | "initialize" ->
                            return
                                json
                                    """{"protocolVersion":"2025-11-25","capabilities":{"tools":{}},"serverInfo":{"name":"test","version":"1"}}"""
                        | "tools/list" ->
                            // The transport dies after discovery.
                            closed <- true

                            return
                                json
                                    """{"tools":[{"name":"echo","description":"Echo text.","inputSchema":{"type":"object"}}]}"""
                        | "tools/call" -> return json """{"content":[{"type":"text","text":"reconnected"}]}"""
                        | value -> return failwithf "unexpected MCP method %s" value
                    }
              notify = fun _ _ -> Task.FromResult()
              isClosed = fun () -> closed
              dispose = ignore }

        let options: McpMountOptions =
            { prefix = "remote"
              auth = None
              required = false
              discoveryTimeout = TimeSpan.FromSeconds 2.0
              callTimeout = TimeSpan.FromSeconds 2.0
              transport = McpMountTransport.Http(4096, "https://example.test/mcp") }

        let! mounted = McpTools.mountClient limits store options connect CancellationToken.None
        let handler = mounted.registrations |> List.exactlyOne

        let context =
            { session = SessionId.derive [ "mcp" ] |> requireOk "session"
              binding =
                { model = "test"
                  dialect = "test"
                  reasoningEffort = None
                  workingDirectory = path
                  tools = set [ handler.declaration.name ] }
              callId = CallId.derive [ "mcp" ] |> requireOk "call"


              deadline = Instant Int64.MaxValue
              stream = ignore
              observeUsage = ignore }

        let! result =
            executePrepared
                handler
                context
                { name = handler.declaration.name
                  arguments = ExactText.tryCreate 1024L "{}" |> requireOk "arguments" }
                Threading.CancellationToken.None


        match result with
        | CallOutcome.Returned(Some content) ->
            match AgentContent.parts content with
            | [ ContentPart.Text text ] ->
                Expect.equal (ExactText.value text) "reconnected" "the call uses the new connection"
            | other -> failtestf "unexpected MCP content: %A" other
        | other -> failtestf "unexpected MCP call result: %A" other

        Expect.equal
            (List.ofSeq methods)
            [ 1, "initialize"; 1, "tools/list"; 2, "initialize"; 2, "tools/call" ]
            "the replacement connection repeats only the handshake"

        return mounted.close ()
    }

let ``MCP discovery publishes only server tools`` () =
    task {
        let client: McpClient =
            { call =
                fun method _ _ ->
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
              isClosed = fun () -> false
              dispose = ignore }

        let! declarations =
            McpDiscovery.discoverClient "remote" (TimeSpan.FromSeconds 2.0) client CancellationToken.None

        let declaration = declarations |> List.exactlyOne
        Expect.equal declaration.publicName "remote_echo" "the server tool is namespaced"
        return Expect.equal declaration.serverName "echo" "the declaration retains the server name"
    }

let ``mounted MCP tools use the common capability adapter`` () =
    task {
        let path = directory ()
        use store = Store.openDirectory path |> requireOk "store"
        let mutable toolCalls = 0
        let mutable disposed = false

        let client: McpClient =
            { call =
                fun method _ _ ->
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
              isClosed = fun () -> false
              dispose = fun () -> disposed <- true }

        let options: McpMountOptions =
            { prefix = "remote"
              auth = None
              required = false
              discoveryTimeout = TimeSpan.FromSeconds 2.0
              callTimeout = TimeSpan.FromSeconds 2.0
              transport = McpMountTransport.Http(4096, "https://example.test/mcp") }

        let! mounted = McpTools.mountClient limits store options (fun () -> client) CancellationToken.None

        try
            let handler = mounted.registrations |> List.exactlyOne

            let binding =
                { model = "test"
                  dialect = "test"
                  reasoningEffort = None
                  workingDirectory = path
                  tools = set [ handler.declaration.name; "delegate" ] }

            let owner = InputSource.User

            let body text =
                Content.text limits text |> requireOk "body"

            let exact text =
                ExactText.tryCreate 16_384L text |> requireOk "text"

            let receipt =
                store.AdmitMessage(
                    limits,
                    { requestId = "first"
                      selector = "main"
                      requestedWorkdir = None
                      binding = binding
                      content = body "start" }
                )
                |> requireOk "admit"

            let context =
                { session = receipt.session
                  binding = binding
                  callId = CallId.derive [ "mcp" ] |> requireOk "call"


                  deadline = Instant Int64.MaxValue
                  stream = ignore
                  observeUsage = ignore }

            let! result =
                executePrepared
                    handler
                    context
                    { name = handler.declaration.name
                      arguments = ExactText.tryCreate 1024L "{}" |> requireOk "arguments" }
                    Threading.CancellationToken.None


            match result with
            | CallOutcome.Returned(Some value) ->
                match AgentContent.parts value with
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
            let root = store.Session context.session |> requireOk "root" |> Option.get
            Expect.isTrue (ToolAdapter.available root handler) "root keeps its configured service grant"

            let createChild parent childBinding =
                match store.PresentationEpoch parent |> requireOk "epoch" with
                | Some epoch -> store.RecordPresentation(limits, parent, epoch) |> requireOk "presentation"
                | None -> ()

                let current = store.Session parent |> requireOk "parent" |> Option.get

                let history, envelopes =
                    store.Conversation(parent, limits) |> requireOk "conversation"

                let inputs = store.PendingInputs parent |> requireOk "inputs"
                let declaration = ToolContracts.declaration "delegate" "Delegate" "{}"

                let _, observation =
                    store.BeginModelStep(
                        { facts =
                            { session = parent
                              purpose = ModelPurpose.Respond
                              imageDetailPolicy = ImageDetailPolicy.PerImage
                              binding = current.binding
                              prefix = body "instructions"
                              prefixDigest = "prefix"
                              tools = [ declaration ]
                              inputs = inputs |> List.map _.id }
                          conversation = Transcript.appendInputs history inputs
                          envelopes = envelopes },
                        Instant 1L
                    )
                    |> requireOk "turn"

                let _, calls, _ =
                    store.CommitTurn(
                        limits,
                        observation.id,
                        { items =
                            [ ModelItem.ToolCall
                                  { name = "delegate"
                                    providerCallId = "child"
                                    arguments = exact "{}" } ]
                          envelope = None
                          visibleReasoning = None
                          stopReason = StopReason.ToolUse
                          usage = ModelUsage.unknown },
                        (fun _ _ -> Ok(CallResources.execution None)),
                        Instant 2L
                    )
                    |> requireOk "commit"

                let call = List.exactlyOne calls
                store.StartTool(call.id, Instant 3L) |> requireOk "claim" |> ignore

                store.StartChild(
                    limits,
                    call.id,
                    { definition = (exact "child")
                      inputs = body "context"
                      binding = childBinding
                      goal = false }
                )
                |> requireOk "child"

            let child = createChild root.id binding
            let childSession = store.Session child |> requireOk "child session" |> Option.get
            Expect.isTrue (ToolAdapter.available childSession handler) "a child can use a selected service"

            Expect.equal
                (ToolAdapter.offered false childSession [ handler ])
                [ handler.declaration ]
                "child publication includes selected MCP tools"

            let nestedBinding =
                { binding with
                    workingDirectory = Path.Combine(path, "copy") }

            let nested = createChild child nestedBinding

            for session in [ child; nested ] do
                let current = store.Session session |> requireOk "descendant" |> Option.get
                Expect.isTrue (ToolAdapter.available current handler) "descendants inherit selected service tools"

            store.ApplyControl(
                limits,
                root.id,
                "remove-service",
                owner,
                SessionControl.Bind
                    { BindingChange.empty with
                        tools = Some(Set.singleton "delegate") },
                Instant 4L
            )
            |> requireOk "revoke service"
            |> ignore

            let revoked = store.Session root.id |> requireOk "revoked root" |> Option.get
            return Expect.isFalse (ToolAdapter.available revoked handler) "a revoked service grant is unavailable"
        finally
            mounted.close ()
            Expect.isTrue disposed "the mount owns client cleanup"
    }

let private lifecycleOptions =
    { prefix = "remote"
      auth = None
      required = false
      discoveryTimeout = TimeSpan.FromSeconds 30.
      callTimeout = TimeSpan.FromSeconds 30.
      transport = McpMountTransport.Http(4096, "https://example.test/mcp") }

let private initialized =
    json
        """{"protocolVersion":"2025-11-25","capabilities":{"tools":{}},"serverInfo":{"name":"fixture","version":"1"}}"""

let private advertised =
    json """{"tools":[{"name":"read","description":"Read","inputSchema":{"type":"object"}}]}"""

let private invocation root name =
    { session = SessionId.derive [ "lifecycle" ] |> requireOk "session"
      binding =
        { model = "test"
          dialect = "test"
          reasoningEffort = None
          workingDirectory = root
          tools = set [ name ] }
      callId = CallId.derive [ "lifecycle" ] |> requireOk "call"

      deadline = Instant Int64.MaxValue
      stream = ignore
      observeUsage = ignore }

let ``closing a mount owns a replacement handshake and rejects later calls`` () =
    task {
        let path = directory ()
        use store = Store.openDirectory path |> requireOk "store"
        use entered = new ManualResetEventSlim(false)

        let waiting =
            TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously)

        let mutable connections = 0
        let mutable firstDead = false
        let disposals = Array.zeroCreate<int> 2
        let mutable tools = 0

        let connect () =
            let index = Interlocked.Increment(&connections) - 1

            { call =
                fun method _ _ ->
                    task {
                        match method with
                        | "initialize" when index = 1 ->
                            entered.Set()
                            return! waiting.Task
                        | "initialize" -> return initialized
                        | "tools/list" -> return advertised
                        | "tools/call" ->
                            Interlocked.Increment(&tools) |> ignore
                            return json """{"content":[]}"""
                        | _ -> return failwith "unexpected method"
                    }
              notify = fun _ _ -> Task.FromResult()
              isClosed = fun () -> index = 0 && firstDead
              dispose =
                fun () ->
                    Interlocked.Increment(&disposals[index]) |> ignore

                    if index = 1 then
                        waiting.TrySetException(ObjectDisposedException "replacement") |> ignore }

        let! mounted = McpTools.mountClient limits store lifecycleOptions connect CancellationToken.None
        let handler = List.exactlyOne mounted.registrations
        let context = invocation path handler.declaration.name

        let call =
            { name = handler.declaration.name
              arguments = ExactText.tryCreate 1024L "{}" |> requireOk "arguments" }

        firstDead <- true
        let executing = executePrepared handler context call CancellationToken.None

        try
            let! awaited2 = Galatea.TestSupport.TestWait.ForSignal(entered.WaitHandle, TimeSpan.FromSeconds 2.)
            Expect.isTrue (awaited2) "replacement initialize entered"
            let closing = Task.Run(fun () -> mounted.close ())
            do! closing.WaitAsync(TimeSpan.FromSeconds 3.)

            do!
                (Galatea.TestSupport.throwsTask<exn>
                    (fun () ->
                        task {
                            let! _ = executing
                            return ()
                        })
                    "closure interrupts replacement initialize")

            do!
                (Galatea.TestSupport.throwsTask<ObjectDisposedException>
                    (fun () ->
                        task {
                            let! _ = executePrepared handler context call CancellationToken.None
                            return ()
                        })
                    "closed mount refuses new work even when the client reports open")

            mounted.close ()
            Expect.equal connections 2 "closure does not create a replacement"
            Expect.equal (Array.toList disposals) [ 1; 1 ] "each owned client is disposed once"
            return Expect.equal tools 0 "no tools call escapes the interrupted handshake"
        finally
            waiting.TrySetException(ObjectDisposedException "test end") |> ignore

            try
                mounted.close ()
            with _ ->
                ()
    }

let ``failed old cleanup prevents another MCP process from being started`` () =
    task {
        let path = directory ()
        use store = Store.openDirectory path |> requireOk "store"
        let mutable dead = false
        let mutable connections = 0
        let mutable disposals = 0

        let connect () =
            connections <- connections + 1

            { call = fun method _ _ -> Task.FromResult(if method = "initialize" then initialized else advertised)
              notify = fun _ _ -> Task.FromResult()
              isClosed = fun () -> dead
              dispose =
                fun () ->
                    disposals <- disposals + 1
                    invalidOp "old process cleanup failed" }

        let! mounted = McpTools.mountClient limits store lifecycleOptions connect CancellationToken.None
        dead <- true
        let handler = List.exactlyOne mounted.registrations

        let call =
            { name = handler.declaration.name
              arguments = ExactText.tryCreate 1024L "{}" |> requireOk "arguments" }

        do!
            (Galatea.TestSupport.throwsTask<exn>
                (fun () ->
                    task {
                        let! _ = executePrepared handler (invocation path call.name) call CancellationToken.None

                        return ()
                    })
                "reconnect does not hide an unresolved owner")

        Expect.throws mounted.close "host sees the cleanup failure"
        Expect.equal connections 1 "no second process is started"
        return Expect.equal disposals 1 "cleanup failure is retained without repeating effects"
    }

let ``cancelled MCP setup closes its client and cannot send late initialization`` () =
    task {
        let path = directory ()
        use store = Store.openDirectory path |> requireOk "store"
        use stop = new CancellationTokenSource()
        let pending = TaskCompletionSource<JsonElement>()
        let mutable disposals = 0
        let mutable notifications = 0

        let client =
            { call =
                fun _ _ token ->
                    Expect.equal token stop.Token "setup passes caller cancellation"
                    pending.Task
              notify =
                fun _ _ ->
                    Interlocked.Increment(&notifications) |> ignore
                    Task.FromResult()
              isClosed = fun () -> false
              dispose = fun () -> Interlocked.Increment(&disposals) |> ignore }

        let mounting =
            McpTools.mountClient limits store lifecycleOptions (fun () -> client) stop.Token

        stop.Cancel()

        try
            let mutable observed: OperationCanceledException option = None

            try
                let! awaited23 = mounting.WaitAsync(TimeSpan.FromSeconds 2.)
                awaited23 |> ignore
            with :? OperationCanceledException as failure ->
                observed <- Some failure

            Expect.isSome observed "cancelled setup does not wait for the discovery timeout"
            Expect.equal observed.Value.CancellationToken stop.Token "cancellation keeps its source"
            Expect.equal disposals 1 "the unmounted client is still owned"
        finally
            pending.TrySetResult initialized |> ignore

        return Expect.equal notifications 0 "a cancelled handshake cannot send initialized"
    }

let tests =
    testList
        "Galatea.App.McpTests"
        [ testList
              "unit"
              [ testCaseTask
                    "closing a mount owns a replacement handshake and rejects later calls"
                    ``closing a mount owns a replacement handshake and rejects later calls``
                testCaseTask
                    "failed old cleanup prevents another MCP process from being started"
                    ``failed old cleanup prevents another MCP process from being started``
                testCaseTask
                    "cancelled MCP setup closes its client and cannot send late initialization"
                    ``cancelled MCP setup closes its client and cannot send late initialization``
                testCase
                    "an MCP client and its transport dispose once through IDisposable"
                    ``an MCP client and its transport dispose once through IDisposable``
                testCaseTask "MCP pagination rejects a repeated cursor" ``MCP pagination rejects a repeated cursor``
                testCase
                    "MCP handshake validation returns protocol refusals"
                    ``MCP handshake validation returns protocol refusals``
                testCaseTask
                    "MCP rejects an oversized schema before publishing and closes the acquired client"
                    ``MCP rejects an oversized schema before publishing and closes the acquired client``
                testCaseTask
                    "an MCP mount refuses a missing credential before connecting"
                    ``an MCP mount refuses a missing credential before connecting``
                testCaseTask
                    "failed MCP discovery retains protocol and cleanup failures"
                    ``failed MCP discovery retains protocol and cleanup failures``
                testCaseTask
                    "an MCP deadline ends one call and keeps the connection"
                    ``an MCP deadline ends one call and keeps the connection``
                testCaseTask
                    "a failed transport cleanup does not replace the reason calls failed"
                    ``a failed transport cleanup does not replace the reason calls failed``
                testCaseTask
                    "cancellation during serialization sends neither a request nor a cancellation"
                    ``cancellation during serialization sends neither a request nor a cancellation``
                testCaseTask
                    "cancellation waits for the request write without delaying the caller"
                    ``cancellation waits for the request write without delaying the caller``
                testCaseTask
                    "a closed MCP mount reconnects with a fresh handshake"
                    ``a closed MCP mount reconnects with a fresh handshake``
                testCaseTask "MCP discovery publishes only server tools" ``MCP discovery publishes only server tools``
                testCaseTask
                    "mounted MCP tools use the common capability adapter"
                    ``mounted MCP tools use the common capability adapter`` ]
          testList
              "integration"
              [ testCaseTask
                    "MCP closes oversized stdio without waiting for a newline"
                    ``MCP closes oversized stdio without waiting for a newline`` ] ]
