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

let private oneText (content: AgentContent) =
    match AgentContent.content content with
    | [ ContentPart.Text text ] -> ExactText.value text
    | parts -> failtestf "expected one text part, got %A" parts

let private observeOperationId (registration: ToolRegistration) =
    let mutable operationId = None
    let handler = registration.handler

    { registration with
        handler =
            { handler with
                execute =
                    fun context call cancellationToken ->
                        operationId <- Some(OperationId.toText context.operationId)
                        handler.execute context call cancellationToken } },
    fun () -> operationId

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
        AgentContent.tryCreate resolved.content [ ContentPart.Text(exact resolved.content.maxInlineUtf8Bytes value) ]
        |> requireOk "content"

    let working directory =
        exact 16_384L directory
        |> NonBlankText.tryCreate
        |> requireOk "working directory"

    let mutable host: SubagentHost option = None
    let mutable now = 10L
    let mutable wakeCount = 0

    let clock () =
        now <- now + 1L
        now

    try
        use store =
            AgentSession.create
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
                resolved.decision
                resolved.maximumContextUtf8Bytes
                resolved.maximumHistoryFacts
                HostConfig.defaults.maximumSubagents
                resolved.modelAttemptMilliseconds
                resolved.operationAttemptMilliseconds
                "ISOLATED ENVIRONMENT"
                childDirectory
                []
                available
                clock
                (fun () -> Interlocked.Increment(&wakeCount) |> ignore)
                store
            |> requireOk "subagents"

        host <- Some childHost

        let observedRegistration, startOperation = observeOperationId registration

        let registry =
            ToolRegistry.tryCreate 8 4096L 16_384L [ observedRegistration ]
            |> requireOk "tool registry"

        let contract =
            registry
            |> ToolRegistry.publications
            |> List.exactlyOne
            |> ToolPublication.contract

        let state = AgentSession.read resolved.currentViews store |> requireOk "state"

        let parent = AgentState.defaultThread state
        let mutable childContext: ModelContext option = None
        let mutable terminalContext: ModelContext option = None
        let mutable childModelCalls = 0

        let model: ModelAdapter =
            { adapter = "test-model"
              decide =
                fun _ context _ ->
                    let event = ModelContext.event context

                    let calls, continuation =
                        if AgentEvent.thread event = parent && AgentEvent.kind event = EventKind.Input then
                            [ CapabilityCall.Tool(
                                  ToolRequest.create
                                      contract
                                      (content
                                          "{\"operation\":\"start\",\"prompt\":\"review this boundary\",\"material\":[\"explicit evidence\"],\"tools\":[]}")
                              ) ],
                            None
                        elif
                            AgentEvent.thread event = parent
                            && (event |> AgentEvent.source |> EventSource.channel) = "terminal"
                        then
                            terminalContext <- Some context
                            [], None
                        elif AgentEvent.thread event = parent then
                            [], None
                        else
                            if childContext.IsNone then
                                childContext <- Some context

                            let childCall = Interlocked.Increment(&childModelCalls)

                            if childCall = 1 then
                                now <- now + int64 resolved.modelAttemptMilliseconds + 1L

                            if childCall <= 16 then
                                [], Some(content "continue the review")
                            else
                                [ CapabilityCall.Reply(content "isolated report") ], None

                    Decision.tryCreate resolved.decision [] calls continuation
                    |> requireOk "decision"
                    |> fun decision ->
                        CallOutcome.Returned
                            { decision = decision
                              evidence = content "test evidence" }
                    |> System.Threading.Tasks.Task.FromResult }

        Subagents.activate childHost model |> requireOk "activation"

        let capabilities =
            DecisionPermissions.tryCreate 1 [ DecisionPermission.Call(Capability.Tool contract) ]
            |> requireOk "capabilities"

        let contextSettings: AgentContextSettings =
            { contentLimits = resolved.content
              maximumUtf8Bytes = resolved.maximumContextUtf8Bytes
              maximumHistoryFacts = resolved.maximumHistoryFacts
              decisionLimits = resolved.decision
              instruction = content "parent instruction"
              decisionFormat = content "parent format"
              permissions = capabilities
              capabilityFingerprints = Map.ofList [ Capability.Tool contract, registration.handler.fingerprint ] }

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
              resolveCapability =
                function
                | CapabilityCall.Tool request when ToolRequest.contract request = contract ->
                    Some observedRegistration.handler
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
            (content "delegate the review" |> AgentContent.content)
            (clock ())
        |> requireOk "admission"
        |> ignore

        Expect.equal (advance "parent model") AgentLoopStep.OperationProcessed "the start is committed"
        Expect.equal (advance "subagent start") AgentLoopStep.OperationProcessed "the start is observed"

        let handle =
            startOperation ()
            |> Option.defaultWith (fun () -> failtest "the subagent start operation was not observed")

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

        Expect.isGreaterThan
            (Volatile.Read(&wakeCount))
            0
            "a terminal event wakes the parent scheduler without database polling"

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
            |> AgentContent.tryCreate resolved.content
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
                 | ContentPart.Text text -> ExactText.value text
                 | part -> failtestf "unexpected child material: %A" part))
            [ "review this boundary"; "explicit evidence" ]
            "only explicit start material enters the child event"

        Expect.equal
            (AgentSession.threads 8 store |> requireOk "final threads" |> snd |> List.length)
            2
            "the scratch context reuses the ordinary thread representation"

        Expect.equal childModelCalls 17 "the scratch context continues until its terminal decision"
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
        AgentContent.tryCreate resolved.content [ ContentPart.Text(exact resolved.content.maxInlineUtf8Bytes value) ]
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
        TaskCompletionSource<CallOutcome<AgentContent option>>(TaskCreationOptions.RunContinuationsAsynchronously)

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
                storeDirectory
                (exact resolved.content.maxInlineUtf8Bytes "PARENT PROFILE")
                (working root)
                (Instant 1L)
                resolved.content
            |> requireOk "store"

        let probeHandler: CapabilityAdapter =
            { adapter = "probe"
              fingerprint = CapabilityFingerprint.derive [ "probe" ]
              replayPolicy = ReplayPolicy.AtMostOnce
              createsResultEvent = true
              exclusionKey = fun _ _ -> Ok None
              reconcile = None
              execute =
                fun _ _ _ ->
                    if Interlocked.Increment(&toolCalls) = 1 then
                        firstToolEntered.TrySetResult() |> ignore
                        unfinished.Task
                    else
                        Task.FromResult(CallOutcome.Returned(Some(content "second tool completed"))) }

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
                resolved.decision
                resolved.maximumContextUtf8Bytes
                resolved.maximumHistoryFacts
                HostConfig.defaults.maximumSubagents
                resolved.modelAttemptMilliseconds
                resolved.operationAttemptMilliseconds
                "ISOLATED ENVIRONMENT"
                childDirectory
                [ "probe" ]
                available
                clock
                ignore
                store
            |> requireOk "subagents"

        host <- Some childHost

        let observedRegistration, startOperation = observeOperationId registration

        let subagentContract =
            ToolRegistry.tryCreate 1 4096L 16_384L [ observedRegistration ]
            |> requireOk "subagent registry"
            |> ToolRegistry.publications
            |> List.exactlyOne
            |> ToolPublication.contract

        let state = AgentSession.read resolved.currentViews store |> requireOk "state"

        let parent = AgentState.defaultThread state

        let startCall =
            CapabilityCall.Tool(
                ToolRequest.create
                    subagentContract
                    (content "{\"operation\":\"start\",\"prompt\":\"run probes\",\"tools\":[\"probe\"]}")
            )

        let mutable terminalContext: ModelContext option = None

        let model: ModelAdapter =
            { adapter = "test-model"
              decide =
                fun _ context _ ->
                    let event = ModelContext.event context

                    let calls =
                        if AgentEvent.thread event = parent && AgentEvent.kind event = EventKind.Input then
                            [ startCall ]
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

                            [ 1..5 ]
                            |> List.map (fun number ->
                                CapabilityCall.Tool(ToolRequest.create probeContract (content (string number))))

                    Decision.tryCreate resolved.decision [] calls None
                    |> requireOk "child decision"
                    |> fun decision ->
                        CallOutcome.Returned
                            { decision = decision
                              evidence = content "test evidence" }
                    |> Task.FromResult }

        Subagents.activate childHost model |> requireOk "activation"

        let capabilities =
            DecisionPermissions.tryCreate 1 [ DecisionPermission.Call(Capability.Tool subagentContract) ]
            |> requireOk "capabilities"

        let contextSettings: AgentContextSettings =
            { contentLimits = resolved.content
              maximumUtf8Bytes = resolved.maximumContextUtf8Bytes
              maximumHistoryFacts = resolved.maximumHistoryFacts
              decisionLimits = resolved.decision
              instruction = content "parent instruction"
              decisionFormat = content "parent format"
              permissions = capabilities
              capabilityFingerprints = Map.ofList [ Capability.Tool subagentContract, registration.handler.fingerprint ] }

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
              resolveCapability =
                function
                | CapabilityCall.Tool request when ToolRequest.contract request = subagentContract ->
                    Some observedRegistration.handler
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
            (content "start scratch" |> AgentContent.content)
            (clock ())
        |> requireOk "parent admission"
        |> ignore

        Expect.equal (advance "parent model") AgentLoopStep.OperationProcessed "the start is committed"
        Expect.equal (advance "subagent start") AgentLoopStep.OperationProcessed "the child starts"

        let handle =
            startOperation ()
            |> Option.defaultWith (fun () -> failtest "the subagent start operation was not observed")

        firstToolEntered.Task.WaitAsync(TimeSpan.FromSeconds 5.0).GetAwaiter().GetResult()

        let cancelCall =
            CapabilityCall.Tool(
                ToolRequest.create
                    subagentContract
                    (content (sprintf "{\"operation\":\"cancel\",\"handle\":\"%s\"}" handle))
            )

        let cancelOperation =
            OperationId.derive [ "subagent-cancel-control" ]
            |> requireOk "cancel operation"
            |> OperationId.toText

        registration.handler.execute
            (Galatea.TestSupport.attemptContext cancelOperation)
            cancelCall
            CancellationToken.None
        |> _.GetAwaiter().GetResult()
        |> ignore

        let child =
            ThreadId.derive [ handle; "scratch" ]
            |> requireOk "child thread"
            |> ThreadId.toText

        waitUntil "terminal cleanup executes the sibling tools" (fun () -> Volatile.Read(&toolCalls) = 5)

        waitUntil "terminal cleanup settles every child event" (fun () ->
            AgentInspection.read 128 store
            |> requireOk "inspection"
            |> _.unsettledEvents
            |> List.exists (fun status -> status.event.threadId = child)
            |> not)

        waitUntil "terminal cleanup releases scheduler ownership" (fun () ->
            Subagents.childThreadIds childHost |> List.contains child |> not)

        let openChildOperations =
            AgentInspection.read 128 store
            |> requireOk "final inspection"
            |> _.unsettledOperations
            |> List.filter (fun operation -> operation.threadId = child)

        Expect.equal
            (openChildOperations |> List.map _.state)
            [ OperationState.Blocked ]
            "the interrupted at-most-once call is blocked instead of being replayed"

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
            |> AgentContent.tryCreate resolved.content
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
