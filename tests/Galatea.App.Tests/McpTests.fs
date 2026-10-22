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
        McpTools.mountClient limits store ToolAdapter.writable options client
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

        let owner =
            { principal = "owner"
              channel = "test"
              origin = InputOrigin.Principal }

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
                  source = owner
                  binding = binding
                  content = body "start" }
            )
            |> requireOk "admit"

        let context =
            { session = receipt.session
              binding = binding
              callId = CallId.derive [ "mcp" ] |> requireOk "call"
              attemptId = AttemptId.derive [ "mcp" ] |> requireOk "attempt"
              kind = AttemptKind.Execute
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
            | Some epoch ->
                store.RecordPresentation(limits, parent, epoch, None)
                |> requireOk "presentation"
            | None -> ()

            let current = store.Session parent |> requireOk "parent" |> Option.get

            let history, envelopes =
                store.Conversation(parent, limits) |> requireOk "conversation"

            let inputs = store.PendingInputs parent |> requireOk "inputs"
            let declaration = BuiltinTools.declaration "delegate" "Delegate" "{}"

            let _, attempt =
                store.ClaimTurn(
                    { session = parent
                      purpose = ModelPurpose.Respond
                      binding = current.binding
                      prefix = body "instructions"
                      prefixDigest = "prefix"
                      tools = [ declaration ]
                      conversation = Transcript.appendInputs history inputs
                      envelopes = envelopes
                      inputs = inputs |> List.map _.id },
                    "model",
                    Instant 1L
                )
                |> requireOk "turn"

            let _, calls, _ =
                store.CommitTurn(
                    limits,
                    attempt.id,
                    { items =
                        [ ModelItem.ToolCall
                              { name = "delegate"
                                providerCallId = "child"
                                arguments = exact "{}" } ]
                      envelope = None
                      visibleReasoning = None
                      stopReason = StopReason.ToolUse
                      usage = ModelUsage.unknown },
                    (fun _ _ -> Ok("delegate", ReplayPolicy.Repeatable, None)),
                    Instant 2L
                )
                |> requireOk "commit"

            let call = List.exactlyOne calls
            store.ClaimCall(limits, call.id, Instant 3L) |> requireOk "claim" |> ignore

            store.StartChild(
                limits,
                call.id,
                { objective = exact "child"
                  inputs = body "context"
                  binding = childBinding
                  requiredChecks = Set.empty
                  goal = false
                  deadline = None }
            )
            |> requireOk "child"

        let child = createChild root.id binding
        let childSession = store.Session child |> requireOk "child session" |> Option.get

        Expect.isFalse
            (ToolAdapter.available childSession handler)
            "even identical child scopes cannot inherit an independent service"

        Expect.isEmpty
            (ToolAdapter.offered ToolPublicationPolicy.empty false None childSession [ handler ])
            "child publication omits MCP"

        let nestedBinding =
            { binding with
                workingDirectory = Path.Combine(path, "copy")
                readScope = [ Path.Combine(path, "copy") ]
                writeScope = [] }

        let nested = createChild child nestedBinding

        for session in [ child; nested ] do
            let current = store.Session session |> requireOk "descendant" |> Option.get

            let result =
                handler.execute
                    { context with
                        session = session
                        binding = current.binding }
                    { name = handler.declaration.name
                      arguments = exact "{}" }
                    Threading.CancellationToken.None
                |> _.GetAwaiter().GetResult()

            match result with
            | CallOutcome.Refused _ -> ()
            | other -> failtestf "A descendant reached MCP: %A" other

        Expect.equal toolCalls 1 "direct execution cannot bypass child availability"

        let writingMount =
            McpTools.mountClient limits store ToolAdapter.writable { options with writes = true } client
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

        match
            writer.execute
                context
                { name = writer.declaration.name
                  arguments = exact "{}" }
                Threading.CancellationToken.None
            |> _.GetAwaiter().GetResult()
        with
        | CallOutcome.Refused _ -> ()
        | other -> failtestf "Current write revocation was ignored: %A" other

        Expect.equal toolCalls 1 "write revocation is checked before contacting the service"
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

        let revoked =
            handler.execute
                context
                { name = handler.declaration.name
                  arguments = exact "{}" }
                Threading.CancellationToken.None
            |> _.GetAwaiter().GetResult()

        match revoked with
        | CallOutcome.Refused _ -> ()
        | other -> failtestf "A revoked service grant executed: %A" other

        Expect.equal toolCalls 1 "execution rechecks the current root grant"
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
