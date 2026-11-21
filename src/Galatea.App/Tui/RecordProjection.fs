namespace Galatea.Tui

open System
open Galatea.Protocol

/// Pure derivation of the client's display items and Calls from the stored messages and tasks the host sends.
/// Results and task notifications fold into the item of the call they settle.
module RecordProjection =
    /// The text a compaction summary's item starts with, followed by the position it covers.
    let compactionPrefix = "Conversation summary through position "

    /// The streaming turn of the model step that follows message `after`, named by that message. An assistant turn
    /// or summary keeps the turn of its parent, so its streamed text and its stored record share one item.
    let turnAfter (session: string) (after: string option) =
        match after with
        | Some id -> id
        | None -> "start-" + session

    /// A tool call's identity: its assistant message and the provider call ID.
    let callKey (assistant: string) (callId: string) = assistant + "/" + callId

    let private cap (maximum: int64) (text: string) =
        Galatea.App.UnicodeText.prefixUtf8Bytes maximum text

    let textOf (parts: HistoryPart list) =
        parts
        |> List.choose (fun part ->
            match part.kind with
            | ContentPartKind.Text -> part.text
            | ContentPartKind.Reference -> part.preview
            | ContentPartKind.Media -> None)
        |> String.concat ""

    let private outcomeState =
        function
        | OutcomeKind.Returned -> ItemState.Returned
        | OutcomeKind.Failed -> ItemState.Failed
        | OutcomeKind.Denied -> ItemState.Refused
        | OutcomeKind.Cancelled -> ItemState.Interrupted
        | OutcomeKind.Unknown -> ItemState.Unknown

    let private awaitingUser =
        { reviewer = "user"
          status = "awaiting_user"
          rationale = "" }

    let private summary name (subject: string option) (outcome: OutcomeRecord option) =
        { action = name
          subject = subject
          outcome =
            outcome
            |> Option.map (fun value -> cap 512L (value.text.ReplaceLineEndings " "))
          detail = None }

    /// How a call stands: settled with an outcome, or still a task in a live state.
    [<RequireQualifiedAccess>]
    type private CallStatus =
        | Settled of OutcomeRecord
        | Live of TaskRunState

    /// One tool call on the chain with the messages and task that settle it.
    type private ChainCall =
        { assistant: MessageSnapshot
          call: CallRecord
          reply: MessageSnapshot option
          task: TaskSnapshot option
          notification: MessageSnapshot option }

    let private latestTask (tasks: TaskSnapshot list) callId =
        tasks
        |> List.filter (fun task -> task.call_id = callId)
        |> List.sortBy (fun task -> task.started_at_ms |> Option.defaultValue Int64.MaxValue, task.id)
        |> List.tryLast

    let private chainCalls (chain: MessageSnapshot array) (tasks: TaskSnapshot list) =
        let byId = tasks |> List.map (fun task -> task.id, task) |> Map.ofList

        [ for index in 0 .. chain.Length - 1 do
              let message = chain[index]

              if message.kind = MessageKind.Assistant then
                  // Replies follow their turn before the next assistant turn.
                  let following =
                      chain
                      |> Array.skip (index + 1)
                      |> Array.takeWhile (fun next -> next.kind <> MessageKind.Assistant)

                  for call in message.tool_calls do
                      let reply =
                          following
                          |> Array.tryFind (fun next -> next.kind = MessageKind.Result && next.call_id = Some call.id)

                      let task =
                          match reply with
                          | Some { task = Some id } -> byId.TryFind id
                          | Some _ -> None
                          // Still deciding: the newest task created for this call.
                          | None -> latestTask tasks call.id

                      let notification =
                          task
                          |> Option.bind (fun task ->
                              chain
                              |> Array.skip (index + 1)
                              |> Array.tryFind (fun next ->
                                  next.kind = MessageKind.Input && next.source = Some("task:" + task.id)))

                      yield
                          { assistant = message
                            call = call
                            reply = reply
                            task = task
                            notification = notification } ]

    let private availability complete =
        if complete then
            ContentAvailability.Exact
        else
            ContentAvailability.Chunked

    let private baseItem (message: MessageSnapshot) id kind label (text: string option) : HistoryItem =
        { id = id
          record = Some(RecordId.create message.id)
          session = message.session
          sequence = message.sequence
          recorded_at_ms = message.at_ms
          kind = kind
          label = label
          tool = None
          text = text
          state = None
          call = None
          turn = None
          source = None
          parts = []
          part_count = 0
          arguments = None
          summary = None
          metadata = None
          availability = availability message.complete }

    let private withParts (message: MessageSnapshot) (item: HistoryItem) =
        { item with
            parts = message.parts
            part_count = message.part_count }

    let private toolItem (entry: ChainCall) =
        let key = callKey entry.assistant.id entry.call.id

        let status =
            match entry.reply, entry.task with
            | Some { outcome = Some outcome }, _ -> CallStatus.Settled outcome
            | _, Some { outcome = Some outcome } -> CallStatus.Settled outcome
            | _, Some task -> CallStatus.Live task.state
            | _, None -> CallStatus.Live TaskRunState.Pending

        let sequence =
            [ Some entry.assistant.sequence
              entry.reply |> Option.map _.sequence
              entry.notification |> Option.map _.sequence ]
            |> List.choose id
            |> List.max

        let state, text, outcome =
            match status with
            | CallStatus.Settled outcome -> outcomeState outcome.kind, Some outcome.text, Some outcome
            | CallStatus.Live TaskRunState.Waiting -> ItemState.Blocked, None, None
            | CallStatus.Live TaskRunState.Running -> ItemState.Running, None, None
            | CallStatus.Live _ -> ItemState.Admitted, None, None

        let item =
            baseItem entry.assistant ("call:" + key) ItemKind.Tool entry.call.name text

        { item with
            record = Some(RecordId.create key)
            sequence = sequence
            tool = Some entry.call.name
            state = Some state
            call = Some key
            turn = Some(turnAfter entry.assistant.session entry.assistant.parent)
            arguments = Some entry.call.arguments
            summary = Some(summary entry.call.name entry.call.subject outcome)
            metadata =
                if state = ItemState.Blocked then
                    Some
                        { ItemMetadata.empty with
                            approval = Some awaitingUser }
                else
                    None
            availability = availability (entry.call.arguments_complete && (outcome |> Option.forall _.complete)) }

    /// Every display item of a conversation, oldest first. `chain` is the active path followed by queued input.
    let items (chain: MessageSnapshot list) (tasks: TaskSnapshot list) =
        let chain = Array.ofList chain
        let calls = chainCalls chain tasks

        let callsByAssistant =
            calls |> List.groupBy (fun entry -> entry.assistant.id) |> Map.ofList

        [ for message in chain do
              let inputId = "input:" + message.id
              let text = textOf message.parts

              match message.kind, message.source with
              | MessageKind.Input, Some "user" ->
                  yield
                      { baseItem message inputId ItemKind.User "You" (Some text) with
                          source = Some "user"
                          state = Some ItemState.Included
                          metadata =
                              Some
                                  { ItemMetadata.empty with
                                      starts_turn = Some true } }
                      |> withParts message
              | MessageKind.Input, Some source when source.StartsWith("agent:", StringComparison.Ordinal) ->
                  yield
                      { baseItem message inputId ItemKind.Message "Agent message" (Some text) with
                          source = Some source }
                      |> withParts message
              | MessageKind.Input, Some source when source.StartsWith("harness:", StringComparison.Ordinal) ->
                  let name = source.Substring "harness:".Length

                  yield
                      { baseItem message inputId ItemKind.Context name (Some text) with
                          source = Some source
                          metadata =
                              if name = "user-shell" then
                                  Some
                                      { ItemMetadata.empty with
                                          shell =
                                              Some
                                                  { ShellCapture.empty with
                                                      captured = Some true } }
                              else
                                  None }
                      |> withParts message
              | MessageKind.Input, _ -> ()
              | MessageKind.Assistant, _ ->
                  let turn = turnAfter message.session message.parent

                  match message.reasoning with
                  | Some reasoning ->
                      yield
                          { baseItem
                                message
                                ("stream:" + turn + ":reasoning")
                                ItemKind.Reasoning
                                "Reasoning"
                                (Some reasoning) with
                              state = Some ItemState.Complete
                              call = Some turn
                              turn = Some turn }
                  | None -> ()

                  if not (String.IsNullOrEmpty text) then
                      yield
                          { baseItem message ("stream:" + turn) ItemKind.Assistant "Assistant" (Some text) with
                              state = Some ItemState.Complete
                              call = Some turn
                              turn = Some turn }
                          |> withParts message

                  for entry in callsByAssistant |> Map.tryFind message.id |> Option.defaultValue [] do
                      yield toolItem entry
              | MessageKind.Result, _ -> ()
              | MessageKind.Summary, _ ->
                  yield
                      { baseItem
                            message
                            ("stream:" + turnAfter message.session message.parent)
                            ItemKind.Summary
                            "Summary"
                            (Some(
                                compactionPrefix
                                + string<int64> message.sequence
                                + ".\n\n"
                                + (message.text |> Option.defaultValue "")
                            )) with
                          source = Some "harness:compaction"
                          state = Some ItemState.Complete }
              | MessageKind.Notice, _ ->
                  yield
                      { baseItem message inputId ItemKind.Notice "Notice" message.text with
                          source = Some "harness:notice"
                          state = Some ItemState.Complete } ]

    let private callState =
        function
        | TaskRunState.Pending -> CallRunState.Admitted
        | TaskRunState.Waiting -> CallRunState.Blocked
        | TaskRunState.Running -> CallRunState.Running
        | TaskRunState.Done -> CallRunState.Settled

    /// The Call of a task. `chain` locates the assistant turn that issued it.
    let call (chain: MessageSnapshot list) (task: TaskSnapshot) : CallSnapshot =
        let issuing =
            chain
            |> List.tryFindBack (fun message ->
                message.kind = MessageKind.Assistant
                && message.tool_calls |> List.exists (fun call -> call.id = task.call_id))

        let result, problem =
            match task.outcome with
            | Some({ kind = OutcomeKind.Returned } as outcome) -> Some outcome.text, None
            | Some outcome -> None, Some outcome.text
            | None -> None, None

        { session = task.session
          call =
            issuing
            |> Option.map (fun message -> callKey message.id task.call_id)
            |> Option.defaultValue ("task/" + task.id)
          target = CallTargetView.Tool task.name
          state = callState task.state
          sequence = issuing |> Option.map _.sequence |> Option.defaultValue 0L
          arguments = Some task.arguments
          result = result
          problem = problem
          summary = Some task.summary
          approval =
            if task.state = TaskRunState.Waiting then
                Some awaitingUser
            else
                None }

    /// The model request of a streaming turn.
    let modelCall session turn sequence (state: CallRunState) (problem: string option) : CallSnapshot =
        { session = session
          call = turn
          target = CallTargetView.Model
          state = state
          sequence = sequence
          arguments = None
          result = None
          problem = problem
          summary = None
          approval = None }
