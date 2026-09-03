module Galatea.App.ProviderBoundaryTests

open System
open System.IO
open System.Net
open System.Net.Http
open System.Net.Sockets
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.App
open Galatea.App.ProviderProtocol
open Galatea.Core
open Galatea.Runtime

let private requireOk label =
    function
    | Ok value -> value
    | Error error -> failtestf "%s failed: %A" label error

let private noBlobs: BlobReader = fun _ -> Task.FromResult None

let private complete (pending: Task<'value>) = pending.GetAwaiter().GetResult()

let private freePort () =
    use listener = new TcpListener(IPAddress.Loopback, 0)
    listener.Start()
    let port = (listener.LocalEndpoint :?> IPEndPoint).Port
    listener.Stop()
    port

let private document value =
    JsonSerializer.Serialize value |> JsonDocument.Parse

let private contentLimits: ContentLimits =
    { maxParts = 8
      maxInlineUtf8Bytes = 16_384L
      maxReferencedBytes = 65_536L
      maxPreviewUtf8Bytes = 1024L }

let private exact value =
    ExactText.tryCreate contentLimits.maxInlineUtf8Bytes value |> requireOk "text"

let private nonBlank value =
    exact value |> NonBlankText.tryCreate |> requireOk "nonblank text"

let private stateContent value =
    AgentContent.tryCreate contentLimits [ ContentPart.Text(exact value) ]
    |> requireOk "state content"

let private providerOutcome status retryAfter (responseBody: string) =
    let prefix = sprintf "http://localhost:%d/" (freePort ())
    use listener = new HttpListener()
    listener.Prefixes.Add prefix
    listener.Start()

    let server =
        task {
            let! context = listener.GetContextAsync()
            context.Response.StatusCode <- status

            retryAfter
            |> Option.iter (fun seconds -> context.Response.Headers["Retry-After"] <- string seconds)

            let bytes = Encoding.UTF8.GetBytes responseBody
            context.Response.ContentLength64 <- bytes.LongLength
            do! context.Response.OutputStream.WriteAsync(bytes, 0, bytes.Length)
            context.Response.Close()
        }

    let client =
        OpenAiChat.create "test" (prefix.TrimEnd '/') "key" 4096 noBlobs None None

    let outcome =
        client.respond
            { system = []
              recent = []
              tools = []
              turn = None }
            CancellationToken.None
        |> complete

    server |> complete
    outcome

let private contextFixture () =
    let eventId = EventId.derive [ "provider-context-event" ] |> requireOk "event id"

    let threadId =
        ThreadId.derive [ "provider-context-thread" ] |> requireOk "thread id"

    let goalId = GoalId.derive [ "provider-context-goal" ] |> requireOk "goal id"

    let memoryId =
        MemoryItemId.derive [ "provider-context-memory" ] |> requireOk "memory id"

    let evidence =
        Evidence.tryCreate 1 [ EvidenceRef.Event eventId ] |> requireOk "evidence"

    let goal = Goal.create goalId (stateContent "goal") GoalStatus.Active

    let memory =
        Memory.create
            memoryId
            (MemoryBody.create
                (stateContent "memory")
                evidence
                (MemoryKind.Inference
                    { confidence = Confidence.tryCreate 0.5M |> requireOk "confidence"
                      uncertainty = nonBlank "uncertain" }))
            MemoryPin.Pinned

    let views =
        CurrentViews.tryCreate
            { maxGoals = 1; maxMemoryItems = 1 }
            (Profile.create (stateContent "profile"))
            [ goal ]
            [ memory ]
        |> requireOk "views"

    let thread =
        ThreadContext.tryCreate threadId 0L (nonBlank "/tmp") |> requireOk "thread"

    let source = EventSource.tryCreate "test" "input" None |> requireOk "source"

    let event =
        AgentEvent.tryAdmit contentLimits eventId threadId source EventKind.Input [ ContentPart.Text(exact "ask") ]
        |> requireOk "event"

    let capabilities =
        DecisionPermissions.tryCreate
            2
            [ DecisionPermission.Change StateChangeKind.Profile
              DecisionPermission.Call Capability.Reply ]
        |> requireOk "capabilities"

    let history =
        HistoryCandidate.create
            (EventId.derive [ "provider-context-history" ]
             |> requireOk "history event id"
             |> HistoryId.ofEvent)
            (HistoryPosition.tryCreate 42L |> requireOk "history position")
            (Instant 10L)
            (HistorySource.Event source)
            (HistoryCandidateKind.Event EventKind.Input)
            (HistoryDetail.Available(stateContent "history"))

    let context =
        Context.build
            1_000_000L
            (stateContent "instruction")
            (stateContent "decision")
            thread
            views
            event
            capabilities
            [ history ]
            0L
        |> requireOk "context"

    context, eventId

let private bridgedOutcome now providerOutcome =
    let client: ModelClient =
        { adapter = "outcome"
          respond = fun _ _ -> Task.FromResult providerOutcome }

    let model =
        ProviderBridge.tryCreate (fun () -> now) contentLimits { maxActions = 8 } 1_000_000L [] client
        |> requireOk "provider bridge"

    let context, _ = contextFixture ()

    model.decide (Galatea.TestSupport.attemptContext "model-outcome") context CancellationToken.None
    |> complete

let ``provider inputs preserve roles and source attribution`` () =
    let messages =
        [ { role = User(Principal.create "alice")
            content = [ Text "hello" ] }
          { role = Agent
            content = [ Text "reply" ] } ]

    use chat = OpenAiChat.openAiMessages noBlobs messages |> complete |> document
    let chatMessages = chat.RootElement
    Expect.equal (chatMessages[0].GetProperty("role").GetString()) "user" "Chat keeps the user role"
    Expect.equal (chatMessages[0].GetProperty("content").GetString()) "alice: hello" "Chat carries attribution"
    Expect.equal (chatMessages[1].GetProperty("role").GetString()) "assistant" "Chat keeps the agent role"
    Expect.equal (chatMessages[1].GetProperty("content").GetString()) "reply" "Chat keeps agent content"

    use anthropic = Anthropic.anthropicMessages noBlobs messages |> complete |> document
    let anthropicMessages = anthropic.RootElement
    Expect.equal (anthropicMessages[0].GetProperty("role").GetString()) "user" "Anthropic keeps the user role"

    let anthropicUserContent = anthropicMessages[0].GetProperty("content")

    Expect.equal
        (anthropicUserContent[0].GetProperty("text").GetString())
        "alice: hello"
        "Anthropic carries attribution"

    Expect.equal (anthropicMessages[1].GetProperty("role").GetString()) "assistant" "Anthropic keeps the agent role"

    use responses =
        OpenAiResponsesCodec.responsesInput noBlobs messages |> complete |> document

    let responseMessages = responses.RootElement
    Expect.equal (responseMessages[0].GetProperty("type").GetString()) "message" "Responses emits a message"
    Expect.equal (responseMessages[0].GetProperty("role").GetString()) "user" "Responses keeps the user role"

    let responseUserContent = responseMessages[0].GetProperty("content")

    Expect.equal (responseUserContent[0].GetProperty("text").GetString()) "alice: hello" "Responses carries attribution"

    Expect.equal (responseMessages[1].GetProperty("role").GetString()) "assistant" "Responses keeps the agent role"

    Expect.equal (responseMessages[1].GetProperty("content").GetString()) "reply" "Responses keeps agent content"

let ``provider inputs reject assistant images`` () =
    let image =
        { hash = "digest"
          mediaType = "image/png"
          byteLength = 1L }

    let messages =
        [ { role = Agent
            content = [ Image image ] } ]

    Expect.throws
        (fun () -> OpenAiChat.openAiMessages noBlobs messages |> complete |> ignore)
        "Chat rejects assistant images"

    Expect.throws
        (fun () -> Anthropic.anthropicMessages noBlobs messages |> complete |> ignore)
        "Anthropic rejects assistant images"

    Expect.throws
        (fun () -> OpenAiResponsesCodec.responsesInput noBlobs messages |> complete |> ignore)
        "Responses rejects assistant images"

let ``provider HTTP status keeps conclusive retry semantics`` () =
    match providerOutcome 401 None "" with
    | ModelCallOutcome.Refused detail -> Expect.stringContains detail "401" "authorization refusal is conclusive"
    | outcome -> failtestf "expected a refused provider call, got %A" outcome

    match providerOutcome 429 (Some 2) "" with
    | ModelCallOutcome.RetryAfter(delay, detail) ->
        Expect.equal delay (TimeSpan.FromSeconds 2.0) "Retry-After controls the next attempt"
        Expect.stringContains detail "429" "rate limiting remains explicit"
    | outcome -> failtestf "expected a retryable provider call, got %A" outcome

    match providerOutcome 429 (Some 2) (String.replicate 5000 "x") with
    | ModelCallOutcome.RetryAfter _ -> ()
    | outcome -> failtestf "an oversized diagnostic body changed retry semantics: %A" outcome

    match providerOutcome 200 None "" with
    | ModelCallOutcome.Failed detail ->
        Expect.stringContains detail "stream ended" "a malformed success is a conclusive provider failure"
    | outcome -> failtestf "expected a failed malformed response, got %A" outcome

let ``provider bridge preserves provider outcomes`` () =
    match bridgedOutcome 1_000L (ModelCallOutcome.Refused "request rejected") with
    | CallOutcome.Refused _ -> ()
    | outcome -> failtestf "expected a refused model call, got %A" outcome

    match bridgedOutcome 1_000L (ModelCallOutcome.RetryAfter(TimeSpan.FromSeconds 2.0, "rate limited")) with
    | CallOutcome.RetryAt(Instant readyAt, _) ->
        Expect.equal readyAt 3_000L "the bridge converts the relative provider delay once"
    | outcome -> failtestf "expected a scheduled retry, got %A" outcome

    match bridgedOutcome 1_000L (ModelCallOutcome.Indeterminate "connection closed") with
    | CallOutcome.Indeterminate _ -> ()
    | outcome -> failtestf "expected an indeterminate model call, got %A" outcome

let ``provider transport failures are data but caller cancellation propagates`` () =
    let invalidResponse =
        ProviderHttp.captureOutcome CancellationToken.None (fun () ->
            Task.FromException<ProviderProtocol.ModelResponse>(InvalidDataException "malformed response"))
        |> complete

    match invalidResponse with
    | ModelCallOutcome.Failed detail ->
        Expect.stringContains detail "malformed response" "invalid response data is conclusive"
    | outcome -> failtestf "expected a failed provider call, got %A" outcome

    let transportFailure =
        ProviderHttp.captureOutcome CancellationToken.None (fun () ->
            Task.FromException<ProviderProtocol.ModelResponse>(HttpRequestException "connection closed"))
        |> complete

    match transportFailure with
    | ModelCallOutcome.Indeterminate detail ->
        Expect.stringContains detail "connection closed" "transport uncertainty remains explicit"
    | outcome -> failtestf "expected an indeterminate provider call, got %A" outcome

    use cancellation = new CancellationTokenSource()
    cancellation.Cancel()

    Expect.throwsT<OperationCanceledException>
        (fun () ->
            ProviderHttp.captureOutcome cancellation.Token (fun () ->
                Task.FromCanceled<ProviderProtocol.ModelResponse>(cancellation.Token))
            |> complete
            |> ignore)
        "caller cancellation is not converted into a provider outcome"

let ``provider classification does not hide programming errors`` () =
    let malformedResponse =
        ProviderHttp.captureOutcome CancellationToken.None (fun () ->
            Task.FromException<ProviderProtocol.ModelResponse>(ProviderFailure.InvalidResponse "malformed response"))
        |> complete

    match malformedResponse with
    | ModelCallOutcome.Failed detail ->
        Expect.equal detail "malformed response" "deliberate protocol rejection remains a failed response"
    | outcome -> failtestf "expected a failed provider response, got %A" outcome

    Expect.throwsT<InvalidOperationException>
        (fun () ->
            ProviderHttp.captureOutcome CancellationToken.None (fun () ->
                Task.FromException<ProviderProtocol.ModelResponse>(InvalidOperationException "programmer defect"))
            |> complete
            |> ignore)
        "unexpected invalid operations must escape the provider boundary"

    Expect.throwsT<ArgumentException>
        (fun () ->
            ProviderHttp.captureOutcome CancellationToken.None (fun () ->
                Task.FromException<ProviderProtocol.ModelResponse>(ArgumentException "programmer defect"))
            |> complete
            |> ignore)
        "unexpected argument errors must escape the provider boundary"

let ``provider context includes typed evidence and memory metadata`` () =
    let context, eventId = contextFixture ()

    let mutable captured = None

    let client: ModelClient =
        { adapter = "capture"
          respond =
            fun frame _ ->
                captured <- Some frame
                Task.FromResult(ModelCallOutcome.Returned(ModelResponse.ofParts [] None)) }

    let model =
        ProviderBridge.tryCreate (fun () -> 0L) contentLimits { maxActions = 8 } 1_000_000L [] client
        |> requireOk "provider bridge"

    model.decide (Galatea.TestSupport.attemptContext "model-operation") context CancellationToken.None
    |> complete
    |> ignore

    let frame =
        captured
        |> Option.defaultWith (fun () -> failtest "provider frame was not captured")

    let recent = frame.recent |> List.collect _.content |> ProviderFormat.renderParts
    let evidenceText = "event:" + EventId.toText eventId

    Expect.stringContains recent "[goal id=" "the active goal reaches the provider"
    Expect.stringContains recent ("evidence=\"" + evidenceText + "\"") "memory evidence reaches the provider"
    Expect.stringContains recent "position=42" "the global history position reaches the provider"

    Expect.stringContains
        recent
        "kind=\"inference;confidence=0.5;uncertainty=uncertain\""
        "memory metadata has a stable wire representation"

let tests =
    testList
        "Galatea.App.ProviderBoundaryTests"
        [ testList
              "unit"
              [ testCase
                    "provider inputs preserve roles and source attribution"
                    ``provider inputs preserve roles and source attribution``
                testCase "provider inputs reject assistant images" ``provider inputs reject assistant images``
                testCase "provider bridge preserves provider outcomes" ``provider bridge preserves provider outcomes``
                testCase
                    "provider transport failures are data but caller cancellation propagates"
                    ``provider transport failures are data but caller cancellation propagates``
                testCase
                    "provider classification does not hide programming errors"
                    ``provider classification does not hide programming errors``
                testCase
                    "provider context includes typed evidence and memory metadata"
                    ``provider context includes typed evidence and memory metadata`` ]
          testList
              "integration"
              [ testCase
                    "provider HTTP status keeps conclusive retry semantics"
                    ``provider HTTP status keeps conclusive retry semantics`` ] ]
