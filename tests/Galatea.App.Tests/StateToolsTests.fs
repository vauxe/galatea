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
    | EffectResult.Returned(Some content) ->
        match StateContent.content content with
        | [ AgentContent.Text text ] -> ExactText.value text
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
                HostConfig.defaults.maximumThreads
                (Path.Combine(root, "store"))
                (exact resolved.content.maxInlineUtf8Bytes "agent profile")
                working
                (Instant 1L)
                resolved.content
            |> requireOk "store"

        let registration =
            StateTools.createStatus
                resolved.content
                HostConfig.defaults.maximumThreads
                resolved.currentViews
                resolved.work
                16
                [ "status"; "open" ]
                store
            |> requireOk "status registration"

        let registry =
            ToolRegistry.tryCreate 1 4096L 16_384L [ registration ] |> requireOk "registry"

        let contract =
            registry
            |> ToolRegistry.publications
            |> List.exactlyOne
            |> ToolPublication.contract

        let input =
            StateContent.tryCreate
                resolved.content
                [ AgentContent.Text(exact resolved.content.maxInlineUtf8Bytes "{}") ]
            |> requireOk "input"

        let request = ToolRequest.create contract input

        let result =
            registration.handler.execute "status-operation" (Effect.CallTool request) CancellationToken.None
            |> _.GetAwaiter().GetResult()
            |> resultText

        use document = JsonDocument.Parse result
        let root = document.RootElement
        Expect.equal (root.GetProperty("status").GetString()) "ok" "the snapshot is explicit"
        Expect.equal (root.GetProperty("state").GetProperty("revision").GetInt64()) 0L "revision is durable"
        Expect.equal (root.GetProperty("threads").GetProperty("total").GetInt32()) 1 "threads are counted"

        Expect.equal
            (root.GetProperty("store").GetProperty("events").GetProperty("ready").GetInt64())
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
        StateContent.tryCreate resolved.content [ AgentContent.Text(exact resolved.content.maxInlineUtf8Bytes value) ]
        |> requireOk "content"

    try
        Directory.CreateDirectory root |> ignore

        use store =
            AgentSession.create
                HostConfig.defaults.maximumThreads
                (Path.Combine(root, "store"))
                (exact resolved.content.maxInlineUtf8Bytes "profile")
                (exact 16_384L root |> NonBlankText.tryCreate |> requireOk "working directory")
                (Instant 1L)
                resolved.content
            |> requireOk "store"

        let registration =
            RecallTool.create
                resolved.content
                HostConfig.defaults.maximumThreads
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

        let state =
            AgentSession.read HostConfig.defaults.maximumThreads resolved.currentViews store
            |> requireOk "state"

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
            (content "first retained fact" |> StateContent.content)
            (clock ())
        |> requireOk "input"
        |> ignore

        let capabilities =
            EffectCapabilities.tryCreate
                5
                [ EffectCapability.State
                  EffectCapability.Reply
                  EffectCapability.Reminder
                  EffectCapability.Continue
                  EffectCapability.Tool contract ]
            |> requireOk "capabilities"

        let contextSettings: AgentContextSettings =
            { contentLimits = resolved.content
              maximumUtf8Bytes = resolved.maximumContextUtf8Bytes
              maximumHistoryFacts = resolved.maximumHistoryFacts
              instruction = content "decide"
              decisionFormat = content "effects"
              capabilities = capabilities }

        let mutable modelCalls = 0

        let model: AgentModel =
            { adapter = "test-model"
              decide =
                fun _ _ _ ->
                    modelCalls <- modelCalls + 1

                    let effects =
                        if modelCalls = 1 then
                            [ Effect.CallTool(
                                  ToolRequest.create
                                      contract
                                      (content
                                          "{\"scope\":\"history\",\"text\":\"first retained fact\",\"page_size\":8}")
                              ) ]
                        else
                            []

                    Decision.tryCreate resolved.decision effects
                    |> requireOk "decision"
                    |> fun decision -> AgentModelResult.Decided(decision, [||])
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
              resolveEffect =
                function
                | Effect.CallTool request -> ToolRegistry.resolve (ToolRequest.contract request) registry
                | _ -> None }

        for label in [ "model"; "recall"; "observation" ] do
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
                match HistoryCandidate.kind candidate, HistoryCandidate.detail candidate with
                | HistoryCandidateKind.Observation, HistoryDetail.Available value -> Some value
                | _ -> None)
            |> List.last
            |> StateContent.content
            |> List.exactlyOne

        match recallResult with
        | AgentContent.Text text ->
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
