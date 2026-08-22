module Galatea.App.StateToolsTests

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

let private resultText =
    function
    | CallOutcome.Returned(Some content) ->
        match AgentContent.content content with
        | [ ContentPart.Text text ] -> ExactText.value text
        | value -> failtestf "unexpected state-tool content: %A" value
    | result -> failtestf "unexpected state-tool result: %A" result

let ``status exposes bounded current state and durable work`` () =
    let root =
        Path.Combine(Path.GetTempPath(), "galatea-status-test-" + Guid.NewGuid().ToString("N"))

    let resolved = LimitWiring.resolveLimits HostConfig.defaults |> requireOk "limits"

    let exact maximum value =
        ExactText.tryCreate maximum value |> requireOk "exact text"

    let working =
        exact 16_384L root |> NonBlankText.tryCreate |> requireOk "working directory"

    try
        Directory.CreateDirectory root |> ignore

        use store =
            AgentSession.create
                (Path.Combine(root, "store"))
                (exact resolved.content.maxInlineUtf8Bytes "agent profile")
                working
                (Instant 1L)
                resolved.content
            |> requireOk "store"

        let registration =
            StateTools.createStatus resolved.content resolved.currentViews resolved.work 16 [ "status"; "open" ] store
            |> requireOk "status registration"

        let registry =
            ToolRegistry.tryCreate 1 4096L 16_384L [ registration ] |> requireOk "registry"

        let contract =
            registry
            |> ToolRegistry.publications
            |> List.exactlyOne
            |> ToolPublication.contract

        let input =
            AgentContent.tryCreate resolved.content [ ContentPart.Text(exact resolved.content.maxInlineUtf8Bytes "{}") ]
            |> requireOk "input"

        let request = ToolRequest.create contract input

        let result =
            registration.handler.execute
                (Galatea.TestSupport.attemptContext "status-operation")
                (CapabilityCall.Tool request)
                CancellationToken.None
            |> _.GetAwaiter().GetResult()
            |> resultText

        use document = JsonDocument.Parse result
        let root = document.RootElement
        Expect.equal (root.GetProperty("status").GetString()) "ok" "the snapshot is explicit"
        Expect.equal (root.GetProperty("state").GetProperty("revision").GetInt64()) 0L "revision is durable"
        Expect.equal (root.GetProperty("threads").GetProperty("total").GetInt32()) 1 "threads are counted"

        Expect.equal
            (root.GetProperty("store").GetProperty("events").GetProperty("pending").GetInt64())
            0L
            "empty durable queues remain visible"

        Expect.equal
            (root.GetProperty("work_capacity").GetProperty("active_operations").GetProperty("maximum").GetInt32())
            HostConfig.defaults.maximumActiveOperations
            "the operative queue ceiling is visible"

        Expect.sequenceEqual
            (root.GetProperty("offered_tools").EnumerateArray() |> Seq.map _.GetString())
            [ "open"; "status" ]
            "the active tool surface is reported in stable order"
    finally
        if Directory.Exists root then
            Directory.Delete(root, true)

let ``recall searches settled history through the committed caller thread`` () =
    let root =
        Path.Combine(Path.GetTempPath(), "galatea-recall-tool-test-" + Guid.NewGuid().ToString("N"))

    let resolved = LimitWiring.resolveLimits HostConfig.defaults |> requireOk "limits"

    let exact maximum value =
        ExactText.tryCreate maximum value |> requireOk "exact text"

    let content value =
        AgentContent.tryCreate resolved.content [ ContentPart.Text(exact resolved.content.maxInlineUtf8Bytes value) ]
        |> requireOk "content"

    try
        Directory.CreateDirectory root |> ignore

        use store =
            AgentSession.create
                (Path.Combine(root, "store"))
                (exact resolved.content.maxInlineUtf8Bytes "profile")
                (exact 16_384L root |> NonBlankText.tryCreate |> requireOk "working directory")
                (Instant 1L)
                resolved.content
            |> requireOk "store"

        let registration =
            RecallTool.create
                resolved.content
                resolved.currentViews
                { maximumPageSize = 32
                  maximumScannedItems = 4096 }
                store
            |> requireOk "recall registration"

        let registry =
            ToolRegistry.tryCreate 1 4096L 16_384L [ registration ] |> requireOk "registry"

        let contract =
            registry
            |> ToolRegistry.publications
            |> List.exactlyOne
            |> ToolPublication.contract

        let state = AgentSession.read resolved.currentViews store |> requireOk "state"

        let thread = AgentState.defaultThread state

        let eventId =
            EventId.derive [ "recall-tool"; Guid.NewGuid().ToString("N") ]
            |> requireOk "event"

        let source = EventSource.tryCreate "test" "input" None |> requireOk "source"
        let mutable now = 10L

        let clock () =
            now <- now + 1L
            now

        AgentInbox.admit
            resolved.content
            resolved.work
            store
            eventId
            thread
            source
            EventKind.Input
            (content "first retained fact" |> AgentContent.content)
            (clock ())
        |> requireOk "input"
        |> ignore

        let capabilities =
            DecisionPermissions.tryCreate 1 [ DecisionPermission.Call(Capability.Tool contract) ]
            |> requireOk "capabilities"

        let contextSettings: AgentContextSettings =
            { contentLimits = resolved.content
              maximumUtf8Bytes = resolved.maximumContextUtf8Bytes
              maximumHistoryFacts = resolved.maximumHistoryFacts
              decisionLimits = resolved.decision
              instruction = content "decide"
              decisionFormat = content "decision"
              permissions = capabilities
              capabilityFingerprints = ToolRegistry.capabilityFingerprints registry }

        let mutable modelCalls = 0

        let model: ModelAdapter =
            { adapter = "test-model"
              decide =
                fun _ _ _ ->
                    modelCalls <- modelCalls + 1

                    let calls =
                        if modelCalls = 1 then
                            [ CapabilityCall.Tool(
                                  ToolRequest.create
                                      contract
                                      (content
                                          "{\"scope\":\"history\",\"text\":\"first retained fact\",\"page_size\":8}")
                              ) ]
                        else
                            []

                    Decision.tryCreate resolved.decision [] calls None
                    |> requireOk "decision"
                    |> fun decision ->
                        CallOutcome.Returned
                            { decision = decision
                              evidence = content "test evidence" }
                    |> System.Threading.Tasks.Task.FromResult }

        let settings: AgentLoopSettings =
            { contentLimits = resolved.content
              viewLimits = resolved.currentViews
              workLimits = resolved.work
              decisionBlocker = None
              modelAttemptTimeout = TimeSpan.FromMinutes 1.0
              operationAttemptTimeout = TimeSpan.FromMinutes 1.0
              clock = clock
              buildContext =
                fun current event -> AgentContext.build contextSettings store current event |> Result.mapError string
              model = model
              resolveCapability =
                function
                | CapabilityCall.Tool request -> ToolRegistry.resolve (ToolRequest.contract request) registry
                | _ -> None }

        for label in [ "model"; "recall"; "result" ] do
            AgentLoop.advance settings store CancellationToken.None
            |> _.GetAwaiter().GetResult()
            |> requireOk label
            |> ignore

        let history =
            AgentHistory.read resolved.content 32 (AgentState.agent state) thread store
            |> requireOk "history"

        let recallResult =
            history.items
            |> List.choose (fun candidate ->
                match
                    HistoryCandidate.kind candidate,
                    HistoryCandidate.detail candidate,
                    HistoryCandidate.source candidate
                with
                | HistoryCandidateKind.Result, HistoryDetail.Available value, HistorySource.Operation operationId when
                    AgentStore.readOperation store (OperationId.toText operationId)
                    |> requireOk "result operation"
                    |> _.kind
                    <> OperationKind.Model
                    ->
                    Some value
                | _ -> None)
            |> List.last
            |> AgentContent.content
            |> List.exactlyOne

        match recallResult with
        | ContentPart.Text text ->
            use document = JsonDocument.Parse(ExactText.value text)
            let items = document.RootElement.GetProperty("items")
            Expect.isGreaterThan (items.GetArrayLength()) 0 "recall returns a matching item"
            Expect.equal (items[0].GetProperty("scope").GetString()) "history" "the scope is explicit"
        | value -> failtestf "unexpected recall result: %A" value
    finally
        if Directory.Exists root then
            Directory.Delete(root, true)

let tests =
    testList
        "Galatea.App.StateToolsTests"
        [ testList
              "integration"
              [ testCase
                    "status exposes bounded current state and durable work"
                    ``status exposes bounded current state and durable work``
                testCase
                    "recall searches settled history through the committed caller thread"
                    ``recall searches settled history through the committed caller thread`` ] ]
