namespace Galatea.App

open System
open System.Text.Json
open System.Text.Json.Nodes
open System.Threading
open Galatea.Core
open Galatea.Runtime

[<RequireQualifiedAccess>]
type StateToolsFailure = | InvalidLimit

module StateTools =

    let private textContent limits value =
        ExactText.tryCreate limits.maxInlineUtf8Bytes value
        |> Result.mapError (sprintf "%A")
        |> Result.bind (fun text ->
            StateContent.tryCreate limits [ AgentContent.Text text ]
            |> Result.mapError (sprintf "%A"))

    let private diagnostic limits reason =
        JsonSerializer.Serialize
            {| status = "refused"
               reason = reason |}
        |> textContent limits
        |> Result.defaultWith (fun _ ->
            textContent limits "{\"status\":\"refused\"}"
            |> Result.defaultWith (fun failure -> invalidOp ("invalid state-tool diagnostic: " + failure)))

    let private contentNode content =
        let values = JsonArray()

        for part in StateContent.content content do
            let item = JsonObject()

            match part with
            | AgentContent.Text text ->
                item["type"] <- JsonValue.Create "text"
                item["text"] <- JsonValue.Create(ExactText.value text)
            | AgentContent.Media reference
            | AgentContent.Reference reference ->
                item["type"] <-
                    JsonValue.Create(
                        match part with
                        | AgentContent.Media _ -> "media"
                        | _ -> "reference"
                    )

                item["digest"] <- JsonValue.Create(reference |> ExactContentRef.digest |> ContentDigest.toText)
                item["media_type"] <- JsonValue.Create(ExactContentRef.mediaType reference)
                item["byte_length"] <- JsonValue.Create(ExactContentRef.byteLength reference)

                ExactContentRef.preview reference
                |> Option.iter (fun value -> item["preview"] <- JsonValue.Create(ExactText.value value))

            values.Add item

        values

    let private goalStatus =
        function
        | GoalStatus.Active -> "active", None
        | GoalStatus.Deferred reason -> "deferred", Some(reason |> NonBlankText.text |> ExactText.value)
        | GoalStatus.Completed(reason, _) -> "completed", Some(reason |> NonBlankText.text |> ExactText.value)
        | GoalStatus.Retired reason -> "retired", Some(reason |> NonBlankText.text |> ExactText.value)

    let private goalNode includeContent goal =
        let item = JsonObject()
        item["id"] <- JsonValue.Create(goal |> Goal.id |> GoalId.toText)
        let status, reason = goal |> Goal.status |> goalStatus
        item["status"] <- JsonValue.Create status
        reason |> Option.iter (fun value -> item["reason"] <- JsonValue.Create value)

        if includeContent then
            item["content"] <- contentNode (Goal.content goal)

        item

    let private threadNode thread =
        let item = JsonObject()
        item["id"] <- JsonValue.Create(thread |> ThreadContext.id |> ThreadId.toText)
        item["turn"] <- JsonValue.Create(ThreadContext.turn thread)

        item["working_directory"] <-
            JsonValue.Create(thread |> ThreadContext.workingDirectory |> NonBlankText.text |> ExactText.value)

        item

    let private page includeItems maximum items render =
        let root = JsonObject()
        root["total"] <- JsonValue.Create(List.length items)
        let selected = items |> List.truncate maximum

        root["truncated"] <-
            JsonValue.Create((not includeItems && not (List.isEmpty items)) || selected.Length < items.Length)

        let values = JsonArray()

        if includeItems then
            for item in selected do
                values.Add(render item)

        root["items"] <- values
        root

    let private eventState =
        function
        | EventState.Ready -> "ready"
        | EventState.Running -> "running"
        | EventState.Settled -> "settled"

    let private eventKind =
        function
        | EventKind.Input -> "input"
        | EventKind.Startup -> "startup"
        | EventKind.Reminder -> "reminder"
        | EventKind.OperationChange -> "operation_change"
        | EventKind.Continuation -> "continuation"

    let private operationState =
        function
        | OperationState.Ready -> "ready"
        | OperationState.Running -> "running"
        | OperationState.Waiting -> "waiting"
        | OperationState.Settled -> "settled"
        | OperationState.Uncertain -> "uncertain"

    let private operationKind =
        function
        | OperationKind.Model -> "model"
        | OperationKind.ReplaceProfile -> "replace_profile"
        | OperationKind.CreateGoal -> "create_goal"
        | OperationKind.ReviseGoal -> "revise_goal"
        | OperationKind.ChangeGoalStatus -> "change_goal_status"
        | OperationKind.CreateMemory -> "create_memory"
        | OperationKind.ReviseMemory -> "revise_memory"
        | OperationKind.SetMemoryPin -> "set_memory_pin"
        | OperationKind.RetireMemory -> "retire_memory"
        | OperationKind.Reply -> "reply"
        | OperationKind.CallTool -> "call_tool"
        | OperationKind.ScheduleReminder -> "schedule_reminder"
        | OperationKind.CancelReminder -> "cancel_reminder"
        | OperationKind.Continue -> "continue"

    let private eventNode (event: EventRow) =
        let item = JsonObject()
        item["id"] <- JsonValue.Create event.id
        item["position"] <- JsonValue.Create event.position
        item["thread"] <- JsonValue.Create event.threadId
        item["kind"] <- JsonValue.Create(eventKind event.kind)
        item["state"] <- JsonValue.Create(eventState event.state)
        item["created_at"] <- JsonValue.Create event.createdAt
        item

    let private operationNode (operation: OperationRow) =
        let item = JsonObject()
        item["id"] <- JsonValue.Create operation.id
        item["position"] <- JsonValue.Create operation.position
        item["thread"] <- JsonValue.Create operation.threadId
        item["kind"] <- JsonValue.Create(operationKind operation.kind)
        item["state"] <- JsonValue.Create(operationState operation.state)

        operation.subjectId
        |> Option.iter (fun value -> item["subject"] <- JsonValue.Create value)

        operation.dueAt
        |> Option.iter (fun value -> item["due_at"] <- JsonValue.Create value)

        item["updated_at"] <- JsonValue.Create operation.updatedAt
        item

    let private countNode (values: Map<'key, int64>) (names: ('key * string) list) =
        let root = JsonObject()

        for key, name in names do
            root[name] <- JsonValue.Create(Map.find key values)

        root

    let private capacityNode (used: int64) (maximum: int) =
        let item = JsonObject()
        item["used"] <- JsonValue.Create used
        item["maximum"] <- JsonValue.Create maximum
        item

    let private payload
        workLimits
        maximumItems
        (offeredTools: string list)
        includeItems
        includeContent
        (state: AgentState)
        (threads: ThreadContext list)
        (snapshot: AgentStoreStatus)
        =
        let root = JsonObject()
        root["status"] <- JsonValue.Create "ok"
        root["agent"] <- JsonValue.Create(state |> AgentState.agent |> AgentId.toText)
        let stateNode = JsonObject()
        stateNode["revision"] <- JsonValue.Create snapshot.stateRevision
        stateNode["next_position"] <- JsonValue.Create snapshot.nextPosition
        stateNode["updated_at"] <- JsonValue.Create snapshot.stateUpdatedAt
        root["state"] <- stateNode

        let profile = JsonObject()

        if includeContent then
            profile["content"] <- contentNode (state |> AgentState.views |> CurrentViews.profile |> Profile.content)
        else
            profile["content_omitted"] <- JsonValue.Create "result_capacity"

        root["profile"] <- profile

        let views = AgentState.views state
        let goals = CurrentViews.goals views
        root["goals"] <- page includeItems maximumItems goals (goalNode includeContent)

        let memories = CurrentViews.memories views
        let memorySummary = JsonObject()
        memorySummary["total"] <- JsonValue.Create memories.Length

        memorySummary["pinned"] <-
            JsonValue.Create(memories |> List.filter (Memory.pin >> (=) MemoryPin.Pinned) |> List.length)

        root["memories"] <- memorySummary

        root["threads"] <- page includeItems maximumItems threads threadNode

        let storeNode = JsonObject()

        storeNode["events"] <-
            countNode
                snapshot.eventCounts
                [ EventState.Ready, "ready"
                  EventState.Running, "running"
                  EventState.Settled, "settled" ]

        storeNode["operations"] <-
            countNode
                snapshot.operationCounts
                [ OperationState.Ready, "ready"
                  OperationState.Running, "running"
                  OperationState.Waiting, "waiting"
                  OperationState.Settled, "settled"
                  OperationState.Uncertain, "uncertain" ]

        storeNode["attempts"] <-
            countNode
                snapshot.attemptCounts
                [ AttemptState.Running, "running"
                  AttemptState.Returned, "returned"
                  AttemptState.Failed, "failed"
                  AttemptState.Unknown, "unknown" ]

        storeNode["observations"] <-
            countNode
                snapshot.observationCounts
                [ ObservationOutcome.Returned, "returned"
                  ObservationOutcome.Refused, "refused"
                  ObservationOutcome.Failed, "failed"
                  ObservationOutcome.Unknown, "unknown"
                  ObservationOutcome.Notification, "notification" ]

        storeNode["content_objects"] <- JsonValue.Create snapshot.contentObjectCount
        root["store"] <- storeNode

        let capacity = JsonObject()

        capacity["pending_events"] <-
            capacityNode snapshot.pendingEventCount (AgentWorkLimits.maximumPendingEvents workLimits)

        capacity["active_operations"] <-
            capacityNode snapshot.activeOperationCount (AgentWorkLimits.maximumActiveOperations workLimits)

        capacity["reminders"] <- capacityNode snapshot.activeReminderCount (AgentWorkLimits.maximumReminders workLimits)

        root["work_capacity"] <- capacity
        root["pending_events"] <- page includeItems maximumItems snapshot.pendingEvents eventNode
        root["open_operations"] <- page includeItems maximumItems snapshot.openOperations operationNode

        snapshot.latestEvent
        |> Option.iter (fun value -> root["latest_event"] <- eventNode value)

        let tools = JsonArray()

        for name in offeredTools |> List.distinct |> List.sort do
            tools.Add(JsonValue.Create name)

        root["offered_tools"] <- tools
        root.ToJsonString()

    let private status limits maximumThreads viewLimits workLimits maximumItems offeredTools store =
        match
            AgentSession.read maximumThreads viewLimits store,
            AgentSession.threads maximumThreads store,
            AgentInspection.read maximumItems store
        with
        | Error failure, _, _
        | _, Error failure, _ -> Error(sprintf "%A" failure)
        | _, _, Error failure -> Error(sprintf "%A" failure)
        | Ok state, Ok threads, Ok snapshot ->
            match
                payload workLimits maximumItems offeredTools true true state threads snapshot
                |> textContent limits
            with
            | Ok content -> Ok content
            | Error _ ->
                payload workLimits maximumItems offeredTools false false state threads snapshot
                |> textContent limits

    let createStatus limits maximumThreads viewLimits workLimits maximumItems offeredTools store =
        if maximumItems < 1 then
            Error StateToolsFailure.InvalidLimit
        else
            let handler =
                { adapter = "state:status"
                  policy = AttemptPolicy.Repeatable
                  recover = None
                  execute =
                    fun _ effect (_: CancellationToken) ->
                        task {
                            match effect with
                            | Effect.CallTool request ->
                                match
                                    ToolJson.singleText "status" (ToolRequest.input request)
                                    |> Result.bind (MachineJson.parseObject "status arguments")
                                with
                                | Error failure -> return EffectResult.Refused(diagnostic limits failure)
                                | Ok root when root.EnumerateObject() |> Seq.isEmpty ->
                                    match
                                        status
                                            limits
                                            maximumThreads
                                            viewLimits
                                            workLimits
                                            maximumItems
                                            offeredTools
                                            store
                                    with
                                    | Ok content -> return EffectResult.Returned(Some content)
                                    | Error failure -> return EffectResult.Refused(diagnostic limits failure)
                                | Ok _ -> return EffectResult.Refused(diagnostic limits "status does not accept fields")
                            | _ -> return EffectResult.Refused(diagnostic limits "status handles only tool calls")
                        } }

            Ok
                { name = "status"
                  description =
                    "Show bounded current profile, goals, threads, pending work, work capacity, durable outcome totals, retained content count, and offered tools."
                  inputSchema = """{"type":"object","additionalProperties":false}"""
                  handler = handler }
