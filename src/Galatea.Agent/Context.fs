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

type ContextConsumer =
    { kind: string
      label: string
      estimatedTokens: int64 }

type ContextBreakdown =
    { contextWindow: int64
      reservedOutput: int64
      usableWindow: int64
      estimatedInput: int64
      anchoredToReported: bool
      systemInstructionsTokens: int64
      builtinToolsTokens: int64
      mcpToolsTokens: int64
      userTokens: int64
      assistantTokens: int64
      toolResultsTokens: int64
      summaryAndNoticesTokens: int64
      microcompactedResults: int
      imageParts: int
      spent: Usage
      topConsumers: ContextConsumer list }

[<RequireQualifiedAccess>]
type internal ContextView =
    | Full of reportedInputAnchor: MessageId option
    | Microcompacted of cutoff: MessageId

    member this.Cutoff =
        match this with
        | Full _ -> None
        | Microcompacted id -> Some id

    member this.ReportedInputAnchor =
        match this with
        | Full anchor -> anchor
        | Microcompacted _ -> None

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
        | Part.Diff _ -> 0L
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
        let messages =
            match messages with
            | { id = MessageId "compaction-prefix" } :: rest -> rest
            | _ -> messages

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

    let private toolChars (tool: ToolSpec) =
        int64 tool.name.Length
        + int64 tool.description.Length
        + int64 tool.schema.Length

    let private messageTokens (message: Message) =
        charsToTokens (bodyChars message.body) + messageOverhead

    /// A reported count covers the input before its assistant turn. Replay that turn and the suffix.
    let private estimateWithAnchor anchor instructionLength tools (messages: Message list) =
        let fixedTokens =
            charsToTokens (int64 instructionLength + List.sumBy toolChars tools)

        let anchored =
            anchor
            |> Option.bind (fun id ->
                match messages |> List.skipWhile (fun message -> message.id <> id) with
                | ({ body = MessageBody.Assistant turn } :: _ as suffix) when turn.usage.input > 0L ->
                    Some(max turn.usage.input fixedTokens + List.sumBy messageTokens suffix)
                | _ -> None)

        match anchored with
        | Some tokens -> tokens, true
        | None -> fixedTokens + List.sumBy messageTokens messages, false

    let internal estimateInput anchor instructionLength tools messages =
        estimateWithAnchor anchor instructionLength tools messages |> fst

    let estimate anchor (request: ModelRequest) =
        estimateInput anchor request.instructions.Length request.tools request.messages

    let internal breakdown window reserved instructionLength tools mcpPrefix (view: ContextView) path spent =
        let messages = applyMicrocompact view.Cutoff path

        let estimated, anchored =
            estimateWithAnchor view.ReportedInputAnchor instructionLength tools messages

        let mutable builtinChars = 0L
        let mutable mcpChars = Map.empty
        let mutable user = 0L
        let mutable assistant = 0L
        let mutable results = 0L
        let mutable other = 0L
        let mutable images = 0
        let mutable top = []

        let includeConsumer kind label estimatedTokens =
            top <-
                { kind = kind
                  label = label
                  estimatedTokens = estimatedTokens }
                :: top
                |> List.sortByDescending _.estimatedTokens
                |> List.truncate 5

        for tool in tools do
            let size = toolChars tool

            match mcpPrefix tool.name with
            | None -> builtinChars <- builtinChars + size
            | Some prefix -> mcpChars <- mcpChars |> Map.change prefix (fun prior -> Some(defaultArg prior 0L + size))

        for KeyValue(prefix, size) in mcpChars do
            includeConsumer "mcp" prefix (charsToTokens size)

        for message in messages do
            let tokens = messageTokens message

            let parts =
                match message.body with
                | MessageBody.Input(Source.User, parts) ->
                    user <- user + tokens
                    parts
                | MessageBody.Assistant turn ->
                    assistant <- assistant + tokens
                    turn.parts
                | MessageBody.Result(call, reply) ->
                    results <- results + tokens
                    let (MessageId id) = message.id
                    includeConsumer "tool_result" (call + " · " + id) tokens

                    match reply with
                    | TaskReply.Finished(Outcome.Returned parts) -> parts
                    | _ -> []
                | MessageBody.Input(_, parts) ->
                    other <- other + tokens
                    parts
                | MessageBody.Summary _
                | MessageBody.Notice _ ->
                    other <- other + tokens
                    []

            for part in parts do
                match part with
                | Part.Image(FileRef file, _) ->
                    images <- images + 1
                    includeConsumer "image" file (charsToTokens (partChars part))
                | Part.Saved(FileRef file, _) -> includeConsumer "attachment" file (charsToTokens (partChars part))
                | _ -> ()

        let compacted =
            List.fold2
                (fun count original active ->
                    if obj.ReferenceEquals(original, active) then
                        count
                    else
                        count + 1)
                0
                path
                messages

        { contextWindow = window
          reservedOutput = reserved
          usableWindow = max 0L (window - reserved)
          estimatedInput = estimated
          anchoredToReported = anchored
          systemInstructionsTokens = charsToTokens (int64 instructionLength)
          builtinToolsTokens = charsToTokens builtinChars
          mcpToolsTokens = mcpChars |> Map.values |> Seq.sum |> charsToTokens
          userTokens = user
          assistantTokens = assistant
          toolResultsTokens = results
          summaryAndNoticesTokens = other
          microcompactedResults = compacted
          imageParts = images
          spent = spent
          topConsumers = top }

    /// Compact when the request plus the reserved output would reach the context window.
    let needsCompaction (window: int64) (reservedOutput: int64) (estimatedInput: int64) =
        estimatedInput + reservedOutput >= window
