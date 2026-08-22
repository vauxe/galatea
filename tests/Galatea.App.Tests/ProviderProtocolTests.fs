module Galatea.App.ProviderProtocolTests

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

let ``provider inputs preserve roles and source attribution`` () =
    let messages =
        [ { role = User(Principal "alice")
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

let ``provider context includes typed evidence and memory metadata`` () =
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

    let mutable captured = None

    let client: ModelClient =
        { adapter = "capture"
          respond =
            fun frame _ ->
                captured <- Some frame
                Task.FromResult(ModelResponse.ofParts [] None) }

    let model =
        ProviderBridge.tryCreate contentLimits { maxActions = 8 } 1_000_000L [] client
        |> requireOk "provider bridge"

    model.decide (Galatea.TestSupport.attemptContext "model-operation") context CancellationToken.None
    |> complete
    |> ignore

    let frame =
        captured
        |> Option.defaultWith (fun () -> failtest "provider frame was not captured")

    let recent = frame.recent |> List.collect _.content |> Format.partsText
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
        "Galatea.App.ProviderProtocolTests"
        [ testList
              "unit"
              [ testCase
                    "provider inputs preserve roles and source attribution"
                    ``provider inputs preserve roles and source attribution``
                testCase "provider inputs reject assistant images" ``provider inputs reject assistant images``
                testCase
                    "provider context includes typed evidence and memory metadata"
                    ``provider context includes typed evidence and memory metadata`` ] ]
