module Galatea.Runtime.AgentLoopTests

open System
open System.IO
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.Core
open Galatea.Runtime
open Microsoft.Data.Sqlite

let private requireOk label =
    function
    | Ok value -> value
    | Error error -> failtestf "%s failed: %A" label error

let private contentLimits: ContentLimits =
    { maxParts = 8
      maxInlineUtf8Bytes = 16_384L
      maxReferencedBytes = 1024L * 1024L
      maxPreviewUtf8Bytes = 1024L }

let private viewLimits: CurrentViewLimits = { maxGoals = 8; maxMemoryItems = 8 }

let private workLimits =
    AgentWorkLimits.tryCreate 16 32 8 |> requireOk "work limits"

let private exact value =
    ExactText.tryCreate contentLimits.maxInlineUtf8Bytes value
    |> requireOk "exact text"

let private content value =
    [ AgentContent.Text(exact value) ]
    |> StateContent.tryCreate contentLimits
    |> requireOk "state content"

let private nonBlank value =
    exact value |> NonBlankText.tryCreate |> requireOk "non-blank text"

let private threadId =
    ThreadId.derive [ "agent-loop-thread" ] |> requireOk "thread id"

let private eventId = EventId.derive [ "agent-loop-event" ] |> requireOk "event id"
let private agentId = AgentId.derive [ "agent-loop-agent" ] |> requireOk "agent id"
let private source = EventSource.tryCreate "test" "input" None |> requireOk "source"

let private trigger =
    AgentEvent.tryAdmit
        contentLimits
        eventId
        threadId
        source
        EventKind.Input
        [ AgentContent.Text(exact "use the tool") ]
    |> requireOk "event"

let private initialViews =
    CurrentViews.tryCreate viewLimits (Profile.create (content "old profile")) [] []
    |> requireOk "views"

let private thread =
    ThreadContext.tryCreate threadId 0L (nonBlank "/workspace")
    |> requireOk "thread"

let private initialState = AgentState.create agentId threadId initialViews

let private toolContract =
    ToolContractKey.create (nonBlank "lookup") (ContentDigest.compute 3L [| 1uy; 2uy; 3uy |] |> requireOk "tool digest")

let private contextSettings =
    let capabilities =
        EffectCapabilities.tryCreate
            4
            [ EffectCapability.State
              EffectCapability.Tool toolContract
              EffectCapability.Reminder
              EffectCapability.Continue ]
        |> requireOk "capabilities"

    { contentLimits = contentLimits
      maximumUtf8Bytes = 1_000_000L
      maximumHistoryFacts = 0
      instruction = content "decide"
      decisionFormat = content "return effects"
      capabilities = capabilities }

let private directory () =
    Path.Combine(Path.GetTempPath(), "galatea-agent-loop-test-" + Guid.NewGuid().ToString("N"))

let private threadRow value : ThreadRow =
    { id = value |> ThreadContext.id |> ThreadId.toText
      revision = 0L
      payload = Codec.encode value }

let private createStoreAt path state threads =
    AgentStore.createWithThreads path (Codec.encode state) (threads |> List.map threadRow) 1L
    |> requireOk "create"

let private createStore state threads =
    createStoreAt (directory ()) state threads

let private buildContext store state event =
    AgentContext.build contextSettings store state event
    |> Result.mapError (sprintf "%A")

let private storedRequest stateRevision (snapshot: AgentContextSnapshot) : StoredModelRequest =
    { context = snapshot.context
      views = snapshot.views
      threadRevision = snapshot.threadRevision
      stateRevision = if snapshot.usesAgentViews then Some stateRevision else None }

let ``one loop records intent before model and tool IO`` () =
    use store = createStore initialState [ thread ]

    AgentStore.appendEvent
        store
        { id = EventId.toText eventId
          position = 1L
          threadId = ThreadId.toText threadId
          kind = EventKind.Input
          source = Codec.encode source
          payloadDigest = PayloadDigest.compute (Codec.encode trigger)
          payload = Codec.encode trigger
          detailAvailable = true
          state = EventState.Ready
          historyPosition = None
          createdAt = 2L }
    |> requireOk "append event"

    let decision =
        Decision.tryCreate
            { maxEffects = 2 }
            [ Effect.ReplaceProfile(content "new profile")
              Effect.CallTool(ToolRequest.create toolContract (content "query")) ]
        |> requireOk "decision"

    let model: AgentModel =
        { adapter = "fake-model"
          decide =
            fun operationId actualContext _ ->
                task {
                    Expect.equal (ModelContext.event actualContext) trigger "the model receives the claimed event"

                    Expect.equal
                        (AgentStore.readOperation store operationId
                         |> requireOk "model operation"
                         |> _.state)
                        OperationState.Running
                        "the model operation is durable before IO"

                    Expect.equal
                        (AgentStore.attemptsByOperation store operationId
                         |> requireOk "model attempts"
                         |> List.map _.state)
                        [ AttemptState.Running ]
                        "the model attempt is durable before IO"

                    return AgentModelResult.Decided(decision, [| 9uy |])
                } }

    let tool: EffectHandler =
        { adapter = "fake-tool"
          policy = AttemptPolicy.AtMostOnce
          recover = None
          execute =
            fun operationId effect _ ->
                task {
                    match effect with
                    | Effect.CallTool request ->
                        Expect.equal
                            (ToolRequest.contract request)
                            toolContract
                            "the committed request reaches the tool"
                    | other -> failtestf "unexpected effect: %A" other

                    Expect.equal
                        (AgentStore.readOperation store operationId
                         |> requireOk "tool operation"
                         |> _.state)
                        OperationState.Running
                        "the tool operation is running before IO"

                    Expect.equal
                        (AgentStore.attemptsByOperation store operationId
                         |> requireOk "tool attempts"
                         |> List.map _.state)
                        [ AttemptState.Running ]
                        "the tool attempt is durable before IO"

                    return EffectResult.Returned(Some(content "tool result"))
                } }

    let mutable now = 10L

    let settings: AgentLoopSettings =
        { contentLimits = contentLimits
          viewLimits = viewLimits
          workLimits = workLimits
          decisionBlocker = None
          modelAttemptTimeout = TimeSpan.FromMinutes 1.0
          operationAttemptTimeout = TimeSpan.FromMinutes 1.0
          clock =
            fun () ->
                now <- now + 1L
                now
          buildContext = buildContext store
          model = model
          resolveEffect =
            function
            | Effect.CallTool _ -> Some tool
            | _ -> None }

    Expect.equal
        (AgentLoop.advance settings store CancellationToken.None
         |> fun pending -> pending.GetAwaiter().GetResult()
         |> requireOk "model step")
        AgentLoopStep.EventProcessed
        "the first step commits the decision"

    let committedState =
        AgentStore.readState store
        |> requireOk "state"
        |> _.payload
        |> Codec.decode<AgentState>
        |> requireOk "decode state"

    let current = AgentState.views committedState

    Expect.equal
        (current |> CurrentViews.profile |> Profile.content)
        (content "new profile")
        "the state effect commits with the decision"

    let profileView =
        Path.Combine(Path.GetDirectoryName(AgentStore.databasePath store), "views", "profile.md")

    Expect.stringContains
        (File.ReadAllText profileView)
        "new profile"
        "the committed state refreshes its generated view"

    AgentViews.rebuildState store initialState
    |> requireOk "rebuild from latest state"
    |> ignore

    Expect.stringContains
        (File.ReadAllText profileView)
        "new profile"
        "a delayed rebuild cannot overwrite views with an older snapshot"

    File.Delete profileView
    AgentViews.rebuild store |> requireOk "rebuild views" |> ignore
    Expect.isTrue (File.Exists profileView) "an explicit rebuild restores a deleted view"

    let advancedThread =
        AgentSession.readThread threadId store
        |> requireOk "committed thread"
        |> Option.defaultWith (fun () -> failtest "the committed thread disappeared")

    Expect.equal (ThreadContext.turn advancedThread) 1L "settling one event advances the thread turn"

    Expect.equal
        (AgentLoop.advance settings store CancellationToken.None
         |> fun pending -> pending.GetAwaiter().GetResult()
         |> requireOk "tool step")
        AgentLoopStep.OperationProcessed
        "the next step executes the oldest external effect"

    let observationEvent =
        AgentStore.nextReadyEvent store
        |> requireOk "observation event"
        |> Option.defaultWith (fun () -> failtest "the tool observation did not create an event")
        |> _.payload
        |> Codec.decode<AgentEvent>
        |> requireOk "decode observation event"

    Expect.equal
        (AgentEvent.content observationEvent)
        (content "tool result" |> StateContent.content)
        "the recorded tool observation becomes the next event"

    use connection =
        new SqliteConnection("Data Source=" + AgentStore.databasePath store)

    connection.Open()
    use command = connection.CreateCommand()

    command.CommandText <-
        "SELECT position FROM events UNION ALL SELECT position FROM operations UNION ALL SELECT position FROM observations ORDER BY position;"

    use reader = command.ExecuteReader()
    let positions = ResizeArray<int64>()

    while reader.Read() do
        positions.Add(reader.GetInt64 0)

    Expect.sequenceEqual positions [ 1L .. 7L ] "all durable facts share one gap-free history order in this run"

let ``event row and payload must agree before model IO`` () =
    use store = createStore initialState [ thread ]

    let otherEventId =
        EventId.derive [ "different-event" ] |> requireOk "different event id"

    let mismatched =
        AgentEvent.tryAdmit
            contentLimits
            otherEventId
            threadId
            source
            EventKind.Input
            [ AgentContent.Text(exact "mismatched") ]
        |> requireOk "mismatched event"

    AgentStore.appendEvent
        store
        { id = EventId.toText eventId
          position = 1L
          threadId = ThreadId.toText threadId
          kind = EventKind.Input
          source = Codec.encode source
          payloadDigest = PayloadDigest.compute (Codec.encode mismatched)
          payload = Codec.encode mismatched
          detailAvailable = true
          state = EventState.Ready
          historyPosition = None
          createdAt = 2L }
    |> requireOk "append event"

    let mutable calls = 0

    let settings: AgentLoopSettings =
        { contentLimits = contentLimits
          viewLimits = viewLimits
          workLimits = workLimits
          decisionBlocker = None
          modelAttemptTimeout = TimeSpan.FromMinutes 1.0
          operationAttemptTimeout = TimeSpan.FromMinutes 1.0
          clock = fun () -> 3L
          buildContext = buildContext store
          model =
            { adapter = "model"
              decide =
                fun _ _ _ ->
                    calls <- calls + 1
                    Task.FromResult(AgentModelResult.Refused [||]) }
          resolveEffect = fun _ -> None }

    match
        AgentLoop.advance settings store CancellationToken.None
        |> _.GetAwaiter().GetResult()
    with
    | Error(AgentLoopFailure.EventPayload _) -> ()
    | result -> failtestf "expected an event payload failure, got %A" result

    Expect.equal calls 0 "a mismatched event cannot reach the model"

let ``stored model context must agree with its event before model IO`` () =
    use store = createStore initialState [ thread ]

    AgentStore.appendEvent
        store
        { id = EventId.toText eventId
          position = 1L
          threadId = ThreadId.toText threadId
          kind = EventKind.Input
          source = Codec.encode source
          payloadDigest = PayloadDigest.compute (Codec.encode trigger)
          payload = Codec.encode trigger
          detailAvailable = true
          state = EventState.Ready
          historyPosition = None
          createdAt = 2L }
    |> requireOk "append event"

    let otherEventId =
        EventId.derive [ "different-context-event" ] |> requireOk "different event id"

    let otherEvent =
        AgentEvent.tryAdmit
            contentLimits
            otherEventId
            threadId
            source
            EventKind.Input
            [ AgentContent.Text(exact "different context") ]
        |> requireOk "different event"

    let operation: OperationRow =
        { id = "mismatched-context-model"
          position = 2L
          threadId = ThreadId.toText threadId
          eventId = EventId.toText eventId
          subjectId = None
          parentId = None
          parentPosition = None
          kind = OperationKind.Model
          payload =
            buildContext store initialState otherEvent
            |> requireOk "different context"
            |> storedRequest 0L
            |> Codec.encode
          detailAvailable = true
          state = OperationState.Ready
          dueAt = None
          createdAt = 3L
          updatedAt = 3L }

    AgentStore.beginModel store (EventId.toText eventId) operation
    |> requireOk "begin model"

    let mutable calls = 0

    let settings: AgentLoopSettings =
        { contentLimits = contentLimits
          viewLimits = viewLimits
          workLimits = workLimits
          decisionBlocker = None
          modelAttemptTimeout = TimeSpan.FromMinutes 1.0
          operationAttemptTimeout = TimeSpan.FromMinutes 1.0
          clock = fun () -> 4L
          buildContext = buildContext store
          model =
            { adapter = "model"
              decide =
                fun _ _ _ ->
                    calls <- calls + 1
                    Task.FromResult(AgentModelResult.Refused [||]) }
          resolveEffect = fun _ -> None }

    match
        AgentLoop.advance settings store CancellationToken.None
        |> _.GetAwaiter().GetResult()
    with
    | Error(AgentLoopFailure.Context _) -> ()
    | result -> failtestf "expected a context failure, got %A" result

    Expect.equal calls 0 "a mismatched stored context cannot reach the model"

    Expect.isEmpty (AgentStore.attemptsByOperation store operation.id |> requireOk "attempts") "no attempt starts"

let ``operation row and payload must agree before effect IO`` () =
    use store = createStore initialState [ thread ]

    let effect = Effect.CallTool(ToolRequest.create toolContract (content "query"))

    AgentStore.appendEvent
        store
        { id = EventId.toText eventId
          position = 1L
          threadId = ThreadId.toText threadId
          kind = EventKind.Input
          source = Codec.encode source
          payloadDigest = PayloadDigest.compute (Codec.encode trigger)
          payload = Codec.encode trigger
          detailAvailable = true
          state = EventState.Settled
          historyPosition = None
          createdAt = 1L }
    |> requireOk "append event"

    let model: OperationRow =
        { id = "mismatched-model"
          position = 1L
          threadId = ThreadId.toText threadId
          eventId = EventId.toText eventId
          subjectId = None
          parentId = None
          parentPosition = None
          kind = OperationKind.Model
          payload = [||]
          detailAvailable = true
          state = OperationState.Settled
          dueAt = None
          createdAt = 1L
          updatedAt = 1L }

    AgentStore.appendOperation store model |> requireOk "append model"

    AgentStore.appendOperation
        store
        { id = "mismatched-operation"
          position = 2L
          threadId = ThreadId.toText threadId
          eventId = EventId.toText eventId
          subjectId = None
          parentId = Some model.id
          parentPosition = Some 0L
          kind = OperationKind.Reply
          payload = Codec.encode effect
          detailAvailable = true
          state = OperationState.Ready
          dueAt = None
          createdAt = 2L
          updatedAt = 2L }
    |> requireOk "append operation"

    let mutable calls = 0

    let handler: EffectHandler =
        { adapter = "tool"
          policy = AttemptPolicy.AtMostOnce
          recover = None
          execute =
            fun _ _ _ ->
                calls <- calls + 1
                Task.FromResult(EffectResult.Returned None) }

    let settings: AgentLoopSettings =
        { contentLimits = contentLimits
          viewLimits = viewLimits
          workLimits = workLimits
          decisionBlocker = None
          modelAttemptTimeout = TimeSpan.FromMinutes 1.0
          operationAttemptTimeout = TimeSpan.FromMinutes 1.0
          clock = fun () -> 3L
          buildContext = buildContext store
          model =
            { adapter = "model"
              decide = fun _ _ _ -> Task.FromResult(AgentModelResult.Refused [||]) }
          resolveEffect = fun _ -> Some handler }

    match
        AgentLoop.advance settings store CancellationToken.None
        |> _.GetAwaiter().GetResult()
    with
    | Error(AgentLoopFailure.EffectPayload _) -> ()
    | result -> failtestf "expected an effect payload failure, got %A" result

    Expect.equal calls 0 "a mismatched operation cannot reach an effect handler"

    Expect.isEmpty
        (AgentStore.attemptsByOperation store "mismatched-operation"
         |> requireOk "attempts")
        "no attempt starts"

let ``handler identity is validated before effect IO`` () =
    use store = createStore initialState [ thread ]

    let effect = Effect.CallTool(ToolRequest.create toolContract (content "query"))

    AgentStore.appendEvent
        store
        { id = EventId.toText eventId
          position = 1L
          threadId = ThreadId.toText threadId
          kind = EventKind.Input
          source = Codec.encode source
          payloadDigest = PayloadDigest.compute (Codec.encode trigger)
          payload = Codec.encode trigger
          detailAvailable = true
          state = EventState.Settled
          historyPosition = None
          createdAt = 1L }
    |> requireOk "append event"

    let model: OperationRow =
        { id = "adapter-model"
          position = 2L
          threadId = ThreadId.toText threadId
          eventId = EventId.toText eventId
          subjectId = None
          parentId = None
          parentPosition = None
          kind = OperationKind.Model
          payload = [||]
          detailAvailable = true
          state = OperationState.Settled
          dueAt = None
          createdAt = 1L
          updatedAt = 1L }

    AgentStore.appendOperation store model |> requireOk "append model"

    let operation: OperationRow =
        { id = "adapter-effect"
          position = 3L
          threadId = ThreadId.toText threadId
          eventId = EventId.toText eventId
          subjectId = None
          parentId = Some model.id
          parentPosition = Some 0L
          kind = OperationKind.CallTool
          payload = Codec.encode effect
          detailAvailable = true
          state = OperationState.Ready
          dueAt = None
          createdAt = 2L
          updatedAt = 2L }

    AgentStore.appendOperation store operation |> requireOk "append effect"

    let mutable calls = 0

    let handler: EffectHandler =
        { adapter = String.replicate 257 "x"
          policy = AttemptPolicy.AtMostOnce
          recover = None
          execute =
            fun _ _ _ ->
                calls <- calls + 1
                Task.FromResult(EffectResult.Returned(Some(content "result"))) }

    let settings: AgentLoopSettings =
        { contentLimits = contentLimits
          viewLimits = viewLimits
          workLimits = workLimits
          decisionBlocker = None
          modelAttemptTimeout = TimeSpan.FromMinutes 1.0
          operationAttemptTimeout = TimeSpan.FromMinutes 1.0
          clock = fun () -> 3L
          buildContext = buildContext store
          model =
            { adapter = "model"
              decide = fun _ _ _ -> Task.FromResult(AgentModelResult.Refused [||]) }
          resolveEffect = fun _ -> Some handler }

    match
        AgentLoop.advance settings store CancellationToken.None
        |> _.GetAwaiter().GetResult()
    with
    | Error AgentLoopFailure.InvalidAdapter -> ()
    | result -> failtestf "expected an adapter failure, got %A" result

    Expect.equal calls 0 "an invalid handler identity cannot reach external IO"
    Expect.isEmpty (AgentStore.attemptsByOperation store operation.id |> requireOk "attempts") "no attempt starts"

    Expect.equal
        (AgentStore.readOperation store operation.id |> requireOk "operation" |> _.state)
        OperationState.Ready
        "the durable operation remains ready for corrected configuration"

let ``recovery retries only a safe model operation`` () =
    let path = directory ()

    do
        use store = createStoreAt path initialState [ thread ]

        let request =
            buildContext store initialState trigger
            |> requireOk "context"
            |> storedRequest 0L

        AgentStore.appendEvent
            store
            { id = EventId.toText eventId
              position = 1L
              threadId = ThreadId.toText threadId
              kind = EventKind.Input
              source = Codec.encode source
              payloadDigest = PayloadDigest.compute (Codec.encode trigger)
              payload = Codec.encode trigger
              detailAvailable = true
              state = EventState.Ready
              historyPosition = None
              createdAt = 2L }
        |> requireOk "append event"

        let operation: OperationRow =
            { id = "model-recovery"
              position = 1L
              threadId = ThreadId.toText threadId
              eventId = EventId.toText eventId
              subjectId = None
              parentId = None
              parentPosition = None
              kind = OperationKind.Model
              payload = Codec.encode request
              detailAvailable = true
              state = OperationState.Ready
              dueAt = None
              createdAt = 3L
              updatedAt = 3L }

        AgentStore.beginModel store (EventId.toText eventId) operation
        |> requireOk "begin model"

        AgentStore.startAttempt
            store
            { operationId = operation.id
              number = 1L
              adapter = "fake-model"
              policy = AttemptPolicy.Repeatable
              state = AttemptState.Running
              startedAt = 4L
              completedAt = None }
        |> requireOk "start interrupted attempt"

    use reopened = AgentStore.openExisting path |> requireOk "reopen"
    let mutable calls = 0
    let mutable now = 10L

    let decision =
        Decision.tryCreate { maxEffects = 1 } [ Effect.ReplaceProfile(content "recovered profile") ]
        |> requireOk "decision"

    let settings: AgentLoopSettings =
        { contentLimits = contentLimits
          viewLimits = viewLimits
          workLimits = workLimits
          decisionBlocker = None
          modelAttemptTimeout = TimeSpan.FromMinutes 1.0
          operationAttemptTimeout = TimeSpan.FromMinutes 1.0
          clock =
            fun () ->
                now <- now + 1L
                now
          buildContext = buildContext reopened
          model =
            { adapter = "fake-model"
              decide =
                fun operationId _ _ ->
                    task {
                        calls <- calls + 1
                        Expect.equal operationId "model-recovery" "recovery keeps the stable operation identity"
                        return AgentModelResult.Decided(decision, [| 7uy |])
                    } }
          resolveEffect = fun _ -> None }

    Expect.equal
        (AgentLoop.recover
            settings.contentLimits
            settings.clock
            settings.operationAttemptTimeout
            settings.resolveEffect
            reopened
            CancellationToken.None
         |> _.GetAwaiter().GetResult()
         |> requireOk "recover")
        1
        "one interrupted attempt is recovered"

    Expect.equal
        (AgentStore.readOperation reopened "model-recovery"
         |> requireOk "operation"
         |> _.state)
        OperationState.Ready
        "a read-only model operation is safe to retry"

    Expect.equal
        (AgentStore.attemptsByOperation reopened "model-recovery"
         |> requireOk "attempts"
         |> List.map _.state)
        [ AttemptState.Unknown ]
        "the lost attempt remains explicitly unknown"

    AgentLoop.advance settings reopened CancellationToken.None
    |> fun pending -> pending.GetAwaiter().GetResult()
    |> requireOk "retry"
    |> ignore

    Expect.equal calls 1 "recovery performs one new model attempt"

    Expect.equal
        (AgentStore.attemptsByOperation reopened "model-recovery"
         |> requireOk "settled attempts"
         |> List.map _.state)
        [ AttemptState.Unknown; AttemptState.Returned ]
        "the retry does not rewrite the earlier unknown outcome"

let ``a safe model retries an immediately unknown result`` () =
    use store = createStore initialState [ thread ]

    AgentStore.appendEvent
        store
        { id = EventId.toText eventId
          position = 1L
          threadId = ThreadId.toText threadId
          kind = EventKind.Input
          source = Codec.encode source
          payloadDigest = PayloadDigest.compute (Codec.encode trigger)
          payload = Codec.encode trigger
          detailAvailable = true
          state = EventState.Ready
          historyPosition = None
          createdAt = 2L }
    |> requireOk "append event"

    let decision =
        Decision.tryCreate { maxEffects = 1 } [ Effect.ReplaceProfile(content "retried profile") ]
        |> requireOk "decision"

    let mutable calls = 0
    let operationIds = ResizeArray<string>()
    let mutable now = 10L

    let settings: AgentLoopSettings =
        { contentLimits = contentLimits
          viewLimits = viewLimits
          workLimits = workLimits
          decisionBlocker = None
          modelAttemptTimeout = TimeSpan.FromMinutes 1.0
          operationAttemptTimeout = TimeSpan.FromMinutes 1.0
          clock =
            fun () ->
                now <- now + 1L
                now
          buildContext = buildContext store
          model =
            { adapter = "safe-model"
              decide =
                fun operationId _ _ ->
                    task {
                        calls <- calls + 1
                        operationIds.Add operationId

                        if calls = 1 then
                            return AgentModelResult.Unknown [| 1uy |]
                        else
                            return AgentModelResult.Decided(decision, [| 2uy |])
                    } }
          resolveEffect = fun _ -> None }

    AgentLoop.advance settings store CancellationToken.None
    |> fun pending -> pending.GetAwaiter().GetResult()
    |> requireOk "unknown attempt"
    |> ignore

    let modelOperation =
        AgentStore.nextReadyOperation store
        |> requireOk "ready retry"
        |> Option.defaultWith (fun () -> failtest "the safe model operation was stranded")

    Expect.equal modelOperation.kind OperationKind.Model "the model operation is ready for retry"

    AgentLoop.advance settings store CancellationToken.None
    |> fun pending -> pending.GetAwaiter().GetResult()
    |> requireOk "retry"
    |> ignore

    Expect.equal calls 2 "the next loop step retries the model"
    Expect.sequenceEqual operationIds [ modelOperation.id; modelOperation.id ] "the retry keeps one operation identity"

    Expect.equal
        (AgentStore.attemptsByOperation store modelOperation.id
         |> requireOk "attempts"
         |> List.map _.state)
        [ AttemptState.Unknown; AttemptState.Returned ]
        "the observation history distinguishes the lost attempt from its successful retry"

let ``a stale model retry rebuilds context before provider IO`` () =
    use store = createStore initialState [ thread ]

    AgentStore.appendEvent
        store
        { id = EventId.toText eventId
          position = 1L
          threadId = ThreadId.toText threadId
          kind = EventKind.Input
          source = Codec.encode source
          payloadDigest = PayloadDigest.compute (Codec.encode trigger)
          payload = Codec.encode trigger
          detailAvailable = true
          state = EventState.Ready
          historyPosition = None
          createdAt = 2L }
    |> requireOk "append event"

    let decision = Decision.tryCreate { maxEffects = 1 } [] |> requireOk "decision"
    let profiles = ResizeArray<StateContent>()

    let model: AgentModel =
        { adapter = "stale-retry-model"
          decide =
            fun _ context _ ->
                profiles.Add(context |> ModelContext.profile |> Profile.content)

                if profiles.Count = 1 then
                    Task.FromResult(AgentModelResult.Unknown [| 1uy |])
                else
                    Task.FromResult(AgentModelResult.Decided(decision, [| 2uy |])) }

    let settings: AgentLoopSettings =
        { contentLimits = contentLimits
          viewLimits = viewLimits
          workLimits = workLimits
          decisionBlocker = None
          modelAttemptTimeout = TimeSpan.FromMinutes 1.0
          operationAttemptTimeout = TimeSpan.FromMinutes 1.0
          clock = fun () -> 10L
          buildContext = buildContext store
          model = model
          resolveEffect = fun _ -> None }

    Expect.equal
        (AgentLoop.advanceThread settings store threadId CancellationToken.None
         |> _.GetAwaiter().GetResult()
         |> requireOk "unknown attempt")
        AgentLoopStep.RetryLater
        "the unknown attempt leaves one durable model request"

    let oldModel =
        AgentStore.nextReadyOperation store
        |> requireOk "ready model"
        |> Option.defaultWith (fun () -> failtest "the model retry disappeared")

    let stateRow = AgentStore.readState store |> requireOk "state row"
    let state = stateRow.payload |> Codec.decode<AgentState> |> requireOk "state"

    let changedViews =
        CurrentViews.tryCreate viewLimits (Profile.create (content "changed profile")) [] []
        |> requireOk "changed views"

    AgentStore.updateState store stateRow.revision (Codec.encode (AgentState.withViews changedViews state)) 11L
    |> requireOk "change shared state"

    Expect.equal
        (AgentLoop.advanceThread settings store threadId CancellationToken.None
         |> _.GetAwaiter().GetResult()
         |> requireOk "discard stale model")
        AgentLoopStep.RetryLater
        "the stale request is discarded without another provider call"

    Expect.equal profiles.Count 1 "old context never reaches the provider again"

    Expect.equal
        (AgentStore.readOperation store oldModel.id |> requireOk "old model" |> _.state)
        OperationState.Settled
        "the stale model operation is closed"

    Expect.equal
        (AgentLoop.advanceThread settings store threadId CancellationToken.None
         |> _.GetAwaiter().GetResult()
         |> requireOk "fresh model")
        AgentLoopStep.EventProcessed
        "the event is reconsidered from current state"

    Expect.sequenceEqual
        profiles
        [ initialViews |> CurrentViews.profile |> Profile.content
          changedViews |> CurrentViews.profile |> Profile.content ]
        "the new provider call receives the rebuilt context"

let ``recovery preserves uncertainty until adapter reconciliation`` () =
    use store = createStore initialState [ thread ]

    let effect = Effect.CallTool(ToolRequest.create toolContract (content "query"))

    AgentStore.appendEvent
        store
        { id = EventId.toText eventId
          position = 1L
          threadId = ThreadId.toText threadId
          kind = EventKind.Input
          source = Codec.encode source
          payloadDigest = PayloadDigest.compute (Codec.encode trigger)
          payload = Codec.encode trigger
          detailAvailable = true
          state = EventState.Settled
          historyPosition = None
          createdAt = 1L }
    |> requireOk "append event"

    let model: OperationRow =
        { id = "unsafe-model"
          position = 1L
          threadId = ThreadId.toText threadId
          eventId = EventId.toText eventId
          subjectId = None
          parentId = None
          parentPosition = None
          kind = OperationKind.Model
          payload = [||]
          detailAvailable = true
          state = OperationState.Settled
          dueAt = None
          createdAt = 1L
          updatedAt = 1L }

    AgentStore.appendOperation store model |> requireOk "append model"

    let operation: OperationRow =
        { id = "unsafe-effect"
          position = 2L
          threadId = ThreadId.toText threadId
          eventId = EventId.toText eventId
          subjectId = None
          parentId = Some model.id
          parentPosition = Some 0L
          kind = OperationKind.CallTool
          payload = Codec.encode effect
          detailAvailable = true
          state = OperationState.Ready
          dueAt = None
          createdAt = 2L
          updatedAt = 2L }

    AgentStore.appendOperation store operation |> requireOk "append effect"

    AgentStore.startAttempt
        store
        { operationId = operation.id
          number = 1L
          adapter = "unsafe-tool"
          policy = AttemptPolicy.AtMostOnce
          state = AttemptState.Running
          startedAt = 3L
          completedAt = None }
    |> requireOk "start interrupted effect"

    let mutable now = 10L

    let unsafeHandler: EffectHandler =
        { adapter = "unsafe-tool"
          policy = AttemptPolicy.AtMostOnce
          recover = None
          execute = fun _ _ _ -> failtest "generic recovery must not repeat the unsafe tool" }

    let settings: AgentLoopSettings =
        { contentLimits = contentLimits
          viewLimits = viewLimits
          workLimits = workLimits
          decisionBlocker = None
          modelAttemptTimeout = TimeSpan.FromMinutes 1.0
          operationAttemptTimeout = TimeSpan.FromMinutes 1.0
          clock =
            fun () ->
                now <- now + 1L
                now
          buildContext = buildContext store
          model =
            { adapter = "unused-model"
              decide = fun _ _ _ -> failtest "recovery must not invoke the model" }
          resolveEffect = fun _ -> Some unsafeHandler }

    Expect.equal
        (AgentLoop.recover
            settings.contentLimits
            settings.clock
            settings.operationAttemptTimeout
            settings.resolveEffect
            store
            CancellationToken.None
         |> _.GetAwaiter().GetResult()
         |> requireOk "recover")
        1
        "one interrupted attempt is recovered"

    Expect.equal
        (AgentStore.readOperation store operation.id |> requireOk "operation" |> _.state)
        OperationState.Uncertain
        "unsafe external work is not repeated without evidence"

    Expect.isSome
        (AgentStore.nextReadyEvent store |> requireOk "recovery event")
        "the unknown outcome becomes an event for later judgment"

    let never =
        TaskCompletionSource<EffectResult option>(TaskCreationOptions.RunContinuationsAsynchronously)

    let timedReconciliation =
        { unsafeHandler with
            recover = Some(fun _ _ _ -> never.Task) }

    let elapsed = Diagnostics.Stopwatch.StartNew()

    Expect.equal
        (AgentLoop.recover
            settings.contentLimits
            settings.clock
            (TimeSpan.FromMilliseconds 20.0)
            (fun _ -> Some timedReconciliation)
            store
            CancellationToken.None
         |> _.GetAwaiter().GetResult()
         |> requireOk "timed reconciliation")
        0
        "a timed-out query does not invent a reconciliation"

    Expect.isLessThan
        elapsed.Elapsed
        (TimeSpan.FromSeconds 1.0)
        "reconciliation is bounded when the adapter ignores cancellation"

    Expect.equal
        (AgentStore.readOperation store operation.id
         |> requireOk "still uncertain"
         |> _.state)
        OperationState.Uncertain
        "a timed-out query preserves the uncertain operation"

    let mutable reconciliationCalls = 0

    let reconciliationHandler =
        { unsafeHandler with
            recover =
                Some(fun _ _ _ ->
                    reconciliationCalls <- reconciliationCalls + 1
                    Task.FromResult(Some(EffectResult.Returned(Some(content "confirmed result"))))) }

    Expect.equal
        (AgentLoop.recover
            settings.contentLimits
            settings.clock
            settings.operationAttemptTimeout
            (fun _ -> Some reconciliationHandler)
            store
            CancellationToken.None
         |> _.GetAwaiter().GetResult()
         |> requireOk "reconcile")
        1
        "one uncertain operation is reconciled"

    Expect.equal reconciliationCalls 1 "recovery queries the adapter without invoking the original effect"

    Expect.equal
        (AgentStore.readOperation store operation.id
         |> requireOk "reconciled operation"
         |> _.state)
        OperationState.Settled
        "confirmed evidence settles the uncertain operation"

    Expect.equal
        (AgentStore.attemptsByOperation store operation.id
         |> requireOk "reconciled attempts"
         |> List.map _.state)
        [ AttemptState.Unknown ]
        "reconciliation does not rewrite or repeat the uncertain invocation"

let ``a due reminder becomes an ordinary event`` () =
    use store = createStore initialState [ thread ]

    AgentStore.appendEvent
        store
        { id = EventId.toText eventId
          position = 1L
          threadId = ThreadId.toText threadId
          kind = EventKind.Input
          source = Codec.encode source
          payloadDigest = PayloadDigest.compute (Codec.encode trigger)
          payload = Codec.encode trigger
          detailAvailable = true
          state = EventState.Ready
          historyPosition = None
          createdAt = 2L }
    |> requireOk "append event"

    let decision =
        Decision.tryCreate
            { maxEffects = 1 }
            [ Effect.ScheduleReminder(ReminderScheduleRequest.Absolute(Instant 50L), content "wake up") ]
        |> requireOk "reminder decision"

    let mutable now = 10L

    let settings: AgentLoopSettings =
        { contentLimits = contentLimits
          viewLimits = viewLimits
          workLimits = workLimits
          decisionBlocker = None
          modelAttemptTimeout = TimeSpan.FromMinutes 1.0
          operationAttemptTimeout = TimeSpan.FromMinutes 1.0
          clock =
            fun () ->
                now <- now + 1L
                now
          buildContext = buildContext store
          model =
            { adapter = "fake-model"
              decide = fun _ _ _ -> task { return AgentModelResult.Decided(decision, [| 1uy |]) } }
          resolveEffect = fun _ -> None }

    AgentLoop.advance settings store CancellationToken.None
    |> fun pending -> pending.GetAwaiter().GetResult()
    |> requireOk "schedule"
    |> ignore

    let reminder =
        AgentStore.nextDueOperation store 50L
        |> requireOk "due reminder"
        |> Option.defaultWith (fun () -> failtest "the committed reminder is not waiting")

    now <- 50L

    AgentLoop.advance settings store CancellationToken.None
    |> fun pending -> pending.GetAwaiter().GetResult()
    |> requireOk "deliver reminder"
    |> ignore

    Expect.equal
        (AgentStore.readOperation store reminder.id |> requireOk "reminder" |> _.state)
        OperationState.Settled
        "a one-time reminder settles when its event is admitted"

    let reminderEvent =
        AgentStore.nextReadyEvent store
        |> requireOk "reminder event"
        |> Option.defaultWith (fun () -> failtest "the reminder event is missing")
        |> _.payload
        |> Codec.decode<AgentEvent>
        |> requireOk "decode reminder event"

    Expect.equal (AgentEvent.kind reminderEvent) EventKind.Reminder "the reminder re-enters the common event path"
    Expect.equal (AgentEvent.content reminderEvent) (content "wake up" |> StateContent.content) "content is exact"

let ``continuation and reminder cancellation commit with the decision`` () =
    use store = createStore initialState [ thread ]

    AgentStore.appendEvent
        store
        { id = EventId.toText eventId
          position = 1L
          threadId = ThreadId.toText threadId
          kind = EventKind.Input
          source = Codec.encode source
          payloadDigest = PayloadDigest.compute (Codec.encode trigger)
          payload = Codec.encode trigger
          detailAvailable = true
          state = EventState.Ready
          historyPosition = None
          createdAt = 2L }
    |> requireOk "append event"

    let first =
        Decision.tryCreate
            { maxEffects = 2 }
            [ Effect.ScheduleReminder(ReminderScheduleRequest.Absolute(Instant 1_000L), content "later")
              Effect.Continue(content "cancel it") ]
        |> requireOk "first decision"

    let mutable call = 0
    let mutable reminderId: ReminderId option = None
    let mutable now = 10L

    let model: AgentModel =
        { adapter = "fake-model"
          decide =
            fun _ _ _ ->
                task {
                    call <- call + 1

                    if call = 1 then
                        return AgentModelResult.Decided(first, [| 1uy |])
                    else
                        let target =
                            reminderId
                            |> Option.defaultWith (fun () -> failtest "reminder identity is missing")

                        let cancel =
                            Decision.tryCreate { maxEffects = 1 } [ Effect.CancelReminder target ]
                            |> requireOk "cancel decision"

                        return AgentModelResult.Decided(cancel, [| 2uy |])
                } }

    let settings: AgentLoopSettings =
        { contentLimits = contentLimits
          viewLimits = viewLimits
          workLimits = workLimits
          decisionBlocker = None
          modelAttemptTimeout = TimeSpan.FromMinutes 1.0
          operationAttemptTimeout = TimeSpan.FromMinutes 1.0
          clock =
            fun () ->
                now <- now + 1L
                now
          buildContext = buildContext store
          model = model
          resolveEffect = fun _ -> None }

    AgentLoop.advance settings store CancellationToken.None
    |> fun pending -> pending.GetAwaiter().GetResult()
    |> requireOk "first decision"
    |> ignore

    let reminder =
        AgentStore.nextDueOperation store 1_000L
        |> requireOk "waiting reminder"
        |> Option.defaultWith (fun () -> failtest "the reminder was not stored")

    reminderId <-
        reminder.subjectId
        |> Option.defaultWith (fun () -> failtest "reminder subject is missing")
        |> ReminderId.tryParse
        |> requireOk "reminder identity"
        |> Some

    AgentLoop.advance settings store CancellationToken.None
    |> fun pending -> pending.GetAwaiter().GetResult()
    |> requireOk "continuation decision"
    |> ignore

    Expect.equal call 2 "the continuation is processed by the same model loop"

    Expect.equal
        (AgentStore.readOperation store reminder.id
         |> requireOk "canceled reminder"
         |> _.state)
        OperationState.Settled
        "cancellation settles the target in the decision transaction"

    Expect.isNone (AgentStore.nextDueOperation store 2_000L |> requireOk "due work") "canceled work is not due"

let ``missing reminder cancellation is refused without a partial commit`` () =
    use store = createStore initialState [ thread ]

    AgentStore.appendEvent
        store
        { id = EventId.toText eventId
          position = 1L
          threadId = ThreadId.toText threadId
          kind = EventKind.Input
          source = Codec.encode source
          payloadDigest = PayloadDigest.compute (Codec.encode trigger)
          payload = Codec.encode trigger
          detailAvailable = true
          state = EventState.Ready
          historyPosition = None
          createdAt = 2L }
    |> requireOk "append event"

    let missing =
        ReminderId.derive [ "missing-reminder" ] |> requireOk "missing reminder id"

    let decision =
        Decision.tryCreate { maxEffects = 1 } [ Effect.CancelReminder missing ]
        |> requireOk "cancel decision"

    let settings: AgentLoopSettings =
        { contentLimits = contentLimits
          viewLimits = viewLimits
          workLimits = workLimits
          decisionBlocker = None
          modelAttemptTimeout = TimeSpan.FromMinutes 1.0
          operationAttemptTimeout = TimeSpan.FromMinutes 1.0
          clock = fun () -> 3L
          buildContext = buildContext store
          model =
            { adapter = "model"
              decide = fun _ _ _ -> Task.FromResult(AgentModelResult.Decided(decision, [||])) }
          resolveEffect = fun _ -> None }

    Expect.equal
        (AgentLoop.advance settings store CancellationToken.None
         |> _.GetAwaiter().GetResult()
         |> requireOk "cancel step")
        AgentLoopStep.RetryLater
        "an invalid cancellation is a refused decision"

    Expect.isSome (AgentStore.nextReadyEvent store |> requireOk "ready event") "the triggering event remains ready"

    let currentThread =
        AgentSession.readThread threadId store
        |> requireOk "thread"
        |> Option.defaultWith (fun () -> failtest "thread disappeared")

    Expect.equal (ThreadContext.turn currentThread) 0L "thread did not advance"

let ``unresolvable reminder schedule is refused without stranding the model attempt`` () =
    use store = createStore initialState [ thread ]

    AgentStore.appendEvent
        store
        { id = EventId.toText eventId
          position = 1L
          threadId = ThreadId.toText threadId
          kind = EventKind.Input
          source = Codec.encode source
          payloadDigest = PayloadDigest.compute (Codec.encode trigger)
          payload = Codec.encode trigger
          detailAvailable = true
          state = EventState.Ready
          historyPosition = None
          createdAt = 2L }
    |> requireOk "append event"

    let decision =
        Decision.tryCreate
            { maxEffects = 1 }
            [ Effect.ScheduleReminder(ReminderScheduleRequest.Relative Int64.MaxValue, content "later") ]
        |> requireOk "reminder decision"

    let settings: AgentLoopSettings =
        { contentLimits = contentLimits
          viewLimits = viewLimits
          workLimits = workLimits
          decisionBlocker = None
          modelAttemptTimeout = TimeSpan.FromMinutes 1.0
          operationAttemptTimeout = TimeSpan.FromMinutes 1.0
          clock = fun () -> 3L
          buildContext = buildContext store
          model =
            { adapter = "model"
              decide = fun _ _ _ -> Task.FromResult(AgentModelResult.Decided(decision, [||])) }
          resolveEffect = fun _ -> None }

    Expect.equal
        (AgentLoop.advance settings store CancellationToken.None
         |> _.GetAwaiter().GetResult()
         |> requireOk "schedule step")
        AgentLoopStep.RetryLater
        "an unresolvable schedule is a refused decision"

    Expect.isSome (AgentStore.nextReadyEvent store |> requireOk "ready event") "the triggering event remains ready"

    Expect.isNone
        (AgentStore.nextReadyOperation store |> requireOk "ready operation")
        "no child operation was committed"

    use connection =
        new SqliteConnection("Data Source=" + AgentStore.databasePath store)

    connection.Open()
    use command = connection.CreateCommand()
    command.CommandText <- "SELECT COUNT(*) FROM attempts WHERE state = 'running';"
    Expect.equal (command.ExecuteScalar() |> Convert.ToInt64) 0L "the model attempt is settled"

let ``model attempt deadline records an unknown retryable attempt`` () =
    use store = createStore initialState [ thread ]

    AgentStore.appendEvent
        store
        { id = EventId.toText eventId
          position = 1L
          threadId = ThreadId.toText threadId
          kind = EventKind.Input
          source = Codec.encode source
          payloadDigest = PayloadDigest.compute (Codec.encode trigger)
          payload = Codec.encode trigger
          detailAvailable = true
          state = EventState.Ready
          historyPosition = None
          createdAt = 2L }
    |> requireOk "append event"

    let mutable now = 10L

    let never =
        TaskCompletionSource<AgentModelResult>(TaskCreationOptions.RunContinuationsAsynchronously)

    let settings: AgentLoopSettings =
        { contentLimits = contentLimits
          viewLimits = viewLimits
          workLimits = workLimits
          decisionBlocker = None
          modelAttemptTimeout = TimeSpan.FromMilliseconds 20.0
          operationAttemptTimeout = TimeSpan.FromMilliseconds 20.0
          clock =
            fun () ->
                now <- now + 1L
                now
          buildContext = buildContext store
          model =
            { adapter = "slow-model"
              decide = fun _ _ _ -> never.Task }
          resolveEffect = fun _ -> None }

    let elapsed = Diagnostics.Stopwatch.StartNew()

    Expect.equal
        (AgentLoop.advance settings store CancellationToken.None
         |> fun pending -> pending.GetAwaiter().GetResult()
         |> requireOk "timed model step")
        AgentLoopStep.RetryLater
        "the deadline ends the current drain"

    Expect.isLessThan
        elapsed.Elapsed
        (TimeSpan.FromSeconds 1.0)
        "the runtime bounds an adapter that ignores cancellation"

    let operation =
        AgentStore.nextReadyOperation store
        |> requireOk "ready model operation"
        |> Option.defaultWith (fun () -> failtest "timed model operation was not retained")

    Expect.equal operation.kind OperationKind.Model "the same model operation remains ready"

    Expect.equal
        (AgentStore.attemptsByOperation store operation.id
         |> requireOk "model attempts"
         |> List.map _.state)
        [ AttemptState.Unknown ]
        "the interrupted attempt is recorded as unknown"

let ``a decision cannot exceed active operation capacity`` () =
    use store = createStore initialState [ thread ]

    let existingEvent =
        { id = "capacity-existing-event"
          position = 1L
          threadId = ThreadId.toText threadId
          kind = EventKind.Input
          source = Codec.encode source
          payloadDigest = PayloadDigest.compute (Codec.encode trigger)
          payload = Codec.encode trigger
          detailAvailable = true
          state = EventState.Settled
          historyPosition = None
          createdAt = 1L }

    AgentStore.appendEvent store existingEvent |> requireOk "existing event"

    let existingModel: OperationRow =
        { id = "capacity-existing-model"
          position = 2L
          threadId = ThreadId.toText threadId
          eventId = existingEvent.id
          subjectId = None
          parentId = None
          parentPosition = None
          kind = OperationKind.Model
          payload = [||]
          detailAvailable = true
          state = OperationState.Settled
          dueAt = None
          createdAt = 1L
          updatedAt = 1L }

    AgentStore.appendOperation store existingModel |> requireOk "existing model"

    AgentStore.appendOperation
        store
        { id = "capacity-existing-operation"
          position = 3L
          threadId = ThreadId.toText threadId
          eventId = existingEvent.id
          subjectId = None
          parentId = Some existingModel.id
          parentPosition = Some 0L
          kind = OperationKind.CallTool
          payload = Codec.encode (Effect.CallTool(ToolRequest.create toolContract (content "existing")))
          detailAvailable = true
          state = OperationState.Ready
          dueAt = None
          createdAt = 1L
          updatedAt = 1L }
    |> requireOk "existing operation"

    AgentStore.appendEvent
        store
        { id = EventId.toText eventId
          position = 4L
          threadId = ThreadId.toText threadId
          kind = EventKind.Input
          source = Codec.encode source
          payloadDigest = PayloadDigest.compute (Codec.encode trigger)
          payload = Codec.encode trigger
          detailAvailable = true
          state = EventState.Ready
          historyPosition = None
          createdAt = 2L }
    |> requireOk "input event"

    let decision =
        Decision.tryCreate { maxEffects = 1 } [ Effect.CallTool(ToolRequest.create toolContract (content "new")) ]
        |> requireOk "decision"

    let handler: EffectHandler =
        { adapter = "unused-tool"
          policy = AttemptPolicy.AtMostOnce
          recover = None
          execute = fun _ _ _ -> failtest "capacity is checked before tool IO" }

    let mutable now = 10L

    let settings: AgentLoopSettings =
        { contentLimits = contentLimits
          viewLimits = viewLimits
          workLimits = AgentWorkLimits.tryCreate 16 1 1 |> requireOk "capacity limits"
          decisionBlocker = None
          modelAttemptTimeout = TimeSpan.FromMinutes 1.0
          operationAttemptTimeout = TimeSpan.FromMinutes 1.0
          clock =
            fun () ->
                now <- now + 1L
                now
          buildContext = buildContext store
          model =
            { adapter = "capacity-model"
              decide = fun _ _ _ -> Task.FromResult(AgentModelResult.Decided(decision, [||])) }
          resolveEffect = fun _ -> Some handler }

    Expect.equal
        (AgentLoop.advance settings store CancellationToken.None
         |> fun pending -> pending.GetAwaiter().GetResult()
         |> requireOk "capacity step")
        AgentLoopStep.RetryLater
        "the model decision is refused without committing its new operation"

    Expect.equal
        (AgentStore.readEvent store (EventId.toText eventId)
         |> requireOk "input event"
         |> _.state)
        EventState.Ready
        "the input remains available for a later decision"

    use connection =
        new SqliteConnection("Data Source=" + AgentStore.databasePath store)

    connection.Open()
    use command = connection.CreateCommand()
    command.CommandText <- "SELECT COUNT(*) FROM operations WHERE event_id = @event_id AND kind = 'call_tool';"
    command.Parameters.AddWithValue("@event_id", EventId.toText eventId) |> ignore
    Expect.equal (command.ExecuteScalar() |> Convert.ToInt64) 0L "no partial child operation was committed"

let ``operation attempt deadline records an unknown at-most-once attempt`` () =
    use store = createStore initialState [ thread ]

    let effect = Effect.CallTool(ToolRequest.create toolContract (content "query"))

    AgentStore.appendEvent
        store
        { id = EventId.toText eventId
          position = 1L
          threadId = ThreadId.toText threadId
          kind = EventKind.Input
          source = Codec.encode source
          payloadDigest = PayloadDigest.compute (Codec.encode trigger)
          payload = Codec.encode trigger
          detailAvailable = true
          state = EventState.Settled
          historyPosition = None
          createdAt = 1L }
    |> requireOk "append event"

    let model: OperationRow =
        { id = "timed-effect-model"
          position = 2L
          threadId = ThreadId.toText threadId
          eventId = EventId.toText eventId
          subjectId = None
          parentId = None
          parentPosition = None
          kind = OperationKind.Model
          payload = [||]
          detailAvailable = true
          state = OperationState.Settled
          dueAt = None
          createdAt = 2L
          updatedAt = 2L }

    AgentStore.appendOperation store model |> requireOk "append model"

    let operation: OperationRow =
        { id = "timed-effect"
          position = 3L
          threadId = ThreadId.toText threadId
          eventId = EventId.toText eventId
          subjectId = None
          parentId = Some model.id
          parentPosition = Some 0L
          kind = OperationKind.CallTool
          payload = Codec.encode effect
          detailAvailable = true
          state = OperationState.Ready
          dueAt = None
          createdAt = 3L
          updatedAt = 3L }

    AgentStore.appendOperation store operation |> requireOk "append effect"

    let never =
        TaskCompletionSource<EffectResult>(TaskCreationOptions.RunContinuationsAsynchronously)

    let handler: EffectHandler =
        { adapter = "slow-tool"
          policy = AttemptPolicy.AtMostOnce
          recover = None
          execute = fun _ _ _ -> never.Task }

    let mutable now = 10L

    let settings: AgentLoopSettings =
        { contentLimits = contentLimits
          viewLimits = viewLimits
          workLimits = workLimits
          decisionBlocker = None
          modelAttemptTimeout = TimeSpan.FromMinutes 1.0
          operationAttemptTimeout = TimeSpan.FromMilliseconds 20.0
          clock =
            fun () ->
                now <- now + 1L
                now
          buildContext = buildContext store
          model =
            { adapter = "unused-model"
              decide = fun _ _ _ -> failtest "the operation step must not invoke the model" }
          resolveEffect = fun _ -> Some handler }

    let elapsed = Diagnostics.Stopwatch.StartNew()

    Expect.equal
        (AgentLoop.advance settings store CancellationToken.None
         |> fun pending -> pending.GetAwaiter().GetResult()
         |> requireOk "timed operation step")
        AgentLoopStep.OperationProcessed
        "the deadline completes the current operation step"

    Expect.isLessThan elapsed.Elapsed (TimeSpan.FromSeconds 1.0) "the runtime bounds a tool that ignores cancellation"

    Expect.equal
        (AgentStore.readOperation store operation.id
         |> requireOk "timed operation"
         |> _.state)
        OperationState.Uncertain
        "an at-most-once timeout preserves uncertainty instead of repeating the call"

    Expect.equal
        (AgentStore.attemptsByOperation store operation.id
         |> requireOk "timed attempts"
         |> List.map _.state)
        [ AttemptState.Unknown ]
        "the interrupted tool attempt is recorded as unknown"

    Expect.isSome
        (AgentStore.nextReadyEvent store |> requireOk "timeout event")
        "the unknown outcome becomes ordinary agent input"

let ``a global loop can exclude scratch threads`` () =
    let childId =
        ThreadId.derive [ "agent-loop-child-thread" ] |> requireOk "child thread id"

    let childThread =
        ThreadContext.tryCreate childId 0L (nonBlank "/scratch")
        |> requireOk "child thread"

    let state = AgentState.create agentId threadId initialViews

    use store = createStore state [ thread; childThread ]

    let append id position eventThread message =
        let id = EventId.derive [ id ] |> requireOk "event id"

        let admitted =
            AgentEvent.tryAdmit contentLimits id eventThread source EventKind.Input [ AgentContent.Text(exact message) ]
            |> requireOk "event"

        AgentStore.appendEvent
            store
            { id = EventId.toText id
              position = position
              threadId = ThreadId.toText eventThread
              kind = EventKind.Input
              source = Codec.encode source
              payloadDigest = PayloadDigest.compute (Codec.encode admitted)
              payload = Codec.encode admitted
              detailAvailable = true
              state = EventState.Ready
              historyPosition = None
              createdAt = position }
        |> requireOk "append event"

        id

    let childEventId = append "excluded-child-event" 1L childId "child work"
    let parentEventId = append "included-parent-event" 2L threadId "parent work"
    let mutable modelThreads = []

    let decision =
        Decision.tryCreate { maxEffects = 1 } [] |> requireOk "empty decision"

    let settings: AgentLoopSettings =
        { contentLimits = contentLimits
          viewLimits = viewLimits
          workLimits = workLimits
          decisionBlocker = None
          modelAttemptTimeout = TimeSpan.FromMinutes 1.0
          operationAttemptTimeout = TimeSpan.FromMinutes 1.0
          clock = fun () -> 10L
          buildContext = buildContext store
          model =
            { adapter = "model"
              decide =
                fun _ context _ ->
                    modelThreads <- AgentEvent.thread (ModelContext.event context) :: modelThreads
                    Task.FromResult(AgentModelResult.Decided(decision, [||])) }
          resolveEffect = fun _ -> None }

    Expect.equal
        (AgentLoop.advanceExcludingThreads settings store [ ThreadId.toText childId ] CancellationToken.None
         |> _.GetAwaiter().GetResult()
         |> requireOk "parent step")
        AgentLoopStep.EventProcessed
        "the global loop processes eligible work"

    Expect.equal modelThreads [ threadId ] "the main model receives only the parent thread"

    Expect.equal
        (AgentStore.readEvent store (EventId.toText childEventId)
         |> requireOk "child event"
         |> _.state)
        EventState.Ready
        "excluded child work remains available to its thread runner"

    Expect.equal
        (AgentStore.readEvent store (EventId.toText parentEventId)
         |> requireOk "parent event"
         |> _.state)
        EventState.Settled
        "eligible parent work completes normally"

let ``a durable blocker rejects a model decision in the commit transaction`` () =
    use store = createStore initialState [ thread ]

    AgentStore.appendEvent
        store
        { id = EventId.toText eventId
          position = 1L
          threadId = ThreadId.toText threadId
          kind = EventKind.Input
          source = Codec.encode source
          payloadDigest = PayloadDigest.compute (Codec.encode trigger)
          payload = Codec.encode trigger
          detailAvailable = true
          state = EventState.Ready
          historyPosition = None
          createdAt = 1L }
    |> requireOk "input event"

    let blockerId =
        EventId.derive [ "terminal-decision-blocker" ] |> requireOk "blocker id"

    AgentStore.appendEvent
        store
        { id = EventId.toText blockerId
          position = 2L
          threadId = ThreadId.toText threadId
          kind = EventKind.OperationChange
          source = Codec.encode source
          payloadDigest = PayloadDigest.compute [| 1uy |]
          payload = [| 1uy |]
          detailAvailable = true
          state = EventState.Settled
          historyPosition = None
          createdAt = 2L }
    |> requireOk "blocker event"

    let decision =
        Decision.tryCreate
            { maxEffects = 1 }
            [ Effect.CallTool(ToolRequest.create toolContract (content "must not commit")) ]
        |> requireOk "decision"

    let settings: AgentLoopSettings =
        { contentLimits = contentLimits
          viewLimits = viewLimits
          workLimits = workLimits
          decisionBlocker = Some blockerId
          modelAttemptTimeout = TimeSpan.FromMinutes 1.0
          operationAttemptTimeout = TimeSpan.FromMinutes 1.0
          clock = fun () -> 10L
          buildContext = buildContext store
          model =
            { adapter = "blocked-model"
              decide = fun _ _ _ -> Task.FromResult(AgentModelResult.Decided(decision, [||])) }
          resolveEffect = fun _ -> failtest "a blocked decision cannot execute effects" }

    Expect.equal
        (AgentLoop.advanceThread settings store threadId CancellationToken.None
         |> _.GetAwaiter().GetResult()
         |> requireOk "blocked step")
        AgentLoopStep.RetryLater
        "the stored blocker fences the decision before it commits"

    Expect.equal
        (AgentStore.readState store |> requireOk "state" |> _.revision)
        0L
        "a blocked decision does not advance typed state"

    Expect.equal
        (AgentStore.readEvent store (EventId.toText eventId)
         |> requireOk "input event"
         |> _.state)
        EventState.Ready
        "the unfinished event remains explicit for terminal cleanup"

    use connection =
        new SqliteConnection("Data Source=" + AgentStore.databasePath store)

    connection.Open()
    use command = connection.CreateCommand()
    command.CommandText <- "SELECT COUNT(*) FROM operations WHERE kind = 'call_tool';"
    Expect.equal (command.ExecuteScalar() |> Convert.ToInt64) 0L "no post-terminal effect was inserted"

let ``independent threads commit after overlapping model waits`` () =
    let secondThreadId =
        ThreadId.derive [ "parallel-second-thread" ] |> requireOk "second thread id"

    let secondThread =
        ThreadContext.tryCreate secondThreadId 0L (nonBlank "/second")
        |> requireOk "second thread"

    let state = AgentState.create agentId threadId initialViews

    use store = createStore state [ thread; secondThread ]

    let append name position eventThread =
        let id = EventId.derive [ name ] |> requireOk "event id"

        let admitted =
            AgentEvent.tryAdmit contentLimits id eventThread source EventKind.Input [ AgentContent.Text(exact name) ]
            |> requireOk "event"

        AgentStore.appendEvent
            store
            { id = EventId.toText id
              position = position
              threadId = ThreadId.toText eventThread
              kind = EventKind.Input
              source = Codec.encode source
              payloadDigest = PayloadDigest.compute (Codec.encode admitted)
              payload = Codec.encode admitted
              detailAvailable = true
              state = EventState.Ready
              historyPosition = None
              createdAt = position }
        |> requireOk "append event"

        id

    let firstEventId = append "parallel-first-event" 1L threadId
    let secondEventId = append "parallel-second-event" 2L secondThreadId

    let capabilities =
        EffectCapabilities.tryCreate 1 [ EffectCapability.Continue ]
        |> requireOk "capabilities"

    let contextFor current event =
        match AgentSession.readThreadVersion (AgentEvent.thread event) store with
        | Error failure -> Error(sprintf "%A" failure)
        | Ok None -> Error "event thread is missing"
        | Ok(Some(revision, currentThread)) ->
            let views = AgentState.views current

            Context.build
                1_000_000L
                (content "decide")
                (content "return effects")
                currentThread
                views
                event
                capabilities
                []
                0L
            |> Result.mapError (sprintf "%A")
            |> Result.map (fun context ->
                { context = context
                  views = views
                  threadRevision = revision
                  usesAgentViews = true })

    let decision =
        Decision.tryCreate { maxEffects = 1 } [] |> requireOk "empty decision"

    let bothEntered =
        TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

    let mutable modelCalls = 0

    let settings: AgentLoopSettings =
        { contentLimits = contentLimits
          viewLimits = viewLimits
          workLimits = workLimits
          decisionBlocker = None
          modelAttemptTimeout = TimeSpan.FromSeconds 2.0
          operationAttemptTimeout = TimeSpan.FromSeconds 2.0
          clock = fun () -> 10L
          buildContext = contextFor
          model =
            { adapter = "parallel-model"
              decide =
                fun _ _ _ ->
                    task {
                        if Interlocked.Increment(&modelCalls) = 2 then
                            bothEntered.TrySetResult() |> ignore

                        do! bothEntered.Task.WaitAsync(TimeSpan.FromSeconds 1.0)
                        return AgentModelResult.Decided(decision, [||])
                    } }
          resolveEffect = fun _ -> None }

    let first = AgentLoop.advanceThread settings store threadId CancellationToken.None

    let second =
        AgentLoop.advanceThread settings store secondThreadId CancellationToken.None

    let outcomes =
        Task.WhenAll([| first; second |]).WaitAsync(TimeSpan.FromSeconds 2.0).GetAwaiter().GetResult()
        |> Array.map (requireOk "parallel step")

    Expect.all
        outcomes
        ((=) AgentLoopStep.EventProcessed)
        "disjoint thread decisions commit without invalidating each other"

    Expect.equal modelCalls 2 "both model waits began before either decision completed"

    for id in [ firstEventId; secondEventId ] do
        Expect.equal
            (AgentStore.readEvent store (EventId.toText id)
             |> requireOk "settled parallel event"
             |> _.state)
            EventState.Settled
            "both thread events settle"

    Expect.equal
        (AgentStore.readState store |> requireOk "shared state" |> _.revision)
        0L
        "thread-only decisions do not revise shared agent state"

    for currentThread in [ threadId; secondThreadId ] do
        Expect.equal
            (AgentSession.readThreadVersion currentThread store
             |> requireOk "thread revision"
             |> Option.map fst)
            (Some 1L)
            "each decision advances only its own thread revision"


let ``an effect keeps the working directory from its committed model context`` () =
    use store = createStore initialState [ thread ]

    AgentStore.appendEvent
        store
        { id = EventId.toText eventId
          position = 1L
          threadId = ThreadId.toText threadId
          kind = EventKind.Input
          source = Codec.encode source
          payloadDigest = PayloadDigest.compute (Codec.encode trigger)
          payload = Codec.encode trigger
          detailAvailable = true
          state = EventState.Settled
          historyPosition = None
          createdAt = 2L }
    |> requireOk "append event"

    let model: OperationRow =
        { id = "working-directory-model"
          position = 2L
          threadId = ThreadId.toText threadId
          eventId = EventId.toText eventId
          subjectId = None
          parentId = None
          parentPosition = None
          kind = OperationKind.Model
          payload =
            buildContext store initialState trigger
            |> requireOk "context"
            |> storedRequest 0L
            |> Codec.encode
          detailAvailable = true
          state = OperationState.Settled
          dueAt = None
          createdAt = 3L
          updatedAt = 3L }

    AgentStore.appendOperation store model |> requireOk "append model"

    let effect: OperationRow =
        { id = "working-directory-effect"
          position = 3L
          threadId = ThreadId.toText threadId
          eventId = EventId.toText eventId
          subjectId = None
          parentId = Some model.id
          parentPosition = Some 0L
          kind = OperationKind.CallTool
          payload = Codec.encode (Effect.CallTool(ToolRequest.create toolContract (content "query")))
          detailAvailable = true
          state = OperationState.Ready
          dueAt = None
          createdAt = 4L
          updatedAt = 4L }

    AgentStore.appendOperation store effect |> requireOk "append effect"

    Expect.equal
        (AgentOperation.workingDirectory store effect.id
         |> requireOk "working directory"
         |> NonBlankText.text
         |> ExactText.value)
        "/workspace"
        "external IO uses the immutable context that authorized the effect"

let ``decisions validate retained references atomically`` () =
    let bytes = [| 1uy; 2uy; 3uy; 4uy |]
    let digest = ContentDigest.compute 4L bytes |> requireOk "content digest"

    let reference =
        ExactContentRef.tryCreate digest "application/octet-stream" 4L None
        |> requireOk "missing content reference"

    let referencedContent =
        StateContent.tryCreate contentLimits [ AgentContent.Reference reference ]
        |> requireOk "referenced content"

    let evidenceEffect evidenceReference =
        let evidence =
            Evidence.tryCreate 1 [ evidenceReference ] |> requireOk "missing evidence"

        Effect.CreateMemory(
            MemoryBody.create (content "unsupported claim") evidence MemoryKind.Note,
            MemoryPin.Unpinned
        )

    let cases =
        [ "retained content", true, Effect.ReplaceProfile referencedContent
          "missing content", false, Effect.ReplaceProfile referencedContent
          "event evidence",
          false,
          (EventId.derive [ "missing-evidence-event" ]
           |> requireOk "missing event"
           |> EvidenceRef.Event
           |> evidenceEffect)
          "history evidence",
          false,
          (OperationId.derive [ "missing-evidence-history" ]
           |> requireOk "missing history operation"
           |> HistoryId.ofOperation
           |> EvidenceRef.History
           |> evidenceEffect)
          "content evidence", false, EvidenceRef.Content digest |> evidenceEffect ]

    for label, retained, effect in cases do
        use store = createStore initialState [ thread ]

        if retained then
            Expect.equal
                (AgentContentStore.publish bytes.LongLength 1L store "application/octet-stream" bytes
                 |> requireOk "publish content")
                reference
                "publication retains the exact reference used by the decision"

        AgentStore.appendEvent
            store
            { id = EventId.toText eventId
              position = 1L
              threadId = ThreadId.toText threadId
              kind = EventKind.Input
              source = Codec.encode source
              payloadDigest = PayloadDigest.compute (Codec.encode trigger)
              payload = Codec.encode trigger
              detailAvailable = true
              state = EventState.Ready
              historyPosition = None
              createdAt = 2L }
        |> requireOk (label + " event")

        let decision =
            Decision.tryCreate { maxEffects = 1 } [ effect ]
            |> requireOk (label + " decision")

        let settings: AgentLoopSettings =
            { contentLimits = contentLimits
              viewLimits = viewLimits
              workLimits = workLimits
              decisionBlocker = None
              modelAttemptTimeout = TimeSpan.FromMinutes 1.0
              operationAttemptTimeout = TimeSpan.FromMinutes 1.0
              clock = fun () -> 3L
              buildContext = buildContext store
              model =
                { adapter = "reference-model"
                  decide = fun _ _ _ -> Task.FromResult(AgentModelResult.Decided(decision, [||])) }
              resolveEffect = fun _ -> None }

        Expect.equal
            (AgentLoop.advance settings store CancellationToken.None
             |> _.GetAwaiter().GetResult()
             |> requireOk (label + " step"))
            (if retained then
                 AgentLoopStep.EventProcessed
             else
                 AgentLoopStep.RetryLater)
            (label + " follows retained-reference availability")

        let retainedState =
            AgentStore.readState store
            |> requireOk (label + " state")
            |> _.payload
            |> Codec.decode<AgentState>
            |> requireOk (label + " state payload")

        if retained then
            Expect.equal
                (retainedState |> AgentState.views |> CurrentViews.profile |> Profile.content)
                referencedContent
                "a retained exact reference commits"
        else
            Expect.equal (AgentState.views retainedState) initialViews (label + " leaves current state unchanged")

let ``invalid adapter content becomes an unknown observation`` () =
    use store = createStore initialState [ thread ]

    AgentStore.appendEvent
        store
        { id = EventId.toText eventId
          position = 1L
          threadId = ThreadId.toText threadId
          kind = EventKind.Input
          source = Codec.encode source
          payloadDigest = PayloadDigest.compute (Codec.encode trigger)
          payload = Codec.encode trigger
          detailAvailable = true
          state = EventState.Ready
          historyPosition = None
          createdAt = 2L }
    |> requireOk "append event"

    let decision =
        Decision.tryCreate { maxEffects = 1 } [ Effect.CallTool(ToolRequest.create toolContract (content "query")) ]
        |> requireOk "tool decision"

    let digest = ContentDigest.compute 1L [| 42uy |] |> requireOk "missing digest"

    let invalidResult =
        ExactContentRef.tryCreate digest "application/octet-stream" 1L None
        |> requireOk "missing reference"
        |> AgentContent.Reference
        |> List.singleton
        |> StateContent.tryCreate contentLimits
        |> requireOk "invalid result"

    let handler: EffectHandler =
        { adapter = "invalid-result-tool"
          policy = AttemptPolicy.AtMostOnce
          recover = None
          execute = fun _ _ _ -> Task.FromResult(EffectResult.Returned(Some invalidResult)) }

    let mutable now = 10L

    let settings: AgentLoopSettings =
        { contentLimits = contentLimits
          viewLimits = viewLimits
          workLimits = workLimits
          decisionBlocker = None
          modelAttemptTimeout = TimeSpan.FromMinutes 1.0
          operationAttemptTimeout = TimeSpan.FromMinutes 1.0
          clock =
            fun () ->
                now <- now + 1L
                now
          buildContext = buildContext store
          model =
            { adapter = "tool-model"
              decide = fun _ _ _ -> Task.FromResult(AgentModelResult.Decided(decision, [||])) }
          resolveEffect =
            function
            | Effect.CallTool _ -> Some handler
            | _ -> None }

    Expect.equal
        (AgentLoop.advance settings store CancellationToken.None
         |> _.GetAwaiter().GetResult()
         |> requireOk "model step")
        AgentLoopStep.EventProcessed
        "the tool request commits"

    let operation =
        AgentStore.nextReadyOperation store
        |> requireOk "ready tool"
        |> Option.defaultWith (fun () -> failtest "tool operation is missing")

    Expect.equal
        (AgentLoop.advance settings store CancellationToken.None
         |> _.GetAwaiter().GetResult()
         |> requireOk "tool step")
        AgentLoopStep.OperationProcessed
        "the invalid result is recorded without aborting the loop"

    Expect.equal
        (AgentStore.readOperation store operation.id
         |> requireOk "recorded tool"
         |> _.state)
        OperationState.Uncertain
        "an at-most-once result with unavailable content remains uncertain"

    let outcomeEvent =
        AgentStore.nextReadyEvent store
        |> requireOk "result event"
        |> Option.defaultWith (fun () -> failtest "unknown result event is missing")
        |> StoredPayload.event
        |> requireOk "result event payload"

    Expect.isTrue
        (outcomeEvent
         |> AgentEvent.content
         |> List.forall (function
             | AgentContent.Text _ -> true
             | AgentContent.Media _
             | AgentContent.Reference _ -> false))
        "the fallback observation contains no dangling reference"

let tests =
    testList
        "Galatea.Runtime.AgentLoopTests"
        [ testList
              "unit"
              [ testCase
                    "one loop records intent before model and tool IO"
                    ``one loop records intent before model and tool IO``
                testCase "recovery retries only a safe model operation" ``recovery retries only a safe model operation``
                testCase
                    "a safe model retries an immediately unknown result"
                    ``a safe model retries an immediately unknown result``
                testCase
                    "a stale model retry rebuilds context before provider IO"
                    ``a stale model retry rebuilds context before provider IO``
                testCase
                    "event row and payload must agree before model IO"
                    ``event row and payload must agree before model IO``
                testCase
                    "stored model context must agree with its event before model IO"
                    ``stored model context must agree with its event before model IO``
                testCase
                    "operation row and payload must agree before effect IO"
                    ``operation row and payload must agree before effect IO``
                testCase
                    "handler identity is validated before effect IO"
                    ``handler identity is validated before effect IO``
                testCase
                    "recovery preserves uncertainty until adapter reconciliation"
                    ``recovery preserves uncertainty until adapter reconciliation``
                testCase "a due reminder becomes an ordinary event" ``a due reminder becomes an ordinary event``
                testCase
                    "continuation and reminder cancellation commit with the decision"
                    ``continuation and reminder cancellation commit with the decision``
                testCase
                    "missing reminder cancellation is refused without a partial commit"
                    ``missing reminder cancellation is refused without a partial commit``
                testCase
                    "unresolvable reminder schedule is refused without stranding the model attempt"
                    ``unresolvable reminder schedule is refused without stranding the model attempt``
                testCase
                    "model attempt deadline records an unknown retryable attempt"
                    ``model attempt deadline records an unknown retryable attempt``
                testCase
                    "a decision cannot exceed active operation capacity"
                    ``a decision cannot exceed active operation capacity``
                testCase
                    "operation attempt deadline records an unknown at-most-once attempt"
                    ``operation attempt deadline records an unknown at-most-once attempt``
                testCase "a global loop can exclude scratch threads" ``a global loop can exclude scratch threads``
                testCase
                    "a durable blocker rejects a model decision in the commit transaction"
                    ``a durable blocker rejects a model decision in the commit transaction``
                testCase
                    "independent threads commit after overlapping model waits"
                    ``independent threads commit after overlapping model waits``
                testCase
                    "an effect keeps the working directory from its committed model context"
                    ``an effect keeps the working directory from its committed model context``
                testCase
                    "decisions validate retained references atomically"
                    ``decisions validate retained references atomically``
                testCase
                    "invalid adapter content becomes an unknown observation"
                    ``invalid adapter content becomes an unknown observation`` ] ]
