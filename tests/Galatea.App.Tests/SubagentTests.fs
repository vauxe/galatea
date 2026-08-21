module Galatea.App.SubagentTests

open System
open System.Diagnostics
open System.IO
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.App
open Galatea.Core
open Galatea.Runtime

let private requireOk label =
    function
    | Ok value -> value
    | Error error -> failtestf "%s failed: %A" label error

let private oneText (content: StateContent) =
    match StateContent.content content with
    | [ AgentContent.Text text ] -> ExactText.value text
    | parts -> failtestf "expected one text part, got %A" parts

let ``scratch context is isolated and reports through its stable start operation`` () =
    let root =
        Path.Combine(Path.GetTempPath(), "galatea-subagent-test-" + Guid.NewGuid().ToString("N"))

    let storeDirectory = Path.Combine(root, "store")
    let childDirectory = Path.Combine(root, "child")
    Directory.CreateDirectory childDirectory |> ignore
    let resolved = LimitWiring.resolveLimits HostConfig.defaults |> requireOk "limits"

    let exact maximum value =
        ExactText.tryCreate maximum value |> requireOk "exact text"

    let content value =
        StateContent.tryCreate resolved.content [ AgentContent.Text(exact resolved.content.maxInlineUtf8Bytes value) ]
        |> requireOk "content"

    let working directory =
        exact 16_384L directory
        |> NonBlankText.tryCreate
        |> requireOk "working directory"

    let mutable host: SubagentHost option = None
    let mutable now = 10L

    let clock () =
        now <- now + 1L
        now

    try
        use store =
            AgentSession.create
                HostConfig.defaults.maximumThreads
                storeDirectory
                (exact resolved.content.maxInlineUtf8Bytes "PARENT PROFILE")
                (working root)
                (Instant 1L)
                resolved.content
            |> requireOk "store"

        let available =
            ToolRegistry.tryCreate 8 4096L 16_384L []
            |> requireOk "empty child tool surface"

        let childHost, registration =
            Subagents.create
                resolved.content
                resolved.currentViews
                resolved.work
                HostConfig.defaults.maximumThreads
                resolved.maximumContextUtf8Bytes
                resolved.maximumHistoryFacts
                HostConfig.defaults.maximumSubagents
                (int64 resolved.modelAttemptMilliseconds)
                "ISOLATED ENVIRONMENT"
                childDirectory
                []
                available
                clock
                store
            |> requireOk "subagents"

        host <- Some childHost

        let registry =
            ToolRegistry.tryCreate 8 4096L 16_384L [ registration ]
            |> requireOk "tool registry"

        let contract =
            registry
            |> ToolRegistry.publications
            |> List.exactlyOne
            |> ToolPublication.contract

        let state =
            AgentSession.read HostConfig.defaults.maximumThreads resolved.currentViews store
            |> requireOk "state"

        let parent = AgentState.defaultThread state
        let mutable childContext: ModelContext option = None
        let mutable terminalContext: ModelContext option = None

        let model: AgentModel =
            { adapter = "test-model"
              decide =
                fun _ context _ ->
                    let event = ModelContext.event context

                    let effects =
                        if AgentEvent.thread event = parent && AgentEvent.kind event = EventKind.Input then
                            [ Effect.CallTool(
                                  ToolRequest.create
                                      contract
                                      (content
                                          "{\"operation\":\"start\",\"prompt\":\"review this boundary\",\"material\":[\"explicit evidence\"],\"tools\":[],\"maximum_turns\":2,\"maximum_actions_per_turn\":1,\"maximum_duration_ms\":30000}")
                              ) ]
                        elif
                            AgentEvent.thread event = parent
                            && (event |> AgentEvent.source |> EventSource.channel) = "terminal"
                        then
                            terminalContext <- Some context
                            []
                        elif AgentEvent.thread event = parent then
                            []
                        else
                            childContext <- Some context
                            [ Effect.Reply(content "isolated report") ]

                    Decision.tryCreate resolved.decision effects
                    |> requireOk "decision"
                    |> fun decision -> AgentModelResult.Decided(decision, [||])
                    |> System.Threading.Tasks.Task.FromResult }

        Subagents.activate childHost model |> requireOk "activation"

        let capabilities =
            EffectCapabilities.tryCreate
                3
                [ EffectCapability.Reply
                  EffectCapability.Continue
                  EffectCapability.Tool contract ]
            |> requireOk "capabilities"

        let contextSettings: AgentContextSettings =
            { contentLimits = resolved.content
              maximumUtf8Bytes = resolved.maximumContextUtf8Bytes
              maximumHistoryFacts = resolved.maximumHistoryFacts
              instruction = content "parent instruction"
              decisionFormat = content "parent format"
              capabilities = capabilities }

        let settings: AgentLoopSettings =
            { contentLimits = resolved.content
              viewLimits = resolved.currentViews
              workLimits = resolved.work
              decisionBlocker = None
              modelAttemptTimeout = TimeSpan.FromSeconds 30.0
              operationAttemptTimeout = TimeSpan.FromSeconds 30.0
              clock = clock
              buildContext =
                fun current event ->
                    AgentContext.build contextSettings store current event
                    |> Result.mapError (sprintf "%A")
              model = model
              resolveEffect =
                function
                | Effect.CallTool request when ToolRequest.contract request = contract -> Some registration.handler
                | _ -> None }

        let advance label =
            AgentLoop.advanceExcludingThreads settings store (Subagents.childThreadIds childHost) CancellationToken.None
            |> _.GetAwaiter().GetResult()
            |> requireOk label

        let source = EventSource.tryCreate "test" "input" None |> requireOk "event source"
        let eventId = EventId.derive [ "subagent-parent-input" ] |> requireOk "event id"

        AgentInbox.admit
            resolved.content
            resolved.work
            store
            eventId
            parent
            source
            EventKind.Input
            (content "delegate the review" |> StateContent.content)
            (clock ())
        |> requireOk "admission"
        |> ignore

        Expect.equal (advance "parent model") AgentLoopStep.EventProcessed "the start is committed"
        Expect.equal (advance "subagent start") AgentLoopStep.OperationProcessed "the start is observed"

        let handle =
            AgentStore.operationIdsByAdapter 8 "subagent" store
            |> requireOk "subagent operations"
            |> List.exactlyOne

        let terminalId =
            EventId.derive [ handle; "subagent-terminal" ]
            |> requireOk "terminal identity"
            |> EventId.toText

        Expect.equal
            (AgentStore.readOperation store handle
             |> requireOk "start operation"
             |> _.subjectId)
            (Some terminalId)
            "the start operation directly names its terminal event"

        let timer = Stopwatch.StartNew()
        let mutable terminal = None

        while terminal.IsNone && timer.Elapsed < TimeSpan.FromSeconds 5.0 do
            terminal <- AgentStore.tryReadEvent store terminalId |> requireOk "terminal event"

            if terminal.IsNone then
                Thread.Sleep 10

        terminal
        |> Option.defaultWith (fun () -> failtest "the child did not report")
        |> ignore

        Expect.isEmpty
            (Subagents.protectedOperationIds childHost |> requireOk "completed handles")
            "a terminal event releases the retained start handle"

        let mutable deliverySteps = 0

        while terminalContext.IsNone && deliverySteps < 8 do
            advance "terminal delivery" |> ignore
            deliverySteps <- deliverySteps + 1

        let terminalContent =
            terminalContext
            |> Option.defaultWith (fun () -> failtest "the parent did not receive the terminal context")
            |> ModelContext.event
            |> AgentEvent.content
            |> StateContent.tryCreate resolved.content
            |> requireOk "terminal content"

        use terminalJson = JsonDocument.Parse(oneText terminalContent)

        Expect.equal (terminalJson.RootElement.GetProperty("status").GetString()) "completed" "the child completes once"

        Expect.equal
            (terminalJson.RootElement.GetProperty("report").GetString())
            "isolated report"
            "the report reaches the parent"

        let context =
            childContext
            |> Option.defaultWith (fun () -> failtest "the child model was not called")

        Expect.equal
            (context |> ModelContext.profile |> Profile.content |> oneText)
            "ISOLATED ENVIRONMENT"
            "the parent profile is not projected"

        Expect.isEmpty (ModelContext.goals context) "parent goals are absent"
        Expect.isEmpty (ModelContext.memories context) "parent memory is absent"

        Expect.equal
            (context
             |> ModelContext.thread
             |> ThreadContext.workingDirectory
             |> NonBlankText.text
             |> ExactText.value)
            childDirectory
            "the child uses its configured directory"

        Expect.sequenceEqual
            (context
             |> ModelContext.event
             |> AgentEvent.content
             |> List.map (function
                 | AgentContent.Text text -> ExactText.value text
                 | part -> failtestf "unexpected child material: %A" part))
            [ "review this boundary"; "explicit evidence" ]
            "only explicit start material enters the child event"

        Expect.equal
            (AgentSession.threads HostConfig.defaults.maximumThreads store
             |> requireOk "final threads"
             |> List.length)
            2
            "the scratch context reuses the ordinary thread representation"
    finally
        host |> Option.iter Subagents.close

        if Directory.Exists root then
            Directory.Delete(root, true)

let ``cancellation closes model work and drains previously committed tools`` () =
    let root =
        Path.Combine(Path.GetTempPath(), "galatea-subagent-cancel-test-" + Guid.NewGuid().ToString("N"))

    let storeDirectory = Path.Combine(root, "store")
    let childDirectory = Path.Combine(root, "child")
    Directory.CreateDirectory childDirectory |> ignore
    let resolved = LimitWiring.resolveLimits HostConfig.defaults |> requireOk "limits"

    let exact maximum value =
        ExactText.tryCreate maximum value |> requireOk "exact text"

    let content value =
        StateContent.tryCreate resolved.content [ AgentContent.Text(exact resolved.content.maxInlineUtf8Bytes value) ]
        |> requireOk "content"

    let working directory =
        exact 16_384L directory
        |> NonBlankText.tryCreate
        |> requireOk "working directory"

    let mutable host: SubagentHost option = None
    let mutable now = 10L
    let mutable toolCalls = 0
    let mutable modelCalls = 0

    let firstToolEntered =
        TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

    let unfinished =
        TaskCompletionSource<EffectResult>(TaskCreationOptions.RunContinuationsAsynchronously)

    let clock () =
        now <- now + 1L
        now

    let waitUntil label condition =
        let timer = Stopwatch.StartNew()

        while not (condition ()) && timer.Elapsed < TimeSpan.FromSeconds 5.0 do
            Thread.Sleep 10

        Expect.isTrue (condition ()) label

    try
        use store =
            AgentSession.create
                HostConfig.defaults.maximumThreads
                storeDirectory
                (exact resolved.content.maxInlineUtf8Bytes "PARENT PROFILE")
                (working root)
                (Instant 1L)
                resolved.content
            |> requireOk "store"

        let probeHandler: EffectHandler =
            { adapter = "probe"
              policy = AttemptPolicy.AtMostOnce
              recover = None
              execute =
                fun _ _ _ ->
                    if Interlocked.Increment(&toolCalls) = 1 then
                        firstToolEntered.TrySetResult() |> ignore
                        unfinished.Task
                    else
                        Task.FromResult(EffectResult.Returned(Some(content "second tool completed"))) }

        let probeRegistration: ToolRegistration =
            { name = "probe"
              description = "Record one bounded probe."
              inputSchema = "{\"type\":\"object\"}"
              handler = probeHandler }

        let available =
            ToolRegistry.tryCreate 8 4096L 16_384L [ probeRegistration ]
            |> requireOk "child tool surface"

        let probeContract =
            available
            |> ToolRegistry.publications
            |> List.exactlyOne
            |> ToolPublication.contract

        let childHost, registration =
            Subagents.create
                resolved.content
                resolved.currentViews
                resolved.work
                HostConfig.defaults.maximumThreads
                resolved.maximumContextUtf8Bytes
                resolved.maximumHistoryFacts
                HostConfig.defaults.maximumSubagents
                (int64 resolved.modelAttemptMilliseconds)
                "ISOLATED ENVIRONMENT"
                childDirectory
                [ "probe" ]
                available
                clock
                store
            |> requireOk "subagents"

        host <- Some childHost

        let subagentContract =
            ToolRegistry.tryCreate 1 4096L 16_384L [ registration ]
            |> requireOk "subagent registry"
            |> ToolRegistry.publications
            |> List.exactlyOne
            |> ToolPublication.contract

        let state =
            AgentSession.read HostConfig.defaults.maximumThreads resolved.currentViews store
            |> requireOk "state"

        let parent = AgentState.defaultThread state

        let startEffect =
            Effect.CallTool(
                ToolRequest.create
                    subagentContract
                    (content
                        "{\"operation\":\"start\",\"prompt\":\"run both probes\",\"tools\":[\"probe\"],\"maximum_turns\":4,\"maximum_actions_per_turn\":2,\"maximum_duration_ms\":30000}")
            )

        let mutable terminalContext: ModelContext option = None

        let model: AgentModel =
            { adapter = "test-model"
              decide =
                fun _ context _ ->
                    let event = ModelContext.event context

                    let effects =
                        if AgentEvent.thread event = parent && AgentEvent.kind event = EventKind.Input then
                            [ startEffect ]
                        elif
                            AgentEvent.thread event = parent
                            && (event |> AgentEvent.source |> EventSource.channel) = "terminal"
                        then
                            terminalContext <- Some context
                            []
                        elif AgentEvent.thread event = parent then
                            []
                        else
                            Interlocked.Increment(&modelCalls) |> ignore

                            [ Effect.CallTool(ToolRequest.create probeContract (content "first"))
                              Effect.CallTool(ToolRequest.create probeContract (content "second")) ]

                    Decision.tryCreate resolved.decision effects
                    |> requireOk "child decision"
                    |> fun decision -> AgentModelResult.Decided(decision, [||])
                    |> Task.FromResult }

        Subagents.activate childHost model |> requireOk "activation"

        let capabilities =
            EffectCapabilities.tryCreate 1 [ EffectCapability.Tool subagentContract ]
            |> requireOk "capabilities"

        let contextSettings: AgentContextSettings =
            { contentLimits = resolved.content
              maximumUtf8Bytes = resolved.maximumContextUtf8Bytes
              maximumHistoryFacts = resolved.maximumHistoryFacts
              instruction = content "parent instruction"
              decisionFormat = content "parent format"
              capabilities = capabilities }

        let settings: AgentLoopSettings =
            { contentLimits = resolved.content
              viewLimits = resolved.currentViews
              workLimits = resolved.work
              decisionBlocker = None
              modelAttemptTimeout = TimeSpan.FromSeconds 30.0
              operationAttemptTimeout = TimeSpan.FromSeconds 30.0
              clock = clock
              buildContext =
                fun current event ->
                    AgentContext.build contextSettings store current event
                    |> Result.mapError (sprintf "%A")
              model = model
              resolveEffect =
                function
                | Effect.CallTool request when ToolRequest.contract request = subagentContract ->
                    Some registration.handler
                | _ -> None }

        let advance label =
            AgentLoop.advanceExcludingThreads settings store (Subagents.childThreadIds childHost) CancellationToken.None
            |> _.GetAwaiter().GetResult()
            |> requireOk label

        let parentSource =
            EventSource.tryCreate "test" "input" None |> requireOk "parent source"

        let parentEventId =
            EventId.derive [ "subagent-cancel-parent" ] |> requireOk "parent event id"

        AgentInbox.admit
            resolved.content
            resolved.work
            store
            parentEventId
            parent
            parentSource
            EventKind.Input
            (content "start scratch" |> StateContent.content)
            (clock ())
        |> requireOk "parent admission"
        |> ignore

        Expect.equal (advance "parent model") AgentLoopStep.EventProcessed "the start is committed"
        Expect.equal (advance "subagent start") AgentLoopStep.OperationProcessed "the child starts"

        let handle =
            AgentStore.operationIdsByAdapter 8 "subagent" store
            |> requireOk "subagent operations"
            |> List.exactlyOne

        firstToolEntered.Task.WaitAsync(TimeSpan.FromSeconds 5.0).GetAwaiter().GetResult()

        let cancelEffect =
            Effect.CallTool(
                ToolRequest.create
                    subagentContract
                    (content (sprintf "{\"operation\":\"cancel\",\"handle\":\"%s\"}" handle))
            )

        let cancelOperation =
            OperationId.derive [ "subagent-cancel-control" ]
            |> requireOk "cancel operation"
            |> OperationId.toText

        registration.handler.execute cancelOperation cancelEffect CancellationToken.None
        |> _.GetAwaiter().GetResult()
        |> ignore

        let child =
            ThreadId.derive [ handle; "scratch" ]
            |> requireOk "child thread"
            |> ThreadId.toText

        waitUntil "terminal cleanup executes the sibling tool" (fun () -> Volatile.Read(&toolCalls) = 2)

        waitUntil "terminal cleanup settles every child event" (fun () ->
            AgentInspection.read 128 store
            |> requireOk "inspection"
            |> _.pendingEvents
            |> List.exists (fun event -> event.threadId = child)
            |> not)

        let openChildOperations =
            AgentInspection.read 128 store
            |> requireOk "final inspection"
            |> _.openOperations
            |> List.filter (fun operation -> operation.threadId = child)

        Expect.equal
            (openChildOperations |> List.map _.state)
            [ OperationState.Uncertain ]
            "the interrupted at-most-once call remains uncertain instead of being replayed"

        Expect.equal modelCalls 1 "cancellation prevents another child model turn"

        let mutable deliverySteps = 0

        while terminalContext.IsNone && deliverySteps < 8 do
            advance "terminal delivery" |> ignore
            deliverySteps <- deliverySteps + 1

        let terminalContent =
            terminalContext
            |> Option.defaultWith (fun () -> failtest "the parent did not receive the terminal context")
            |> ModelContext.event
            |> AgentEvent.content
            |> StateContent.tryCreate resolved.content
            |> requireOk "terminal content"

        use terminalJson = JsonDocument.Parse(oneText terminalContent)

        Expect.equal
            (terminalJson.RootElement.GetProperty("status").GetString())
            "cancelled"
            "the parent receives one cancelled terminal result"
    finally
        host |> Option.iter Subagents.close

        if Directory.Exists root then
            Directory.Delete(root, true)

let tests =
    testList
        "Galatea.App.SubagentTests"
        [ testList
              "e2e"
              [ testCase
                    "scratch context is isolated and reports through its stable start operation"
                    ``scratch context is isolated and reports through its stable start operation``
                testCase
                    "cancellation closes model work and drains previously committed tools"
                    ``cancellation closes model work and drains previously committed tools`` ] ]
