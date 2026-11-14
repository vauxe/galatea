namespace Galatea.App

open System
open Galatea.Core
open Galatea.Json
open Galatea.Runtime
open Galatea.Protocol
open ResultWorkflow

module ClientProjection =
    /// The one mapping between Runtime Session states and wire states.
    let ofRuntimeState (state: SessionState) =
        match state with
        | SessionState.Ended -> SessionRunState.Ended
        | SessionState.Blocked -> SessionRunState.Blocked
        | SessionState.Paused -> SessionRunState.Paused
        | SessionState.Stopped -> SessionRunState.Stopped
        | SessionState.Running -> SessionRunState.Running
        | SessionState.Runnable -> SessionRunState.Runnable
        | SessionState.Waiting -> SessionRunState.Waiting
        | SessionState.Idle -> SessionRunState.Idle

    /// Wire states without a Runtime counterpart have no Runtime state.
    let toRuntimeState (state: SessionRunState) =
        match state with
        | SessionRunState.Ended -> Some SessionState.Ended
        | SessionRunState.Blocked -> Some SessionState.Blocked
        | SessionRunState.Paused -> Some SessionState.Paused
        | SessionRunState.Stopped -> Some SessionState.Stopped
        | SessionRunState.Running -> Some SessionState.Running
        | SessionRunState.Runnable -> Some SessionState.Runnable
        | SessionRunState.Waiting -> Some SessionState.Waiting
        | SessionRunState.Idle -> Some SessionState.Idle
        | _ -> None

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
                { kind = ContentPartKind.Text
                  text = Some(ExactText.value value)
                  digest = None
                  media_type = None
                  byte_length = None
                  preview = None }
            | ContentPart.Reference value
            | ContentPart.Media value
            | ContentPart.Image(value, _) as part ->
                let kind =
                    match part with
                    | ContentPart.Media _
                    | ContentPart.Image _ -> ContentPartKind.Media
                    | _ -> ContentPartKind.Reference

                { kind = kind
                  text = None
                  digest = Some(ExactContentRef.digest value |> ContentDigest.toText)
                  media_type = Some(ExactContentRef.mediaType value)
                  byte_length = Some(ExactContentRef.byteLength value)
                  preview = ExactContentRef.preview value |> Option.map ExactText.value })

    let private approvalSnapshot (approval: ToolApproval) : ApprovalSnapshot =
        { reviewer = ApprovalMode.key approval.reviewer
          status = ApprovalStatus.key approval.status
          rationale = approval.rationale }

    let private goalControlText revision definition =
        match definition with
        | Some definition -> sprintf "Set goal (revision %d): %s" revision (ExactText.value definition)
        | None -> sprintf "Clear goal (revision %d)" revision

    /// Readable text for a committed Session control.
    let private controlText operation =
        match operation with
        | SessionControl.Pause -> "Pause"
        | SessionControl.Compact -> "Compact"
        | SessionControl.WithdrawInput input -> "Withdraw input " + EntryId.toText input
        | SessionControl.Rewind before -> "Rewind before input " + EntryId.toText before
        | SessionControl.Fork(selector, None) -> "Fork " + selector
        | SessionControl.Fork(selector, Some before) ->
            sprintf "Fork %s before input %s" selector (EntryId.toText before)
        | SessionControl.Resume -> "Resume"
        | SessionControl.Cancel -> "Cancel"
        | SessionControl.Close -> "Close"
        | SessionControl.Budget tokens -> sprintf "Set budget to %d tokens" tokens
        | SessionControl.Bind _ -> "Change binding"
        | SessionControl.Goal(revision, definition) -> goalControlText revision definition

    /// The preview limit of summary detail in retained history, matching the history argument cap.
    let private historyPreviewBytes = 4096L

    /// Bounds each field of a host summary once, for every projection.
    let private bounded previewBytes (summary: CallSummary) : ToolSummary =
        let line (value: string) =
            let collapsed = Text.RegularExpressions.Regex.Replace(value, @"\s+", " ").Trim()

            UnicodeText.prefixUtf8Bytes 512L collapsed

        { action = line summary.action
          subject = summary.subject |> Option.map line
          outcome = summary.outcome |> Option.map line
          detail = summary.detail |> Option.map (ContentPreview.text previewBytes) }

    /// The summary of a tool Call from its latest outcome. A problem text replaces the tool's outcome.
    let private toolSummary
        previewBytes
        (summarize: CallId -> ToolRequest -> string option -> CallSummary)
        (id: CallId)
        (tool: ToolRequest)
        (outcome: CallOutcome<InvocationOutput> option)
        =
        let returned, problem =
            match outcome with
            | Some(CallOutcome.Returned(InvocationOutput.Tool(Some body))) ->
                AgentContent.parts body
                |> List.tryPick (function
                    | ContentPart.Text value -> Some(ExactText.value value)
                    | _ -> None),
                None
            | Some(CallOutcome.Refused detail)
            | Some(CallOutcome.Failed detail)
            | Some(CallOutcome.Indeterminate detail) -> None, CallSummary.firstLine (Content.preview detail.detail)
            | _ -> None, None

        let summary = summarize id tool returned

        bounded
            previewBytes
            { summary with
                outcome = problem |> Option.orElse summary.outcome }

    let private baseConversationItem (session: SessionId) (record: ConversationRecord) kind label body =
        let contentParts = body |> Option.map parts |> Option.defaultValue []

        { id = record.id
          record = Some(RecordId.create record.id)
          session = SessionId.toText session
          sequence = record.position
          recorded_at_ms = record.recordedAt
          kind = kind
          label = label
          tool =
            record.call
            |> Option.bind (fun call ->
                match call.target with
                | CallTarget.Tool(tool, _) -> Some tool.name
                | _ -> None)
          text = body |> Option.map Content.preview
          state = None
          call = None
          turn = None

          source = None
          parts = contentParts
          part_count = contentParts.Length
          arguments = None
          summary = None
          metadata = None
          availability =
            if body.IsSome then
                ContentAvailability.Exact
            else
                ContentAvailability.Unavailable }

    let conversation (session: SessionId) (record: ConversationRecord) =
        let baseItem = baseConversationItem session record

        match record.payload with
        | ConversationPayload.Unavailable ->
            let key = ConversationKind.key record.kind
            baseItem (ItemKind.ofKey key) key None
        | ConversationPayload.Control control ->
            { baseItem ItemKind.Control "Control" None with
                id = "input:" + record.id
                source = Some(InputSource.key control.source)
                text = Some(controlText control.operation)
                metadata =
                    match control.operation with
                    | SessionControl.WithdrawInput input ->
                        Some
                            { ItemMetadata.empty with
                                withdrawn_input = Some(EntryId.toText input) }
                    | _ -> None
                availability = ContentAvailability.Exact }
        | ConversationPayload.Input input ->
            let kind, metadata =
                match input.kind with
                | InputKind.Message when input.source = InputSource.User ->
                    ItemKind.User,
                    Some
                        { ItemMetadata.empty with
                            starts_turn = Some record.startsTurn }
                | InputKind.Message -> ItemKind.Message, None
                | InputKind.ContextOnly value ->
                    let shell =
                        match StrictJson.decode<ShellCapture> value with
                        | Ok parsed when parsed <> ShellCapture.empty ->
                            Some
                                { ItemMetadata.empty with
                                    shell = Some parsed }
                        | _ -> None

                    ItemKind.Context, shell
                | InputKind.ToolResult _ -> ItemKind.ToolResult, None
                | InputKind.Notice -> ItemKind.Control, None
                | _ -> ItemKind.Input, None

            let label =
                if kind = ItemKind.User && input.source = InputSource.User then
                    "You"
                elif kind = ItemKind.Message then
                    "Agent message"
                else
                    kind.key

            { baseItem kind label (Some input.content) with
                id = "input:" + record.id
                source = Some(InputSource.key input.source)
                metadata = metadata
                state =
                    if kind = ItemKind.User then
                        record.inputState |> Option.map ItemState.ofKey
                    else
                        None }
        | ConversationPayload.Call(call, state) ->
            let kind, label, body, arguments =
                match call.target with
                | CallTarget.Model -> ItemKind.Model, "Model", None, None
                | CallTarget.Tool(tool, _) -> ItemKind.Tool, tool.name, None, Some(ExactText.value tool.arguments)

            { baseItem kind label body with
                id = "call:" + record.id
                state = Some(ItemState.ofKey state)
                call = Some(CallId.toText call.id)
                turn = call.parent |> Option.map CallId.toText
                arguments = arguments
                metadata =
                    if call.target = CallTarget.Model then
                        Some
                            { ItemMetadata.empty with
                                included_inputs = Some(record.includedInputs |> List.map EntryId.toText) }
                    else
                        record.approval
                        |> Option.map (fun approval ->
                            { ItemMetadata.empty with
                                approval = Some(approvalSnapshot approval) })
                availability =
                    if body.IsSome || kind <> ItemKind.Reply then
                        ContentAvailability.Exact
                    else
                        ContentAvailability.Unavailable }
        | ConversationPayload.CallObservation observation ->
            let kind, body, state =
                match observation.outcome with
                | Some(CallOutcome.Returned(InvocationOutput.Tool body)) ->
                    ItemKind.Observation, body, ItemState.Returned
                | Some(CallOutcome.Returned(InvocationOutput.Model response)) when
                    (observation.request
                     |> Option.exists (fun request -> request.purpose = ModelPurpose.Respond))
                    && (response.items
                        |> List.exists (function
                            | ModelItem.Text _ -> true
                            | _ -> false))
                    ->
                    ItemKind.Assistant, None, ItemState.Complete
                | Some(CallOutcome.Returned(InvocationOutput.Model _)) -> ItemKind.Observation, None, ItemState.Returned
                | Some(CallOutcome.Failed problem) -> ItemKind.Observation, Some problem.detail, ItemState.Failed
                | Some(CallOutcome.Refused problem) -> ItemKind.Observation, Some problem.detail, ItemState.Refused
                | Some(CallOutcome.Indeterminate problem) ->
                    ItemKind.Observation, Some problem.detail, ItemState.Indeterminate
                | None -> ItemKind.Observation, None, ItemState.Running

            let modelText, modelParts =
                match observation.outcome with
                | Some(CallOutcome.Returned(InvocationOutput.Model response)) when kind = ItemKind.Assistant ->
                    let values =
                        response.items
                        |> List.choose (function
                            | ModelItem.Text value -> Some value
                            | _ -> None)

                    Some(values |> List.map Content.preview |> String.concat ""), values |> List.collect parts
                | _ -> None, []

            let item =
                baseItem kind (if kind = ItemKind.Assistant then "Assistant" else "Result") body

            { item with
                id =
                    if kind = ItemKind.Assistant then
                        "stream:" + CallId.toText observation.id
                    else
                        "observation:" + record.id
                text = modelText |> Option.orElse item.text
                parts = if kind = ItemKind.Assistant then modelParts else item.parts
                part_count =
                    if kind = ItemKind.Assistant then
                        modelParts.Length
                    else
                        item.part_count
                state = Some state
                call = Some(CallId.toText observation.id)
                turn = Some(CallId.toText observation.id)
                metadata =
                    match record.approval with
                    | Some approval ->
                        Some
                            { ItemMetadata.empty with
                                approval = Some(approvalSnapshot approval) }
                    | None ->
                        observation.request
                        |> Option.map (fun request ->
                            { ItemMetadata.empty with
                                included_inputs = Some(request.inputs |> List.map EntryId.toText) })
                availability =
                    if kind = ItemKind.Assistant || body.IsSome then
                        ContentAvailability.Exact
                    else
                        ContentAvailability.Unavailable }

    let private projectEntries detail record (entry: HistoryItem) =
        match record.payload, record.call with
        | ConversationPayload.CallObservation observation, Some { target = CallTarget.Tool(tool, _) } when not detail ->
            [ { entry with
                  id = "call:" + CallId.toText observation.id
                  kind = ItemKind.Tool
                  label = tool.name
                  tool = Some tool.name
                  arguments = Some(ExactText.value tool.arguments)
                  state = entry.state
                  call = Some(CallId.toText observation.id)
                  availability =
                      if entry.text.IsSome then
                          ContentAvailability.Exact
                      else
                          entry.availability } ]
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
                          kind = ItemKind.Reasoning
                          label = "Reasoning"
                          text = Some summary
                          parts = []
                          part_count = 0
                          state = Some ItemState.Complete
                          availability = ContentAvailability.Exact } ]
                | _ -> [ entry ]
            | _ -> [ entry ]
        | _ -> [ entry ]

    /// Adds the tool summary to the history item of a tool Call.
    let private summarized summarize (record: ConversationRecord) (entry: HistoryItem) =
        match record.payload with
        | ConversationPayload.Call(({ target = CallTarget.Tool(tool, _) } as call), _) ->
            { entry with
                summary = Some(toolSummary historyPreviewBytes summarize call.id tool None) }
        | ConversationPayload.CallObservation observation when entry.kind = ItemKind.Tool ->
            match record.call with
            | Some({ target = CallTarget.Tool(tool, _) } as call) ->
                { entry with
                    summary = Some(toolSummary historyPreviewBytes summarize call.id tool observation.outcome) }
            | _ -> entry
        | _ -> entry

    let conversationEntries summarize session detail (record: ConversationRecord) =
        if not detail && (record.purpose = Some CallPurpose.HostReview) then
            []
        else
            conversation session record
            |> projectEntries detail record
            |> List.map (summarized summarize record)

    let conversationEntry summarize session identity record =
        let entry = conversation session record

        match identity with
        | None -> Some(summarized summarize record entry)
        | Some identity ->
            let find detail =
                projectEntries detail record entry
                |> List.tryFind (fun item -> item.id = identity)

            find true
            |> Option.orElseWith (fun () -> find false)
            |> Option.map (summarized summarize record)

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
                    ContentAvailability.Chunked
                else
                    item.availability }

    /// Read source text across inline and retained parts without materializing the whole reply.
    let recordText readReference (item: HistoryItem) field (offset: int64) maximum =
        result {
            do! check (offset >= 0L && maximum >= 1 && maximum <= 16_384) "Record text bounds are invalid."

            let inlinePart text =
                { kind = ContentPartKind.Text
                  text = Some text
                  digest = None
                  media_type = None
                  byte_length = None
                  preview = None }

            let required value =
                value |> ofOption "This field has no retained text."

            let! parts =
                match field with
                | RecordField.Text when not item.parts.IsEmpty -> Ok item.parts
                | RecordField.Text -> required item.text |> Result.map (inlinePart >> List.singleton)
                | RecordField.Arguments -> required item.arguments |> Result.map (inlinePart >> List.singleton)
                | RecordField.Part index when index >= 0 ->
                    item.parts |> List.tryItem index |> required |> Result.map List.singleton
                | RecordField.Part _ -> Error "Part index is invalid."

            let! segments =
                parts
                |> traverse (fun part ->
                    match part.kind, part.text, part.byte_length with
                    | ContentPartKind.Text, Some text, _ ->
                        let bytes = Utf8.encode text
                        Ok(int64 bytes.Length, fun start count -> Ok bytes[int start .. int start + count - 1])
                    | ContentPartKind.Reference, _, Some length ->
                        Ok(length, fun start count -> readReference part start count)
                    | _ -> Error "This field contains non-text media; open its content separately.")

            let total = segments |> List.sumBy fst

            do! check (offset <= total) "Record text offset exceeds its length."

            let count = int (min (total - offset) (int64 (max 4 maximum)))
            let bytes = ResizeArray<byte>(count)
            let mutable position = 0L

            for length, read in segments do
                let start = max 0L (offset - position)
                let available = max 0L (length - start)
                let take = int (min available (int64 (count - bytes.Count)))

                if take > 0 then
                    let! part = read start take
                    bytes.AddRange part

                position <- position + length

            let bytes = bytes.ToArray()

            do! check (bytes.Length = count) "Retained text is incomplete."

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

            do! check (text.IsSome && (ending <> 0 || count = 0)) "Retained text is not valid UTF-8 at this offset."

            do!
                check
                    (ending = limit || limit <> count || offset + int64 count <> total)
                    "Retained text ends in incomplete UTF-8."

            return
                { RecordTextSlice.entry = item.id
                  field = field
                  range_start = offset
                  range_end = offset + int64 ending
                  total_bytes = total
                  complete = offset + int64 ending = total
                  text = text.Value }
        }

    let call limits summarize (call: Call) (observation: CallObservation option) state =
        let preview body =
            Content.preview body |> ContentPreview.text limits.maxPreviewUtf8Bytes

        let target =
            match call.target with
            | CallTarget.Model ->
                match observation |> Option.bind _.request |> Option.map _.purpose with
                | Some(ModelPurpose.Compact _) -> CallTargetView.Compaction
                | _ -> CallTargetView.Model
            | CallTarget.Tool(tool, _) -> CallTargetView.Tool tool.name

        let result, problem =
            match observation |> Option.bind _.outcome with
            | Some(CallOutcome.Returned(InvocationOutput.Tool body)) -> body |> Option.map preview, None
            | Some(CallOutcome.Refused detail)
            | Some(CallOutcome.Failed detail)
            | Some(CallOutcome.Indeterminate detail) -> None, Some(preview (detail.detail))
            | _ -> None, None

        { session = SessionId.toText call.session
          call = CallId.toText call.id
          target = target
          state =
            match state with
            | CallState.Admitted -> CallRunState.Admitted
            | CallState.Running -> CallRunState.Running
            | CallState.Settled -> CallRunState.Settled
            | CallState.Blocked -> CallRunState.Blocked
          sequence = observation |> Option.map _.position |> Option.defaultValue call.position

          arguments =
            match call.target with
            | CallTarget.Tool(tool, _) ->
                Some(ExactText.value tool.arguments |> ContentPreview.text limits.maxPreviewUtf8Bytes)
            | _ -> None
          result = result
          problem = problem
          summary =
            match call.target with
            | CallTarget.Tool(tool, _) ->
                Some(
                    toolSummary limits.maxPreviewUtf8Bytes summarize call.id tool (observation |> Option.bind _.outcome)
                )
            | _ -> None
          approval = None }

    let withApproval (approval: ToolApproval option) (snapshot: CallSnapshot) =
        { snapshot with
            approval = approval |> Option.map approvalSnapshot
            sequence = max snapshot.sequence (approval |> Option.map _.position |> Option.defaultValue 0L) }

    let session limits summarize window (status: SessionStatus) =
        let session = status.session

        { session = SessionId.toText session.id
          selector = session.selector
          title = session.title
          preview = status.preview
          parent =
            session.assignment
            |> Option.map (fun assignment -> SessionId.toText assignment.parent)
          state = ofRuntimeState status.state
          goal = status.goal |> Option.map GoalPresentation.snapshot
          question =
            status.question
            |> Option.map (fun question ->
                { id = CallId.toText question.id
                  text = question.text
                  options = question.options })
          binding =
            { model = session.binding.model
              reasoning_effort = session.binding.reasoningEffort
              workdir = session.binding.workingDirectory
              tools = Set.toList session.binding.tools }
          budget_owner = SessionId.toText status.budgetOwner
          budget_limit = status.budgetLimit
          balance =
            status.budgetLimit
            |> Option.map (fun budget -> max 0L (budget - status.tokensCharged))
          instance = ""
          revision = 0L
          active_calls =
            status.activeCalls
            |> List.map (fun (operation, observation, state) ->
                call limits summarize operation observation state
                |> withApproval (status.approvals.TryFind operation.id))
          history_position = status.historyPosition
          path_position = status.pathPosition
          tokens_charged = status.tokensCharged
          blocked_calls = status.blockedCalls |> List.map CallId.toText
          running_calls = status.runningCalls
          context =
            { estimated_tokens = None
              window_tokens = window } }
