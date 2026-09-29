namespace Galatea.App

open System
open System.Text.Json
open Galatea.Core
open Galatea.Runtime
open Galatea.Protocol

module ClientPresentation =
    type HistoryPart =
        { kind: string
          text: string option
          digest: string option
          media_type: string option
          byte_length: int64 option
          preview: string option }

    type HistoryItem =
        { id: string
          record: string
          session: string
          sequence: int64
          recorded_at_ms: int64
          kind: string
          label: string
          text: string option
          state: string option
          call: string option
          turn: string option
          attempt: string option
          source: string option
          principal: string option
          channel: string option
          parts: HistoryPart list
          part_count: int
          arguments: string option
          metadata: JsonElement option
          availability: string }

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
              attempt = None
              source = None
              principal = None
              channel = None
              parts = body |> Option.map parts |> Option.defaultValue []
              part_count = body |> Option.map (parts >> List.length) |> Option.defaultValue 0
              arguments = None
              metadata = None
              availability = if body.IsSome then "exact" else "unavailable" }

        match record.payload with
        | ConversationPayload.Unavailable -> baseItem record.kind record.kind None
        | ConversationPayload.Input input ->
            let kind, metadata =
                match input.kind with
                | InputKind.Message -> "user", None
                | InputKind.ContextOnly value ->
                    let parsed =
                        try
                            use document = JsonDocument.Parse value
                            Some(document.RootElement.Clone())
                        with :? JsonException ->
                            None

                    "context", parsed
                | InputKind.ToolResult _ -> "tool_result", None
                | InputKind.PendingResult _ -> "pending_result", None
                | InputKind.Control -> "control", None
                | _ -> "input", None

            let source =
                match input.source.origin with
                | InputOrigin.Principal -> "principal"
                | InputOrigin.Session id -> "session:" + SessionId.toText id
                | InputOrigin.Call id -> "call:" + CallId.toText id
                | InputOrigin.Runtime value -> "runtime:" + value

            let label =
                if
                    kind = "user"
                    && input.source.principal = "operator"
                    && input.source.channel = "local"
                then
                    "You"
                elif kind = "user" then
                    "User"
                else
                    kind

            { baseItem kind label (Some input.content) with
                id = "input:" + record.id
                source = Some source
                principal = Some input.source.principal
                channel = Some input.source.channel
                metadata = metadata }
        | ConversationPayload.Call(call, state) ->
            let kind, label, body, arguments =
                match call.target with
                | CallTarget.Model -> "model", "Model", None, None
                | CallTarget.Tool(tool, _) -> "tool", tool.name, None, Some(ExactText.value tool.arguments)
                | CallTarget.Reply(body, goal) ->
                    if goal.IsSome then
                        "goal", "Goal update", Some body, None
                    else
                        "reply", "Assistant", Some body, None

            { baseItem kind label body with
                id = "call:" + record.id
                state = Some state
                call = Some(CallId.toText call.id)
                turn = call.parent |> Option.map CallId.toText
                arguments = arguments
                availability =
                    if body.IsSome || kind <> "reply" then
                        "exact"
                    else
                        "unavailable" }
        | ConversationPayload.Attempt attempt ->
            let kind, body, state =
                match attempt.outcome with
                | Some(CallOutcome.Returned(AttemptOutput.Content body)) -> "attempt", body, "returned"
                | Some(CallOutcome.Returned(AttemptOutput.Model response)) when
                    (attempt.request
                     |> Option.exists (fun request -> request.purpose = ModelPurpose.Respond))
                    && (response.items
                        |> List.exists (function
                            | ModelItem.Text _ -> true
                            | _ -> false))
                    ->
                    "assistant", None, "complete"
                | Some(CallOutcome.Returned(AttemptOutput.Model _)) -> "attempt", None, "returned"
                | Some(CallOutcome.Failed problem) -> "attempt", Some problem.detail, "failed"
                | Some(CallOutcome.Refused problem) -> "attempt", Some problem.detail, "refused"
                | Some(CallOutcome.Indeterminate problem) -> "attempt", Some problem.detail, "indeterminate"
                | Some(CallOutcome.RetryAt(_, problem)) -> "attempt", Some problem.detail, "retry"
                | None -> "attempt", None, "running"

            let modelText, modelParts =
                match attempt.outcome with
                | Some(CallOutcome.Returned(AttemptOutput.Model response)) when kind = "assistant" ->
                    let values =
                        response.items
                        |> List.choose (function
                            | ModelItem.Text value -> Some value
                            | _ -> None)

                    Some(values |> List.map Content.preview |> String.concat ""), values |> List.collect parts
                | _ -> None, []

            { baseItem kind (if kind = "assistant" then "Assistant" else "Attempt") body with
                id =
                    if kind = "assistant" then
                        "stream:" + CallId.toText attempt.call + ":" + AttemptId.toText attempt.id
                    else
                        "attempt:" + record.id
                text = modelText |> Option.orElse (body |> Option.map Content.preview)
                parts =
                    if kind = "assistant" then
                        modelParts
                    else
                        body |> Option.map parts |> Option.defaultValue []
                part_count =
                    if kind = "assistant" then
                        modelParts.Length
                    else
                        body |> Option.map (parts >> List.length) |> Option.defaultValue 0
                state = Some state
                call = Some(CallId.toText attempt.call)
                turn = Some(CallId.toText attempt.call)
                attempt = Some(AttemptId.toText attempt.id)
                availability =
                    if kind = "assistant" || body.IsSome then
                        "exact"
                    else
                        "unavailable" }

    let conversationEntries session detail record =
        let entry = conversation session record

        match record.payload, record.call with
        | ConversationPayload.Attempt attempt, Some { target = CallTarget.Tool(tool, _) } when not detail ->
            [ { entry with
                  id = "call:" + CallId.toText attempt.call
                  kind = "tool"
                  label = tool.name
                  arguments = Some(ExactText.value tool.arguments)
                  state = entry.state
                  call = Some(CallId.toText attempt.call)
                  availability = if entry.text.IsSome then "exact" else entry.availability } ]
        | ConversationPayload.Attempt attempt, _ ->
            match attempt.outcome with
            | Some(CallOutcome.Returned(AttemptOutput.Model response)) when
                attempt.request
                |> Option.exists (fun request -> request.purpose = ModelPurpose.Respond)
                ->
                match response.visibleReasoning with
                | Some summary when not (String.IsNullOrWhiteSpace summary) ->
                    [ entry
                      { entry with
                          id =
                              "stream:"
                              + CallId.toText attempt.call
                              + ":"
                              + AttemptId.toText attempt.id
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

        {| entry = item.id
           field = field
           range_start = offset
           range_end = offset + int64 ending
           total_bytes = total
           complete = offset + int64 ending = total
           text = text.Value |}

    let private require =
        function
        | Ok value -> value
        | Error error -> invalidOp (sprintf "%A" error)

    let session (store: Store) window (session: Session) =
        let controls = store.Controls session.id |> require
        let charged = store.BudgetUsage session.id |> require

        let calls =
            store.ActiveCalls()
            |> require
            |> List.filter (fun (call, _) -> call.session = session.id)

        { session = SessionId.toText session.id
          selector = session.selector
          title = session.title
          preview = store.SessionPreview session.id |> require
          parent =
            session.assignment
            |> Option.map (fun assignment -> SessionId.toText assignment.parent)
          state = store.SessionState session.id |> require
          goal = store.Goal session.id |> require |> Option.map GoalPresentation.snapshot
          binding =
            { model = session.binding.model
              reasoning_effort = session.binding.reasoningEffort
              workdir = session.binding.workingDirectory
              tools = Set.toList session.binding.tools
              read_scope = session.binding.readScope
              write_scope = session.binding.writeScope }
          budget_owner = store.BudgetOwner session.id |> require |> SessionId.toText
          budget_limit = controls.budget
          balance = controls.budget |> Option.map (fun budget -> max 0L (budget - charged))
          tokens_charged = charged
          blocked_calls =
            calls
            |> List.choose (fun (call, state) ->
                if state = "blocked" then
                    Some(CallId.toText call.id)
                else
                    None)
          running_calls = calls |> List.filter (fun (_, state) -> state = "running") |> List.length
          context =
            { estimated_tokens = None
              window_tokens = window } }

    let call limits (call: Call) (attempt: Attempt option) state =
        let preview body =
            Content.preview body |> ContentPreview.text limits.maxPreviewUtf8Bytes

        let target =
            match call.target with
            | CallTarget.Model ->
                match attempt |> Option.bind _.request |> Option.map _.purpose with
                | Some(ModelPurpose.Compact _) -> "compact"
                | Some(ModelPurpose.Assess _) -> "assessment"
                | _ -> "model"
            | CallTarget.Reply _ -> "reply"
            | CallTarget.Tool(tool, _) -> tool.name

        let result, problem, retry =
            match attempt |> Option.bind _.outcome with
            | Some(CallOutcome.Returned(AttemptOutput.Content body)) -> body |> Option.map preview, None, None
            | Some(CallOutcome.Refused detail)
            | Some(CallOutcome.Failed detail)
            | Some(CallOutcome.Indeterminate detail) -> None, Some(preview (detail.detail)), None
            | Some(CallOutcome.RetryAt(Instant due, detail)) ->
                None, Some(preview (detail.detail)), Some(DateTimeOffset.FromUnixTimeMilliseconds(due).ToString("O"))
            | _ -> None, None, None

        { session = SessionId.toText call.session
          call = CallId.toText call.id
          target = target
          state =
            match state with
            | CallState.Admitted -> "admitted"
            | CallState.Running -> "running"
            | CallState.Settled -> "settled"
            | CallState.Blocked -> "blocked"
          sequence = attempt |> Option.map _.position |> Option.defaultValue call.position
          attempt = attempt |> Option.map (fun value -> AttemptId.toText value.id)
          arguments =
            match call.target with
            | CallTarget.Tool(tool, _) ->
                Some(ExactText.value tool.arguments |> ContentPreview.text limits.maxPreviewUtf8Bytes)
            | _ -> None
          result = result
          problem = problem
          retry_at = retry }
