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
            + (turn.reasoning
               |> Option.map (fun text -> int64 text.Length)
               |> Option.defaultValue 0L)
        | MessageBody.Result(_, TaskReply.Finished(Outcome.Returned parts)) -> parts |> List.sumBy partChars
        | MessageBody.Result(_, TaskReply.Finished(Outcome.Failed text))
        | MessageBody.Result(_, TaskReply.Finished(Outcome.Denied text))
        | MessageBody.Result(_, TaskReply.Finished(Outcome.Unknown text)) -> int64 text.Length
        | MessageBody.Result(_, TaskReply.Finished Outcome.Cancelled)
        | MessageBody.Result(_, TaskReply.Started _) -> 0L
        | MessageBody.Summary text
        | MessageBody.Notice text -> int64 text.Length

    /// Per-message framing the provider adds around content.
    let private messageOverhead = 8L

    let private charsToTokens chars = (chars + 3L) / 4L

    /// Estimated input tokens. The latest assistant turn's reported input, when present,
    /// anchors the estimate; only messages after it are approximated.
    let estimate (request: ModelRequest) =
        let fixedTokens =
            charsToTokens (
                int64 request.instructions.Length
                + (request.tools
                   |> List.sumBy (fun tool -> int64 (tool.name.Length + tool.description.Length + tool.schema.Length)))
            )

        let approximate messages =
            messages
            |> List.sumBy (fun message -> charsToTokens (bodyChars message.body) + messageOverhead)

        let anchored =
            request.messages
            |> List.mapi (fun index message -> index, message)
            |> List.tryFindBack (fun (_, message) ->
                match message.body with
                | MessageBody.Assistant turn -> turn.usage.input > 0L
                | _ -> false)

        match anchored with
        | Some(index, { body = MessageBody.Assistant turn }) ->
            turn.usage.input
            + turn.usage.output
            + approximate (List.skip (index + 1) request.messages)
        | _ -> fixedTokens + approximate request.messages

    /// Compact when the request plus the reserved output would reach the context window.
    let needsCompaction (window: int64) (reservedOutput: int64) (estimatedInput: int64) =
        estimatedInput + reservedOutput >= window
