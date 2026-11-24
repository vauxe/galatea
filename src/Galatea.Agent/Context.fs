namespace Galatea.Agent

/// A tool as the model sees it.
type ToolSpec =
    { name: string
      description: string
      schema: string }

/// Everything one model request needs. Instructions are supplied on every request,
/// so compaction never removes them.
type ModelRequest =
    { settings: Settings
      instructions: string
      tools: ToolSpec list
      messages: Message list }

module Context =
    let microcompactKeepRecent = 6
    let microcompactThresholdChars = 1_000
    let microcompactTargetPercent = 80L

    /// The active path: from the head back to the latest Summary, oldest first.
    /// Queued input is not part of the tree until it is attached.
    let path (messages: Map<MessageId, Message>) (head: MessageId option) =
        let rec walk current acc =
            match current |> Option.bind (fun id -> Map.tryFind id messages) with
            | None -> acc
            | Some message ->
                match message.body with
                | MessageBody.Summary _ -> message :: acc
                | _ -> walk message.parent (message :: acc)

        walk head []

    let build settings instructions tools path =
        { settings = settings
          instructions = instructions
          tools = tools
          messages = path }

    let private partChars =
        function
        | Part.Text text -> int64 text.Length
        | Part.Saved(_, preview) -> int64 preview.Length
        // Providers bill images by dimensions; a fixed allowance keeps the estimate conservative.
        | Part.Image _ -> 6_000L

    let private bodyChars =
        function
        | MessageBody.Input(_, parts) -> parts |> List.sumBy partChars
        | MessageBody.Assistant turn ->
            (turn.parts |> List.sumBy partChars)
            + (turn.calls
               |> List.sumBy (fun call -> int64 (call.name.Length + call.arguments.Length)))
        | MessageBody.Result(_, TaskReply.Finished(Outcome.Returned parts)) -> parts |> List.sumBy partChars
        | MessageBody.Result(_, TaskReply.Finished(Outcome.Failed text))
        | MessageBody.Result(_, TaskReply.Finished(Outcome.Denied text))
        | MessageBody.Result(_, TaskReply.Finished(Outcome.Unknown text)) -> int64 text.Length
        | MessageBody.Result(_, TaskReply.Finished Outcome.Cancelled)
        | MessageBody.Result(_, TaskReply.Started _) -> 0L
        | MessageBody.Summary text
        | MessageBody.Notice text -> int64 text.Length

    let private isOversizedResult body =
        match body with
        | MessageBody.Result(_, TaskReply.Finished _) -> bodyChars body > int64 microcompactThresholdChars
        | _ -> false

    let selectMicrocompactCutoff (path: Message list) =
        if path.Length <= microcompactKeepRecent then
            None
        else
            path
            |> List.take (path.Length - microcompactKeepRecent)
            |> List.tryFindBack (fun message -> isOversizedResult message.body)
            |> Option.map _.id

    let applyMicrocompact (cutoff: MessageId option) (path: Message list) =
        match
            cutoff
            |> Option.bind (fun id -> path |> List.tryFindIndex (fun (message: Message) -> message.id = id))
        with
        | None -> path
        | Some last ->
            path
            |> List.mapi (fun index message ->
                match message.body with
                | MessageBody.Result(callId, _) when index <= last && isOversizedResult message.body ->
                    let (MessageId id) = message.id

                    let tombstone =
                        $"[Previous tool result cleared to save context (message %s{id}). Use session_history to read it if needed.]"

                    { message with
                        body = MessageBody.Result(callId, TaskReply.Finished(Outcome.Returned [ Part.Text tombstone ])) }
                | _ -> message)

    let internal trimForCompaction (messages: Message list) : Message list option =
        let length = messages.Length
        let drop = max 1 (length / 2)

        let kept =
            messages
            |> List.skip (min drop length)
            |> List.skipWhile (fun message ->
                match message.body with
                | MessageBody.Result _ -> true
                | _ -> false)

        match kept with
        | [] -> None
        | ({ body = MessageBody.Assistant _ } as first) :: _ ->
            let beginning =
                { first with
                    id = MessageId "compaction-prefix"
                    parent = None
                    body =
                        MessageBody.Input(
                            Source.Harness "compaction",
                            [ Part.Text "Earlier conversation was omitted to fit the context window." ]
                        ) }

            Some(beginning :: kept)
        | _ -> Some kept

    /// Per-message framing the provider adds around content.
    let private messageOverhead = 8L

    let private charsToTokens chars = (chars + 3L) / 4L

    /// Estimated input tokens. The latest assistant turn's reported input, when present,
    /// anchors the estimate, with the replayed turn and subsequent messages approximated.
    let internal estimateInput useReportedInput instructionLength tools messages =
        let fixedTokens =
            charsToTokens (
                int64 instructionLength
                + (tools
                   |> List.sumBy (fun tool -> int64 (tool.name.Length + tool.description.Length + tool.schema.Length)))
            )

        let approximate messages =
            messages
            |> List.sumBy (fun message -> charsToTokens (bodyChars message.body) + messageOverhead)

        let anchored =
            if useReportedInput then
                messages
                |> List.mapi (fun index message -> index, message)
                |> List.tryFindBack (fun (_, message) ->
                    match message.body with
                    | MessageBody.Assistant turn -> turn.usage.input > 0L
                    | _ -> false)
            else
                None

        match anchored with
        | Some(index, { body = MessageBody.Assistant turn }) ->
            max turn.usage.input fixedTokens + approximate (List.skip index messages)
        | _ -> fixedTokens + approximate messages

    let estimate (request: ModelRequest) =
        estimateInput true request.instructions.Length request.tools request.messages

    /// Compact when the request plus the reserved output would reach the context window.
    let needsCompaction (window: int64) (reservedOutput: int64) (estimatedInput: int64) =
        estimatedInput + reservedOutput >= window
