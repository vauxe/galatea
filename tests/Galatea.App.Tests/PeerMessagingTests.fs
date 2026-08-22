module Galatea.App.PeerMessagingTests

open System
open System.IO
open System.Text.Json
open System.Threading
open Expecto
open Galatea.App
open Galatea.Core
open Galatea.Runtime

let private requireOk label =
    function
    | Ok value -> value
    | Error error -> failtestf "%s failed: %A" label error

let private resultJson =
    function
    | CallOutcome.Returned(Some content) ->
        match AgentContent.content content with
        | [ ContentPart.Text text ] ->
            use document = JsonDocument.Parse(ExactText.value text)
            document.RootElement.Clone()
        | value -> failtestf "unexpected message result: %A" value
    | result -> failtestf "message did not return: %A" result

let ``peer delivery is atomic and deduplicated while the receiver is open`` () =
    let root =
        Path.Combine(Path.GetTempPath(), "galatea-peer-test-" + Guid.NewGuid().ToString("N"))

    let senderDirectory = Path.Combine(root, "sender")
    let receiverDirectory = Path.Combine(root, "receiver")
    Directory.CreateDirectory senderDirectory |> ignore
    Directory.CreateDirectory receiverDirectory |> ignore

    File.WriteAllText(
        Path.Combine(receiverDirectory, "config.json"),
        "{\"model\":{\"kind\":\"stub\"},\"limits\":{\"max_pending_events\":1}}"
    )

    let resolved = LimitWiring.resolveLimits HostConfig.defaults |> requireOk "limits"

    let exact maximum value =
        ExactText.tryCreate maximum value |> requireOk "exact text"

    let working directory =
        exact 16_384L directory
        |> NonBlankText.tryCreate
        |> requireOk "working directory"

    let content value =
        AgentContent.tryCreate resolved.content [ ContentPart.Text(exact resolved.content.maxInlineUtf8Bytes value) ]
        |> requireOk "content"

    try
        use sender =
            AgentSession.create
                (Path.Combine(senderDirectory, "store"))
                (exact resolved.content.maxInlineUtf8Bytes "sender")
                (working senderDirectory)
                (Instant 1L)
                resolved.content
            |> requireOk "sender"

        use receiver =
            AgentSession.create
                (Path.Combine(receiverDirectory, "store"))
                (exact resolved.content.maxInlineUtf8Bytes "receiver")
                (working receiverDirectory)
                (Instant 1L)
                resolved.content
            |> requireOk "receiver"

        let senderState =
            AgentSession.read resolved.currentViews sender |> requireOk "sender state"

        let registration =
            PeerMessaging.create
                resolved.content
                (fun () -> 20L)
                (AgentState.agent senderState)
                [ { name = "reviewer"
                    agentDirectory = receiverDirectory } ]
            |> requireOk "message registration"

        let registry =
            ToolRegistry.tryCreate 1 4096L 16_384L [ registration ] |> requireOk "registry"

        let contract =
            registry
            |> ToolRegistry.publications
            |> List.exactlyOne
            |> ToolPublication.contract

        let call message =
            CapabilityCall.Tool(
                ToolRequest.create
                    contract
                    (content ("{\"peer\":\"reviewer\",\"message\":" + JsonSerializer.Serialize message + "}"))
            )

        let operation =
            OperationId.derive [ "peer-test-operation" ]
            |> requireOk "operation id"
            |> OperationId.toText

        let first =
            registration.handler.execute
                (Galatea.TestSupport.attemptContext operation)
                (call "review this")
                CancellationToken.None
            |> _.GetAwaiter().GetResult()
            |> resultJson

        File.WriteAllText(
            Path.Combine(receiverDirectory, "config.json"),
            "{\n  \"limits\": { \"max_pending_events\": 1 },\n  \"model\": { \"kind\": \"stub\" }\n}"
        )

        let second =
            registration.handler.execute
                (Galatea.TestSupport.attemptContext operation)
                (call "review this")
                CancellationToken.None
            |> _.GetAwaiter().GetResult()
            |> resultJson

        Expect.equal (first.GetProperty("status").GetString()) "delivered" "the first call creates one event"

        Expect.equal
            (second.GetProperty("status").GetString())
            "existing"
            "irrelevant configuration representation does not change peer authority"

        Expect.equal
            (second.GetProperty("event").GetString())
            (first.GetProperty("event").GetString())
            "identity is stable"

        let receiverStatus = AgentInspection.read 8 receiver |> requireOk "receiver status"

        Expect.equal
            receiverStatus.eventCounts[EventProgress.Pending]
            1L
            "delivery works while the receiver owns its store"

        match
            registration.handler.execute
                (Galatea.TestSupport.attemptContext operation)
                (call "different content")
                CancellationToken.None
            |> _.GetAwaiter().GetResult()
        with
        | CallOutcome.Refused _ -> ()
        | result -> failtestf "identity reuse with changed content was not refused: %A" result

        let anotherOperation =
            OperationId.derive [ "peer-test-overflow" ]
            |> requireOk "overflow operation id"
            |> OperationId.toText

        match
            registration.handler.execute
                (Galatea.TestSupport.attemptContext anotherOperation)
                (call "another message")
                CancellationToken.None
            |> _.GetAwaiter().GetResult()
        with
        | CallOutcome.Refused _ -> ()
        | result -> failtestf "receiver event capacity was not enforced: %A" result

        let unchanged = AgentInspection.read 8 receiver |> requireOk "unchanged receiver"
        Expect.equal unchanged.eventCounts[EventProgress.Pending] 1L "refused deliveries do not change the receiver"
    finally
        if Directory.Exists root then
            Directory.Delete(root, true)

let tests =
    testList
        "Galatea.App.PeerMessagingTests"
        [ testList
              "integration"
              [ testCase
                    "peer delivery is atomic and deduplicated while the receiver is open"
                    ``peer delivery is atomic and deduplicated while the receiver is open`` ] ]
