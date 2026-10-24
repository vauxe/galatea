namespace Galatea.App

open System
open System.Text.Json
open Galatea.Core
open Galatea.Runtime
open Galatea.Protocol

module ClientPresentation =
    let notice (input: Input) =
        Notification.Control(
            SessionId.toText input.session,
            EntryId.toText input.id,
            input.position,
            Content.preview input.content
        )

    let replies session (observation: CallObservation) bodies =
        let turn = CallId.toText observation.id

        bodies
        |> List.mapi (fun index body ->
            Notification.Reply(
                SessionId.toText session,
                sprintf "%s:reply:%010d" turn index,
                observation.position,
                Content.preview body,
                Some turn
            ))

    let private parts body =
        AgentContent.parts body
        |> List.map (function
            | ContentPart.Text value ->
                { kind = "text"
                  text = Some(ExactText.value value)
                  digest = None
                  media_type = None
                  byte_length = None
                  preview = None }
            | ContentPart.Reference value
            | ContentPart.Media value as part ->
                let kind =
                    match part with
                    | ContentPart.Media _ -> "media"
                    | _ -> "reference"

                { kind = kind
                  text = None
                  digest = Some(ExactContentRef.digest value |> ContentDigest.toText)
                  media_type = Some(ExactContentRef.mediaType value)
                  byte_length = Some(ExactContentRef.byteLength value)
                  preview = ExactContentRef.preview value |> Option.map ExactText.value })

    let conversation (session: SessionId) (record: ConversationRecord) =
        let baseItem kind label body =
            let contentParts = body |> Option.map parts |> Option.defaultValue []

            { id = record.id
              record = record.id
              session = SessionId.toText session
              sequence = record.position
              recorded_at_ms = record.recordedAt
              kind = kind
              label = label
              text = body |> Option.map Content.preview
              state = None
              call = None
              turn = None

              source = None
              parts = contentParts
              part_count = contentParts.Length
              arguments = None
              metadata = None
              availability = if body.IsSome then "exact" else "unavailable" }

        match record.payload with
        | ConversationPayload.Unavailable -> baseItem record.kind record.kind None
        | ConversationPayload.Control control ->
            { baseItem "control" "Control" None with
                id = "input:" + record.id
                source = Some(InputSource.key control.source)
                text = Some(sprintf "%A" control.operation)
                metadata =
                    match control.operation with
                    | SessionControl.WithdrawInput input ->
                        Some(JsonSerializer.SerializeToElement {| withdrawn_input = EntryId.toText input |})
                    | _ -> None
                availability = "exact" }
        | ConversationPayload.Input input ->
            let kind, metadata =
                match input.kind with
                | InputKind.Message when input.source = InputSource.User -> "user", None
                | InputKind.Message -> "message", None
                | InputKind.ContextOnly value ->
                    let parsed =
                        try
                            use document = JsonDocument.Parse value
                            Some(document.RootElement.Clone())
                        with :? JsonException ->
                            None

                    "context", parsed
                | InputKind.ToolResult _ -> "tool_result", None
                | InputKind.Notice -> "control", None
                | _ -> "input", None

            let label =
                if kind = "user" && input.source = InputSource.User then
                    "You"
                elif kind = "message" then
                    "Agent message"
                else
                    kind

            { baseItem kind label (Some input.content) with
                id = "input:" + record.id
                source = Some(InputSource.key input.source)
                metadata = metadata
                state = if kind = "user" then record.inputState else None }
        | ConversationPayload.Call(call, state) ->
            let kind, label, body, arguments =
                match call.target with
                | CallTarget.Model -> "model", "Model", None, None
                | CallTarget.Tool(tool, _) -> "tool", tool.name, None, Some(ExactText.value tool.arguments)

            { baseItem kind label body with
                id = "call:" + record.id
                state = Some state
                call = Some(CallId.toText call.id)
                turn = call.parent |> Option.map CallId.toText
                arguments = arguments
                metadata =
                    if call.target = CallTarget.Model then
                        Some(
                            JsonSerializer.SerializeToElement
                                {| included_inputs = record.includedInputs |> List.map EntryId.toText |}
                        )
                    else
                        None
                availability =
                    if body.IsSome || kind <> "reply" then
                        "exact"
                    else
                        "unavailable" }
        | ConversationPayload.CallObservation observation ->
            let kind, body, state =
                match observation.outcome with
                | Some(CallOutcome.Returned(InvocationOutput.Tool(ToolOutput.Content body))) ->
                    "observation", body, "returned"
                | Some(CallOutcome.Returned(InvocationOutput.Model response)) when
                    (observation.request
                     |> Option.exists (fun request -> request.purpose = ModelPurpose.Respond))
                    && (response.items
                        |> List.exists (function
                            | ModelItem.Text _ -> true
                            | _ -> false))
                    ->
                    "assistant", None, "complete"
                | Some(CallOutcome.Returned(InvocationOutput.Model _)) -> "observation", None, "returned"
                | Some(CallOutcome.Failed problem) -> "observation", Some problem.detail, "failed"
                | Some(CallOutcome.Refused problem) -> "observation", Some problem.detail, "refused"
                | Some(CallOutcome.Indeterminate problem) -> "observation", Some problem.detail, "indeterminate"
                | None -> "observation", None, "running"

            let modelText, modelParts =
                match observation.outcome with
                | Some(CallOutcome.Returned(InvocationOutput.Model response)) when kind = "assistant" ->
                    let values =
                        response.items
                        |> List.choose (function
                            | ModelItem.Text value -> Some value
                            | _ -> None)

                    Some(values |> List.map Content.preview |> String.concat ""), values |> List.collect parts
                | _ -> None, []

            let item = baseItem kind (if kind = "assistant" then "Assistant" else "Result") body

            { item with
                id =
                    if kind = "assistant" then
                        "stream:" + CallId.toText observation.id
                    else
                        "observation:" + record.id
                text = modelText |> Option.orElse item.text
                parts = if kind = "assistant" then modelParts else item.parts
                part_count =
                    if kind = "assistant" then
                        modelParts.Length
                    else
                        item.part_count
                state = Some state
                call = Some(CallId.toText observation.id)
                turn = Some(CallId.toText observation.id)
                metadata =
                    observation.request
                    |> Option.map (fun request ->
                        JsonSerializer.SerializeToElement
                            {| included_inputs = request.inputs |> List.map EntryId.toText |})
                availability =
                    if kind = "assistant" || body.IsSome then
                        "exact"
                    else
                        "unavailable" }

    let private projectEntries detail record (entry: HistoryItem) =
        match record.payload, record.call with
        | ConversationPayload.CallObservation observation, Some { target = CallTarget.Tool(tool, _) } when not detail ->
            [ { entry with
                  id = "call:" + CallId.toText observation.id
                  kind = "tool"
                  label = tool.name
                  arguments = Some(ExactText.value tool.arguments)
                  state = entry.state
                  call = Some(CallId.toText observation.id)
                  availability = if entry.text.IsSome then "exact" else entry.availability } ]
        | ConversationPayload.CallObservation observation, _ ->
            match observation.outcome with
            | Some(CallOutcome.Returned(InvocationOutput.Model response)) when
                observation.request
                |> Option.exists (fun request -> request.purpose = ModelPurpose.Respond)
                ->
                match response.visibleReasoning with
                | Some summary when not (String.IsNullOrWhiteSpace summary) ->
                    [ entry
                      { entry with
                          id =
                              "stream:"
                              + CallId.toText observation.id

                              + ":reasoning"
                          kind = "reasoning"
                          label = "Reasoning"
                          text = Some summary
                          parts = []
                          part_count = 0
                          state = Some "complete"
                          availability = "exact" } ]
                | _ -> [ entry ]
            | _ -> [ entry ]
        | _ -> [ entry ]

    let conversationEntries session detail record =
        conversation session record |> projectEntries detail record

    let conversationEntry session identity record =
        let entry = conversation session record

        match identity with
        | None -> Some entry
        | Some identity ->
            let find detail =
                projectEntries detail record entry
                |> List.tryFind (fun item -> item.id = identity)

            find true |> Option.orElseWith (fun () -> find false)

    let compactConversation (item: HistoryItem) =
        let cap maximum =
            Option.map (ContentPreview.text maximum)

        let compact =
            { item with
                text = cap 4096L item.text
                arguments = cap 4096L item.arguments
                parts =
                    item.parts
                    |> List.truncate 32
                    |> List.map (fun part ->
                        { part with
                            text = cap 512L part.text
                            preview = cap 512L part.preview }) }

        { compact with
            availability =
                if
                    compact.text <> item.text
                    || compact.arguments <> item.arguments
                    || compact.parts <> item.parts
                then
                    "chunked"
                else
                    item.availability }

    /// Read source text across inline and retained parts without materializing the whole reply.
    let recordText readReference (item: HistoryItem) field (offset: int64) maximum =
        if offset < 0L || maximum < 1 || maximum > 16_384 then
            invalidOp "Record text bounds are invalid."

        let inlinePart text =
            { kind = "text"
              text = Some text
              digest = None
              media_type = None
              byte_length = None
              preview = None }

        let required value =
            value
            |> Option.defaultWith (fun () -> invalidOp "This field has no retained text.")

        let parts =
            match field with
            | "text" when not item.parts.IsEmpty -> item.parts
            | "text" -> [ inlinePart (required item.text) ]
            | "arguments" -> [ inlinePart (required item.arguments) ]
            | value when value.StartsWith("part:", StringComparison.Ordinal) ->
                match Int32.TryParse(value.Substring(5)) with
                | true, index when index >= 0 -> [ item.parts |> List.tryItem index |> required ]
                | _ -> invalidOp "Part index is invalid."
            | _ -> invalidOp "Unknown record text field."

        let segments =
            parts
            |> List.map (fun part ->
                match part.kind, part.text, part.byte_length with
                | "text", Some text, _ ->
                    let bytes = Utf8.encode text
                    int64 bytes.Length, fun start count -> bytes[int start .. int start + count - 1]
                | "reference", _, Some length -> length, fun start count -> readReference part start count
                | _ -> invalidOp "This field contains non-text media; open its content separately.")

        let total = segments |> List.sumBy fst

        if offset > total then
            invalidOp "Record text offset exceeds its length."

        let count = int (min (total - offset) (int64 (max 4 maximum)))
        let bytes = ResizeArray<byte>(count)
        let mutable position = 0L

        for length, read in segments do
            let start = max 0L (offset - position)
            let available = max 0L (length - start)
            let take = int (min available (int64 (count - bytes.Count)))

            if take > 0 then
                bytes.AddRange(read start take)

            position <- position + length

        let bytes = bytes.ToArray()

        if bytes.Length <> count then
            invalidOp "Retained text is incomplete."

        let firstWidth =
            if bytes.Length = 0 || bytes[0] < 0x80uy then 1
            elif bytes[0] &&& 0xE0uy = 0xC0uy then 2
            elif bytes[0] &&& 0xF0uy = 0xE0uy then 3
            else 4

        let mutable ending = min bytes.Length (max maximum firstWidth)
        let limit = ending
        let mutable text = None

        while text.IsNone && ending >= max 0 (limit - 3) do
            try
                text <- Some(Utf8.decode bytes[0 .. ending - 1])
            with :? Text.DecoderFallbackException ->
                ending <- ending - 1

        if text.IsNone || (ending = 0 && count > 0) then
            invalidOp "Retained text is not valid UTF-8 at this offset."

        if ending <> limit && limit = count && offset + int64 count = total then
            invalidOp "Retained text ends in incomplete UTF-8."

        { RecordTextSlice.entry = item.id
          field = field
          range_start = offset
          range_end = offset + int64 ending
          total_bytes = total
          complete = offset + int64 ending = total
          text = text.Value }

    let call limits (call: Call) (observation: CallObservation option) state =
        let preview body =
            Content.preview body |> ContentPreview.text limits.maxPreviewUtf8Bytes

        let target =
            match call.target with
            | CallTarget.Model ->
                match observation |> Option.bind _.request |> Option.map _.purpose with
                | Some(ModelPurpose.Compact _) -> "compact"
                | _ -> "model"
            | CallTarget.Tool(tool, _) -> tool.name

        let result, problem =
            match observation |> Option.bind _.outcome with
            | Some(CallOutcome.Returned(InvocationOutput.Tool(ToolOutput.Content body))) ->
                body |> Option.map preview, None
            | Some(CallOutcome.Refused detail)
            | Some(CallOutcome.Failed detail)
            | Some(CallOutcome.Indeterminate detail) -> None, Some(preview (detail.detail))
            | _ -> None, None

        { session = SessionId.toText call.session
          call = CallId.toText call.id
          target = target
          state =
            match state with
            | CallState.Admitted -> "admitted"
            | CallState.Running -> "running"
            | CallState.Settled -> "settled"
            | CallState.Blocked -> "blocked"
          sequence = observation |> Option.map _.position |> Option.defaultValue call.position

          arguments =
            match call.target with
            | CallTarget.Tool(tool, _) ->
                Some(ExactText.value tool.arguments |> ContentPreview.text limits.maxPreviewUtf8Bytes)
            | _ -> None
          result = result
          problem = problem }

    let session limits window (status: SessionStatus) =
        let session = status.session

        { session = SessionId.toText session.id
          selector = session.selector
          title = session.title
          preview = status.preview
          parent =
            session.assignment
            |> Option.map (fun assignment -> SessionId.toText assignment.parent)
          state = status.state
          goal = status.goal |> Option.map GoalPresentation.snapshot
          binding =
            { model = session.binding.model
              reasoning_effort = session.binding.reasoningEffort
              workdir = session.binding.workingDirectory
              tools = Set.toList session.binding.tools
              read_scope = session.binding.readScope
              write_scope = session.binding.writeScope }
          budget_owner = SessionId.toText status.budgetOwner
          budget_limit = status.budgetLimit
          balance =
            status.budgetLimit
            |> Option.map (fun budget -> max 0L (budget - status.tokensCharged))
          instance = ""
          revision = 0L
          active_calls =
            status.activeCalls
            |> List.map (fun (operation, observation, state) -> call limits operation observation state)
          history_position = status.historyPosition
          tokens_charged = status.tokensCharged
          blocked_calls = status.blockedCalls |> List.map CallId.toText
          running_calls = status.runningCalls
          context =
            { estimated_tokens = None
              window_tokens = window } }
