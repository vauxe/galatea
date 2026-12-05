namespace Galatea.Tui

open System
open Galatea.Protocol

/// Pure derivation of the client's display items and Calls from the stored messages and tasks the host sends.
/// Results and task notifications fold into the item of the call they settle.
module RecordProjection =
    /// The streaming turn of the model step that follows message `after`, named by that message. An assistant turn
    /// or summary keeps the turn of its parent, so its streamed text and its stored record share one item.
    let turnAfter (session: string) (after: string option) =
        match after with
        | Some id -> id
        | None -> "start-" + session

    /// A tool call's identity: its assistant message and the provider call ID.
    let callKey (assistant: string) (callId: string) = assistant + "/" + callId

    let private cap (maximum: int64) (text: string) =
        Galatea.App.Common.UnicodeText.prefixUtf8Bytes maximum text

    let textOf (parts: HistoryPart list) =
        parts
        |> List.choose (function
            | HistoryPart.Text text
            | HistoryPart.Saved(_, text, _) -> Some text
            | HistoryPart.Image _ -> None)
        |> String.concat ""

    let private outcomeState =
        function
        | OutcomeKind.Returned -> ItemState.Returned
        | OutcomeKind.Failed -> ItemState.Failed
        | OutcomeKind.Denied -> ItemState.Refused
        | OutcomeKind.Cancelled -> ItemState.Interrupted
        | OutcomeKind.Unknown -> ItemState.Unknown

    let private summary name (subject: string option) (outcome: OutcomeRecord option) =
        {
            action = name
            subject = subject
            outcome =
                outcome
                |> Option.map (fun value -> cap 512L (value.text.ReplaceLineEndings " "))
        }

    /// One tool call on the chain with the messages and task that settle it.
    type private ChainCall =
        {
            assistant: MessageSnapshot
            call: CallRecord
            reply: (MessageSnapshot * ToolReply) option
            task: TaskSnapshot option
            notification: MessageSnapshot option
        }

    type ToolHistory =
        private
            {
                turn: MessageSnapshot option
                issuers: Map<string, MessageSnapshot>
                replies: Map<string * string, MessageSnapshot * ToolReply>
                started: Map<string, MessageSnapshot option>
                notifications: Map<string, MessageSnapshot>
                unlinked: Map<string, Set<bool * int64 * string>>
            }

    let internal emptyTools =
        {
            turn = None
            issuers = Map.empty
            replies = Map.empty
            started = Map.empty
            notifications = Map.empty
            unlinked = Map.empty
        }

    let internal issuer call tools = tools.issuers.TryFind call

    let internal taskIssuer (task: TaskSnapshot) tools =
        match tools.started.TryFind task.id with
        | Some(Some owner) -> Some owner
        | _ -> issuer task.call_id tools

    let private taskOrder (task: TaskSnapshot) =
        not task.state.settled, defaultArg task.started_at_ms Int64.MaxValue, task.id

    let private candidate change (task: TaskSnapshot) tools =
        { tools with
            unlinked =
                Map.change
                    task.call_id
                    (fun previous ->
                        let ranks = change (taskOrder task) (defaultArg previous Set.empty)
                        if Set.isEmpty ranks then None else Some ranks)
                    tools.unlinked
        }

    let internal updateToolTask previous (task: TaskSnapshot) tools =
        if tools.started.ContainsKey task.id then
            tools
        else
            let tools =
                previous |> Option.fold (fun tools old -> candidate Set.remove old tools) tools

            candidate Set.add task tools

    let internal addToolMessage (tasks: Map<string, TaskSnapshot>) tools (message: MessageSnapshot) =
        match message.body with
        | MessageContent.Assistant(_, _, calls) ->
            { tools with
                turn = Some message
                issuers =
                    (tools.issuers, calls)
                    ||> List.fold (fun known call -> Map.add call.id message known)
            }
        | MessageContent.Result(call, reply) ->
            let owner =
                tools.turn
                |> Option.filter (fun turn -> issuer call tools |> Option.exists (fun known -> known.id = turn.id))

            let replies =
                owner
                |> Option.fold
                    (fun replies turn ->
                        Map.change (turn.id, call) (fun old -> old |> Option.orElse (Some(message, reply))) replies)
                    tools.replies

            match reply with
            | ToolReply.Started task ->
                let tools =
                    tasks.TryFind task
                    |> Option.fold (fun known value -> candidate Set.remove value known) tools

                let started =
                    Map.change task (fun prior -> Some(owner |> Option.orElse (Option.flatten prior))) tools.started

                { tools with
                    replies = replies
                    started = started
                }
            | _ -> { tools with replies = replies }
        | MessageContent.Input(InputSource.Task task, _, _) ->
            { tools with
                notifications = Map.change task (fun old -> old |> Option.orElse (Some message)) tools.notifications
            }
        | _ -> tools

    let internal toolHistory chain tasks =
        let tools = List.fold (addToolMessage Map.empty) emptyTools chain
        tasks |> Map.fold (fun state _ task -> updateToolTask None task state) tools

    let internal affectedTools (message: MessageSnapshot) tools (tasks: Map<string, TaskSnapshot>) =
        let usingIssuer call =
            issuer call tools |> Option.map (fun turn -> turn, call)

        match message.body with
        | MessageContent.Assistant(_, _, calls) ->
            calls
            |> List.collect (fun call -> (message, call.id) :: Option.toList (usingIssuer call.id))
        | MessageContent.Result(call, reply) ->
            let owner =
                usingIssuer call
                |> Option.filter (fun (turn, _) -> (tools.turn |> Option.map _.id) = Some turn.id)

            match reply with
            | ToolReply.Started task ->
                Option.toList owner
                @ Option.toList (tasks.TryFind task |> Option.bind (fun task -> usingIssuer task.call_id))
            | _ -> Option.toList owner
        | MessageContent.Input(InputSource.Task task, _, _) ->
            match tasks.TryFind task with
            | Some task ->
                taskIssuer task tools
                |> Option.map (fun turn -> turn, task.call_id)
                |> Option.toList
            | None -> []
        | _ -> []

    let private availability complete =
        if complete then
            ContentAvailability.Exact
        else
            ContentAvailability.Chunked

    let private baseItem (message: MessageSnapshot) id kind label text complete : ClientItem =
        ({
            id = id
            record = Some(RecordId.create message.id)
            source = ClientItemSource.Record message.sequence
            label = label
            textContent = ClientText.ofString (defaultArg text "")
            state = ItemState.None
            call = None
            turn = None
            parts = []
            partCount = Some 0L
            fullText = Map.empty
            availability = Some(availability complete)
            body = ClientItemBody.create kind (defaultArg text "")
        })

    let private withParts (content: PartsPreview) (item: ClientItem) =
        { item with
            parts = content.parts
            partCount = Some(int64 content.part_count)
        }

    let factRows =
        function
        | TaskFactsSnapshot.Shell(code, timedOut) ->
            [
                "exit_code", (code |> Option.map string<int> |> Option.defaultValue "none")
                "timed_out", if timedOut then "true" else "false"
            ]

    let private toolItem (entry: ChainCall) =
        let key = callKey entry.assistant.id entry.call.id

        let status =
            match entry.reply, entry.task with
            | Some(_, ToolReply.Finished outcome), _ -> TaskRunState.Done outcome
            | _, Some { state = TaskRunState.Done outcome } -> TaskRunState.Done outcome
            | _, Some task -> task.state
            | _, None -> TaskRunState.Pending

        let positionOf (message: MessageSnapshot option) =
            message |> Option.map _.sequence |> Option.defaultValue entry.assistant.sequence

        let sequence =
            max
                entry.assistant.sequence
                (max (positionOf (entry.reply |> Option.map fst)) (positionOf entry.notification))

        let state, text, outcome =
            match status with
            | TaskRunState.Done outcome -> outcomeState outcome.kind, Some outcome.text, Some outcome
            | TaskRunState.Waiting -> ItemState.Blocked, None, None
            | TaskRunState.Running -> ItemState.Running, None, None
            | TaskRunState.Pending -> ItemState.Admitted, None, None

        let item =
            baseItem entry.assistant ("call:" + key) ItemKind.Tool entry.call.name text true

        ({ item with
            record = Some(RecordId.create key)
            source = ClientItemSource.Record sequence
            state = state
            call = Some key
            turn = Some(turnAfter entry.assistant.session entry.assistant.parent)
            availability = Some(availability (outcome |> Option.forall _.complete))
         }
         |> ClientItem.setFieldAvailability RecordField.Arguments (availability entry.call.arguments_complete)
         |> ClientItem.toolIdentity (Some(ToolIdentity.ofName entry.call.name))
         |> ClientItem.arguments (Option.filter (String.IsNullOrEmpty >> not) (Some entry.call.arguments))
         |> ClientItem.summary (
             match entry.task |> Option.bind _.facts, entry.reply, outcome |> Option.bind _.summary with
             | Some facts, _, _ ->
                 Some
                     {
                         action = entry.call.name
                         subject = entry.call.subject
                         outcome =
                             Some(
                                 factRows facts
                                 |> List.map (fun (label, value) -> label + "=" + value)
                                 |> String.concat " · "
                             )
                     }
             | None, Some(_, ToolReply.Finished _), Some text ->
                 Some
                     {
                         action = entry.call.name
                         subject = entry.call.subject
                         outcome = Some text
                     }
             | _ ->
                 entry.task
                 |> Option.map _.summary
                 |> Option.orElseWith (fun () -> Some(summary entry.call.name entry.call.subject outcome))
         )
         |> ClientItem.diff (outcome |> Option.bind _.diff)
         |> ClientItem.metadata (
             if state = ItemState.Blocked then
                 Some
                     { ItemMetadata.empty with
                         awaiting_approval = true
                     }
             else
                 None
         ))

    let internal messageItems (message: MessageSnapshot) =
        [
            let inputId = "input:" + message.id

            match message.body with
            | MessageContent.Input(InputSource.User, content, _) ->
                let text = textOf content.parts

                yield
                    ({ baseItem message inputId ItemKind.User "You" (Some text) content.complete with
                        state = ItemState.Included
                     }
                     |> ClientItem.metadata (
                         Some
                             { ItemMetadata.empty with
                                 starts_turn = Some true
                             }
                     ))
                    |> withParts content
            | MessageContent.Input(InputSource.Peer(origin, _), content, _) ->
                yield
                    baseItem
                        message
                        inputId
                        ItemKind.Message
                        (if origin = OriginKind.Group then
                             "Group timeline"
                         else
                             "Peer message")
                        (Some(textOf content.parts))
                        content.complete
                    |> withParts content
            | MessageContent.Input(InputSource.System name, content, _) ->
                let text = textOf content.parts

                yield
                    ({ baseItem message inputId ItemKind.Context name (Some text) content.complete with
                        state =
                            if name = "user-shell" then
                                ItemState.Shared
                            else
                                ItemState.None
                     }
                     |> ClientItem.metadata (
                         if name = "user-shell" then
                             Some
                                 { ItemMetadata.empty with
                                     shell = Some(ShellMetadata.Retained None)
                                 }
                         else
                             None
                     ))
                    |> withParts content
            | MessageContent.Input _ -> ()
            | MessageContent.Assistant(content, reasoning, _) ->
                let text = textOf content.parts
                let turn = turnAfter message.session message.parent

                match reasoning with
                | Some reasoning ->
                    yield
                        { baseItem
                              message
                              ("stream:" + turn + ":reasoning")
                              ItemKind.Reasoning
                              "Reasoning"
                              (Some reasoning)
                              (int64 (Text.Encoding.UTF8.GetByteCount reasoning) <
                                  ClientLimits.recordReasoningPreviewUtf8Bytes - 3L) with
                            state = ItemState.Complete
                            call = Some turn
                            turn = Some turn
                        }
                | None -> ()

                if not content.parts.IsEmpty || not content.complete then
                    yield
                        { baseItem
                              message
                              ("stream:" + turn)
                              ItemKind.Assistant
                              "Assistant"
                              (Some text)
                              content.complete with
                            state = ItemState.Complete
                            call = Some turn
                            turn = Some turn
                        }
                        |> withParts content

            | MessageContent.Result _ -> ()
            | MessageContent.Summary content ->
                // Match the retained text field so loading it preserves source offsets.
                let summary = content.text

                let text =
                    $"Conversation summary through position %d{message.sequence}.\n\n%s{summary}"

                yield
                    { baseItem
                          message
                          ("stream:" + turnAfter message.session message.parent)
                          ItemKind.Summary
                          "Summary"
                          (Some text)
                          content.complete with
                        state = ItemState.Complete
                    }
            | MessageContent.Notice content ->
                yield
                    { baseItem message inputId ItemKind.Notice "Notice" (Some content.text) content.complete with
                        state = ItemState.Complete
                    }
        ]

    let internal toolItems (tasks: Map<string, TaskSnapshot>) tools targets =
        [
            for assistant, callId in
                targets
                |> List.distinctBy (fun ((assistant: MessageSnapshot), id) -> assistant.id, id) do
                match assistant.body with
                | MessageContent.Assistant(_, _, calls) ->
                    match calls |> List.tryFind (fun call -> call.id = callId) with
                    | Some call ->
                        let reply = tools.replies.TryFind(assistant.id, call.id)

                        let task =
                            match reply with
                            | Some(_, ToolReply.Started task) -> tasks.TryFind task
                            | None when issuer call.id tools |> Option.exists (fun turn -> turn.id = assistant.id) ->
                                tools.unlinked.TryFind call.id
                                |> Option.bind (fun ranked ->
                                    let _, _, id = Set.maxElement ranked
                                    tasks.TryFind id)
                            | _ -> None

                        yield
                            toolItem
                                {
                                    assistant = assistant
                                    call = call
                                    reply = reply
                                    task = task
                                    notification =
                                        task
                                        |> Option.bind (fun task -> tools.notifications.TryFind task.id)
                                        |> Option.filter (fun message -> message.sequence >= assistant.sequence)
                                }
                    | None -> ()
                | _ -> ()
        ]

    /// Every display item of a conversation, oldest first. `chain` is the active path followed by queued input.
    let internal itemsWithTools includeRecord chain tasks tools =
        [
            for message in chain do
                if includeRecord message then
                    yield! messageItems message

                match message.body with
                | MessageContent.Assistant(_, _, calls) ->
                    yield! toolItems tasks tools (calls |> List.map (fun call -> message, call.id))
                | _ -> ()
        ]

    let items chain (tasks: TaskSnapshot list) =
        let tasks = tasks |> List.map (fun task -> task.id, task) |> Map.ofList
        itemsWithTools (fun _ -> true) chain tasks (toolHistory chain tasks)

    let private callState =
        function
        | TaskRunState.Pending -> CallRunState.Admitted
        | TaskRunState.Waiting -> CallRunState.Blocked
        | TaskRunState.Running -> CallRunState.Running
        | TaskRunState.Done outcome when outcome.kind = OutcomeKind.Unknown -> CallRunState.Unknown
        | TaskRunState.Done _ -> CallRunState.Settled

    let internal taskCall (issuing: MessageSnapshot option) (task: TaskSnapshot) : CallSnapshot =
        let result, problem =
            match task.state with
            | TaskRunState.Done({ kind = OutcomeKind.Returned } as outcome) -> Some outcome.text, None
            | TaskRunState.Done outcome -> None, Some outcome.text
            | _ -> None, None

        {
            session = task.session
            call =
                issuing
                |> Option.map (fun message -> callKey message.id task.call_id)
                |> Option.defaultValue ("task/" + task.id)
            target = CallTargetView.Tool(ToolIdentity.ofName task.name)
            state = callState task.state
            sequence = issuing |> Option.map _.sequence |> Option.defaultValue 0L
            arguments = Some task.arguments
            result = result
            problem = problem
            summary = Some task.summary
            facts = task.facts
            awaitingApproval = task.state = TaskRunState.Waiting
        }

    /// The model request of a streaming turn.
    let modelCall session turn sequence state : CallSnapshot =
        {
            session = session
            call = turn
            target = CallTargetView.Model
            state = state
            sequence = sequence
            arguments = None
            result = None
            problem = None
            summary = None
            facts = None
            awaitingApproval = false
        }
