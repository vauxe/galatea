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

let ``MCP pagination rejects a repeated cursor`` () =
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

    let failure =
        try
            McpDiscovery.listAll client "tools/list" "tools" CancellationToken.None
            |> fun pending -> pending.GetAwaiter().GetResult()
            |> ignore

            failtest "repeated MCP pagination unexpectedly completed"
        with failure ->
            failure.GetBaseException()

    Expect.stringContains failure.Message "repeated cursor" "the cycle is explicit"
    Expect.equal calls 2 "the first repeated cursor stops discovery"

let ``an MCP deadline ends one call and keeps the connection`` () =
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

    // The first request deliberately expires; the healthy second response needs normal CI scheduling time.
    let client = McpJsonRpcClient.connect (TimeSpan.FromSeconds 1.0) transport

    use _cleanup =
        { new IDisposable with
            member _.Dispose() = client.dispose () }

    let failure =
        try
            client.call "tools/list" (dict []) Threading.CancellationToken.None
            |> fun pending -> pending.GetAwaiter().GetResult()
            |> ignore

            failtest "an unanswered call unexpectedly completed"
        with failure ->
            failure.GetBaseException()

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

    let result =
        client.call "tools/list" (dict []) Threading.CancellationToken.None
        |> _.GetAwaiter().GetResult()

    Expect.equal (result.GetProperty("tools").GetArrayLength()) 0 "a later call still receives its response"

let ``a failed transport cleanup does not replace the reason calls failed`` () =
    let received =
        TaskCompletionSource<string option>(TaskCreationOptions.RunContinuationsAsynchronously)

    let transport: McpTransport =
        { send = fun _ -> Task.FromResult()
          receive = fun () -> received.Task
          dispose = fun () -> raise (TimeoutException "process did not stop") }

    let client = McpJsonRpcClient.connect (TimeSpan.FromSeconds 5.0) transport
    let pending = client.call "tools/list" (dict []) Threading.CancellationToken.None
    received.TrySetException(IOException "server pipe closed") |> ignore

    let failure =
        try
            pending.GetAwaiter().GetResult() |> ignore
            failtest "the call unexpectedly completed"
        with failure ->
            failure

    Expect.isTrue (failure :? IOException) "the caller receives the transport failure itself"
    Expect.isTrue (client.isClosed ()) "the client is closed despite the cleanup failure"

    Expect.throwsT<TimeoutException>
        client.dispose
        "explicit disposal reports cleanup failure without rewriting the call result"

// Public so System.Text.Json invokes the property while serializing the request.
type SerializedParameters(read: unit -> string) =
    member _.value = read ()

let ``cancellation during serialization sends neither a request nor a cancellation`` () =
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

        Expect.isTrue (entered.Wait(TimeSpan.FromSeconds 5.)) "serialization reached its synchronization point"
        cancellation.Cancel()
        release.Set()

        Expect.throwsT<OperationCanceledException>
            (fun () -> call.WaitAsync(TimeSpan.FromSeconds 5.).GetAwaiter().GetResult() |> ignore)
            "cancellation is checked before dispatch"

        Expect.isEmpty (sent.ToArray()) "no request identity reached the server"

        client.call "tools/list" (dict []) CancellationToken.None
        |> _.WaitAsync(TimeSpan.FromSeconds 5.).GetAwaiter().GetResult()
        |> ignore

        Expect.equal sent.Count 1 "a later call still receives its response"
        Expect.isFalse (client.isClosed ()) "pre-dispatch cancellation preserves the connection"
    finally
        release.Set()
        client.dispose ()

let ``cancellation waits for the request write without delaying the caller`` () =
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

            Expect.throwsT<OperationCanceledException>
                (fun () -> call.WaitAsync(TimeSpan.FromSeconds 5.).GetAwaiter().GetResult() |> ignore)
                "the caller stops waiting while the physical write remains pending"

            Expect.isEmpty (sent.ToArray()) "no cancellation can overtake the pending write"
            Expect.isFalse (client.isClosed ()) "cancellation alone keeps the connection"

            if failWrite then
                release.TrySetException(IOException "write failed") |> ignore
            else
                release.TrySetResult() |> ignore

            settled.Task.WaitAsync(TimeSpan.FromSeconds 5.).GetAwaiter().GetResult()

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

let ``a closed MCP mount reconnects with a fresh handshake`` () =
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
          writes = false
          required = false
          discoveryTimeout = TimeSpan.FromSeconds 2.0
          callTimeout = TimeSpan.FromSeconds 2.0
          transport = McpMountTransport.Http(4096, "https://example.test/mcp") }

    let mounted =
        McpTools.mountClient limits store ToolAdapter.writable options connect CancellationToken.None
        |> _.GetAwaiter().GetResult()

    let handler = mounted.registrations |> List.exactlyOne

    let context =
        { session = SessionId.derive [ "mcp" ] |> requireOk "session"
          binding =
            { model = "test"
              dialect = "test"
              reasoningEffort = None
              workingDirectory = path
              tools = set [ handler.declaration.name ]
              readScope = []
              writeScope = [] }
          callId = CallId.derive [ "mcp" ] |> requireOk "call"


          deadline = Instant Int64.MaxValue
          stream = ignore
          observeUsage = ignore }

    let result =
        handler.execute
            context
            { name = handler.declaration.name
              arguments = ExactText.tryCreate 1024L "{}" |> requireOk "arguments" }
            Threading.CancellationToken.None
        |> _.GetAwaiter().GetResult()

    match result with
    | CallOutcome.Returned(ToolOutput.Content(Some content)) ->
        match AgentContent.parts content with
        | [ ContentPart.Text text ] ->
            Expect.equal (ExactText.value text) "reconnected" "the call uses the new connection"
        | other -> failtestf "unexpected MCP content: %A" other
    | other -> failtestf "unexpected MCP call result: %A" other

    Expect.equal
        (List.ofSeq methods)
        [ 1, "initialize"; 1, "tools/list"; 2, "initialize"; 2, "tools/call" ]
        "the replacement connection repeats only the handshake"

    mounted.close ()

let ``MCP discovery publishes only server tools`` () =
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

    let declarations =
        McpDiscovery.discoverClient "remote" (TimeSpan.FromSeconds 2.0) client CancellationToken.None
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
          writes = false
          required = false
          discoveryTimeout = TimeSpan.FromSeconds 2.0
          callTimeout = TimeSpan.FromSeconds 2.0
          transport = McpMountTransport.Http(4096, "https://example.test/mcp") }

    let mounted =
        McpTools.mountClient limits store ToolAdapter.writable options (fun () -> client) CancellationToken.None
        |> _.GetAwaiter().GetResult()

    try
        let handler = mounted.registrations |> List.exactlyOne

        let binding =
            { model = "test"
              dialect = "test"
              reasoningEffort = None
              workingDirectory = path
              tools = set [ handler.declaration.name; "delegate" ]
              readScope = [ path ]
              writeScope = [ path ] }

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

        let result =
            handler.execute
                context
                { name = handler.declaration.name
                  arguments = ExactText.tryCreate 1024L "{}" |> requireOk "arguments" }
                Threading.CancellationToken.None
            |> _.GetAwaiter().GetResult()

        match result with
        | CallOutcome.Returned(ToolOutput.Content(Some value)) ->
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
                    { session = parent
                      purpose = ModelPurpose.Respond
                      binding = current.binding
                      prefix = body "instructions"
                      prefixDigest = "prefix"
                      tools = [ declaration ]
                      conversation = Transcript.appendInputs history inputs
                      envelopes = envelopes
                      inputs = inputs |> List.map _.id },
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
                { definition = { objective = exact "child" }
                  inputs = body "context"
                  binding = childBinding
                  goal = false }
            )
            |> requireOk "child"

        let child = createChild root.id binding
        let childSession = store.Session child |> requireOk "child session" |> Option.get

        Expect.isFalse
            (ToolAdapter.available childSession handler)
            "even identical child scopes cannot inherit an independent service"

        Expect.isEmpty (ToolAdapter.offered false childSession [ handler ]) "child publication omits MCP"

        let nestedBinding =
            { binding with
                workingDirectory = Path.Combine(path, "copy")
                readScope = [ Path.Combine(path, "copy") ]
                writeScope = [] }

        let nested = createChild child nestedBinding

        for session in [ child; nested ] do
            let current = store.Session session |> requireOk "descendant" |> Option.get
            Expect.isFalse (ToolAdapter.available current handler) "descendants cannot use MCP"

        let writingMount =
            McpTools.mountClient
                limits
                store
                ToolAdapter.writable
                { options with writes = true }
                (fun () -> client)
                CancellationToken.None
            |> _.GetAwaiter().GetResult()

        let writer = List.exactlyOne writingMount.registrations
        Expect.isTrue (ToolAdapter.available root writer) "writable roots keep writing services"
        Expect.isFalse (ToolAdapter.available childSession writer) "writing services also remain root-only"

        store.ApplyControl(
            limits,
            root.id,
            "remove-writes",
            owner,
            SessionControl.Bind
                { BindingChange.empty with
                    readScope = Some []
                    writeScope = Some [] },
            Instant 4L
        )
        |> requireOk "revoke writes"
        |> ignore

        let readOnly = store.Session root.id |> requireOk "read-only root" |> Option.get
        Expect.isFalse (ToolAdapter.available readOnly writer) "read-only roots cannot use writing services"
        Expect.isTrue (ToolAdapter.available readOnly handler) "root read services are independent of local file paths"

        writingMount.close ()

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
        Expect.isFalse (ToolAdapter.available revoked handler) "a revoked service grant is unavailable"
    finally
        mounted.close ()
        Expect.isTrue disposed "the mount owns client cleanup"

let private lifecycleOptions =
    { prefix = "remote"
      auth = None
      writes = false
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
          tools = set [ name ]
          readScope = []
          writeScope = [] }
      callId = CallId.derive [ "lifecycle" ] |> requireOk "call"

      deadline = Instant Int64.MaxValue
      stream = ignore
      observeUsage = ignore }

let ``closing a mount owns a replacement handshake and rejects later calls`` () =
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

    let mounted =
        McpTools.mountClient limits store ToolAdapter.writable lifecycleOptions connect CancellationToken.None
        |> _.GetAwaiter().GetResult()

    let handler = List.exactlyOne mounted.registrations
    let context = invocation path handler.declaration.name

    let call =
        { name = handler.declaration.name
          arguments = ExactText.tryCreate 1024L "{}" |> requireOk "arguments" }

    firstDead <- true
    let executing = handler.execute context call CancellationToken.None

    try
        Expect.isTrue (entered.Wait(TimeSpan.FromSeconds 2.)) "replacement initialize entered"
        let closing = Task.Run(fun () -> mounted.close ())
        closing.WaitAsync(TimeSpan.FromSeconds 3.).GetAwaiter().GetResult()

        Expect.throws
            (fun () -> executing.GetAwaiter().GetResult() |> ignore)
            "closure interrupts replacement initialize"

        Expect.throwsT<ObjectDisposedException>
            (fun () ->
                handler.execute context call CancellationToken.None
                |> _.GetAwaiter().GetResult()
                |> ignore)
            "closed mount refuses new work even when the client reports open"

        mounted.close ()
        Expect.equal connections 2 "closure does not create a replacement"
        Expect.equal (Array.toList disposals) [ 1; 1 ] "each owned client is disposed once"
        Expect.equal tools 0 "no tools call escapes the interrupted handshake"
    finally
        waiting.TrySetException(ObjectDisposedException "test end") |> ignore

        try
            mounted.close ()
        with _ ->
            ()

let ``failed old cleanup prevents another MCP process from being started`` () =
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

    let mounted =
        McpTools.mountClient limits store ToolAdapter.writable lifecycleOptions connect CancellationToken.None
        |> _.GetAwaiter().GetResult()

    dead <- true
    let handler = List.exactlyOne mounted.registrations

    let call =
        { name = handler.declaration.name
          arguments = ExactText.tryCreate 1024L "{}" |> requireOk "arguments" }

    Expect.throws
        (fun () ->
            handler.execute (invocation path call.name) call CancellationToken.None
            |> _.GetAwaiter().GetResult()
            |> ignore)
        "reconnect does not hide an unresolved owner"

    Expect.throws mounted.close "host sees the cleanup failure"
    Expect.equal connections 1 "no second process is started"
    Expect.equal disposals 1 "cleanup failure is retained without repeating effects"

let ``cancelled MCP setup closes its client and cannot send late initialization`` () =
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
        McpTools.mountClient limits store ToolAdapter.writable lifecycleOptions (fun () -> client) stop.Token

    stop.Cancel()

    try
        let mutable observed: OperationCanceledException option = None

        try
            mounting.WaitAsync(TimeSpan.FromSeconds 2.).GetAwaiter().GetResult() |> ignore
        with :? OperationCanceledException as failure ->
            observed <- Some failure

        Expect.isSome observed "cancelled setup does not wait for the discovery timeout"
        Expect.equal observed.Value.CancellationToken stop.Token "cancellation keeps its source"
        Expect.equal disposals 1 "the unmounted client is still owned"
    finally
        pending.TrySetResult initialized |> ignore

    Expect.equal notifications 0 "a cancelled handshake cannot send initialized"

let tests =
    testList
        "Galatea.App.McpTests"
        [ testList
              "unit"
              [ testCase
                    "closing a mount owns a replacement handshake and rejects later calls"
                    ``closing a mount owns a replacement handshake and rejects later calls``
                testCase
                    "failed old cleanup prevents another MCP process from being started"
                    ``failed old cleanup prevents another MCP process from being started``
                testCase
                    "cancelled MCP setup closes its client and cannot send late initialization"
                    ``cancelled MCP setup closes its client and cannot send late initialization``
                testCase "MCP pagination rejects a repeated cursor" ``MCP pagination rejects a repeated cursor``
                testCase
                    "an MCP deadline ends one call and keeps the connection"
                    ``an MCP deadline ends one call and keeps the connection``
                testCase
                    "a failed transport cleanup does not replace the reason calls failed"
                    ``a failed transport cleanup does not replace the reason calls failed``
                testCase
                    "cancellation during serialization sends neither a request nor a cancellation"
                    ``cancellation during serialization sends neither a request nor a cancellation``
                testCase
                    "cancellation waits for the request write without delaying the caller"
                    ``cancellation waits for the request write without delaying the caller``
                testCase
                    "a closed MCP mount reconnects with a fresh handshake"
                    ``a closed MCP mount reconnects with a fresh handshake``
                testCase "MCP discovery publishes only server tools" ``MCP discovery publishes only server tools``
                testCase
                    "mounted MCP tools use the common capability adapter"
                    ``mounted MCP tools use the common capability adapter`` ] ]
