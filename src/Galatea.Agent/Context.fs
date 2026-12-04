namespace Galatea.Agent

/// A tool as the model sees it.
type ToolSpec =
    {
        name: string
        description: string
        schema: string
    }

/// Everything one model request needs. Instructions are supplied on every request,
/// so compaction never removes them.
type ModelRequest =
    {
        settings: Settings
        instructions: string
        tools: ToolSpec list
        messages: Message list
    }

type ContextConsumer =
    {
        kind: string
        label: string
        estimatedTokens: int64
    }

[<RequireQualifiedAccess>]
type CacheComparison =
    | FirstTurn
    | Summary
    | ModelChanged
    | MissingInput
    | Comparable of priorInputShortfall: int64

type CacheTurn =
    {
        messageId: MessageId
        model: string
        usage: Usage
        hitRate: float option
        comparison: CacheComparison
    }

type CacheAuditSummary =
    {
        recordedTurns: int
        comparablePairs: int
        latestHitRate: float option
        overallHitRate: float option
        totalUsage: Usage
        estimatedShortfall: int64
        notableShortfalls: int
    }

[<RequireQualifiedAccess>]
type internal CacheAuditEntry =
    | Summary
    | Assistant of MessageId * model: string * Usage

type ContextBreakdown =
    {
        contextWindow: int64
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
        cacheAudit: CacheAuditSummary
        spent: Usage
        topConsumers: ContextConsumer list
    }

type internal Microcompaction =
    {
        cutoff: MessageId
        cleared: Set<MessageId>
    }

[<RequireQualifiedAccess>]
type internal ContextView =
    | Full of reportedInputAnchor: MessageId option
    | Microcompacted of Microcompaction

    member this.Compaction =
        match this with
        | Full _ -> None
        | Microcompacted plan -> Some plan

    member this.Cutoff = this.Compaction |> Option.map _.cutoff

    member this.ReportedInputAnchor =
        match this with
        | Full anchor -> anchor
        | Microcompacted _ -> None

type RequestPreview =
    {
        session: Session
        request: ModelRequest
        frozen: bool
        cutoff: MessageId option
        cleared: Set<MessageId>
        summaryBoundary: MessageId option
        queuedInputs: Message list
        suspended: bool
        contextWindow: int64
        reservedOutput: int64
        estimatedInput: int64
        anchored: bool
        cacheSummary: CacheAuditSummary
        cacheTurns: CacheTurn list
    }

module Context =
    let notableShortfallThreshold = 1024L

    let internal cacheAudit entries =
        let fraction read input =
            if input > 0L then Some(float read / float input) else None

        let mutable previous = Error CacheComparison.FirstTurn
        let mutable usage = Usage.zero
        let mutable reportedInput = 0L
        let mutable reportedRead = 0L
        let mutable pairs = 0
        let mutable notable = 0
        let mutable shortfall = 0L

        let turns =
            [
                for entry in entries do
                    match entry with
                    | CacheAuditEntry.Summary -> previous <- Error CacheComparison.Summary
                    | CacheAuditEntry.Assistant(id, model, current) ->
                        usage <- Usage.add usage current

                        let comparison =
                            if current.input <= 0L then
                                previous <- Error CacheComparison.MissingInput
                                CacheComparison.MissingInput
                            else
                                reportedInput <- reportedInput + current.input
                                reportedRead <- reportedRead + current.cacheRead
                                let prior = previous
                                previous <- Ok(model, current.input)

                                match prior with
                                | Error reset -> reset
                                | Ok(priorModel, _) when priorModel <> model -> CacheComparison.ModelChanged
                                | Ok(_, input) ->
                                    pairs <- pairs + 1
                                    let gap = max 0L (min input current.input - current.cacheRead)

                                    if gap > notableShortfallThreshold then
                                        notable <- notable + 1
                                        shortfall <- shortfall + gap

                                    CacheComparison.Comparable gap

                        yield
                            {
                                messageId = id
                                model = model
                                usage = current
                                hitRate = fraction current.cacheRead current.input
                                comparison = comparison
                            }
            ]

        {
            recordedTurns = turns.Length
            comparablePairs = pairs
            latestHitRate = turns |> List.tryLast |> Option.bind _.hitRate
            overallHitRate = fraction reportedRead reportedInput
            totalUsage = usage
            estimatedShortfall = shortfall
            notableShortfalls = notable
        },
        turns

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
        {
            settings = settings
            instructions = instructions
            tools = tools
            messages = path
        }

    let private partChars =
        function
        | Part.Text text -> int64 text.Length
        | Part.TodoList items -> int64 (TodoItem.confirmation items).Length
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

    let internal selectMicrocompaction retainedResult (previous: Microcompaction option) (path: Message list) =
        let messages = List.toArray path
        let eligible = messages.Length - microcompactKeepRecent

        let pinned =
            previous
            |> Option.bind (fun plan -> messages |> Array.tryFindIndex (fun message -> message.id = plan.cutoff))
            |> Option.defaultValue -1

        let mutable cleared =
            previous |> Option.map _.cleared |> Option.defaultValue Set.empty

        let mutable last = pinned
        let mutable latestResults = Map.empty

        let rec issuingTurn index =
            if index < 0 then
                -1, Map.empty
            else
                match messages[index].body with
                | MessageBody.Assistant turn ->
                    index,
                    ((Map.empty, turn.calls)
                     ||> List.fold (fun byId call -> Map.add call.id call byId))
                | _ -> issuingTurn (index - 1)

        let mutable issuer = eligible, Map.empty

        for index in eligible - 1 .. -1 .. pinned + 1 do
            let message = messages[index]

            match message.body with
            | MessageBody.Result(callId, TaskReply.Finished outcome) ->
                let size = bodyChars message.body

                let name =
                    match outcome with
                    | Outcome.Returned _ ->
                        // Later turns may reuse a call ID. Both cursors move backwards so each
                        // issuing turn's lookup is built at most once, even for multi-call turns.
                        if fst issuer >= index then
                            issuer <- issuingTurn (index - 1)

                        Map.tryFind callId (snd issuer) |> Option.bind retainedResult
                    | _ -> None

                let required =
                    match name with
                    | None -> index
                    | Some name ->
                        let newer = Map.tryFind name latestResults

                        if newer.IsNone then
                            latestResults <- Map.add name index latestResults

                        if size > 8_192L then
                            index
                        else
                            Option.defaultValue -1 newer

                if size > int64 microcompactThresholdChars && required >= 0 then
                    cleared <- Set.add message.id cleared
                    last <- max last required
            | _ -> ()

        if last > pinned then
            Some
                {
                    cutoff = messages[last].id
                    cleared = cleared
                }
        else
            None

    let private clearedResult (MessageId id) callId =
        let tombstone =
            $"[Result cleared. session_query SQL: SELECT body FROM messages WHERE id='%s{id}']"

        MessageBody.Result(callId, TaskReply.Finished(Outcome.Returned [ Part.Text tombstone ]))

    let internal applyMicrocompact (plan: Microcompaction option) (path: Message list) =
        match plan with
        | None -> path
        | Some plan ->
            path
            |> List.map (fun message ->
                match message.body with
                | MessageBody.Result(callId, _) when Set.contains message.id plan.cleared ->
                    { message with
                        body = clearedResult message.id callId
                    }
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
                            Source.System "compaction",
                            [ Part.Text "Earlier conversation was omitted to fit the context window." ]
                        )
                }

            Some(beginning :: kept)
        | _ -> Some kept

    /// Per-message framing the provider adds around content.
    let private messageOverhead = 8L

    let private charsPerToken = 4L

    let private charsToTokens chars =
        (chars + charsPerToken - 1L) / charsPerToken

    let private toolChars (tool: ToolSpec) =
        int64 tool.name.Length
        + int64 tool.description.Length
        + int64 tool.schema.Length

    let private bodyTokens body =
        charsToTokens (bodyChars body) + messageOverhead

    let internal messageTokens (message: Message) = bodyTokens message.body

    let internal clearedResultTokens id callId = clearedResult id callId |> bodyTokens

    let internal fixedTokens instructionLength tools =
        charsToTokens (int64 instructionLength + List.sumBy toolChars tools)

    let internal estimateTokens fixedTokens messageTokens reportedInput =
        max fixedTokens (defaultArg reportedInput fixedTokens) + messageTokens

    let internal reportedInput (message: Message) =
        match message.body with
        | MessageBody.Assistant turn when turn.usage.input > 0L -> Some turn.usage.input
        | _ -> None

    /// A reported count covers the input before its assistant turn. Replay that turn and the suffix.
    let private estimateWithAnchor anchor instructionLength tools (messages: Message list) =
        let fixedTokens = fixedTokens instructionLength tools

        let anchored =
            anchor
            |> Option.bind (fun id ->
                match messages |> List.skipWhile (fun message -> message.id <> id) with
                | first :: _ as suffix ->
                    reportedInput first
                    |> Option.map (fun input ->
                        estimateTokens fixedTokens (List.sumBy messageTokens suffix) (Some input))
                | [] -> None)

        match anchored with
        | Some tokens -> tokens, true
        | None -> estimateTokens fixedTokens (List.sumBy messageTokens messages) None, false

    let internal estimateInput anchor instructionLength tools messages =
        estimateWithAnchor anchor instructionLength tools messages |> fst

    let internal summaryCapacity window reserved instructions tools (first: Message) trailing =
        let empty =
            { first with
                body = MessageBody.Summary ""
            }

        let baseline =
            estimateInput None (String.length instructions) tools (empty :: trailing)

        (window - reserved - baseline - 1L) * charsPerToken

    let estimate anchor (request: ModelRequest) =
        estimateInput anchor request.instructions.Length request.tools request.messages

    let internal preview
        current
        (request: ModelRequest)
        (path: Message list)
        (view: ContextView)
        frozen
        queued
        suspended
        window
        reserved
        branch
        =
        let estimated, anchored =
            estimateWithAnchor view.ReportedInputAnchor request.instructions.Length request.tools request.messages

        let cleared =
            (Set.empty, path, request.messages)
            |||> List.fold2 (fun ids original active ->
                if obj.ReferenceEquals(original, active) then
                    ids
                else
                    Set.add original.id ids)

        let summary, turns = cacheAudit branch

        {
            session = current
            request = request
            frozen = frozen
            cutoff = view.Cutoff
            cleared = cleared
            summaryBoundary =
                path
                |> List.tryHead
                |> Option.bind (fun m ->
                    match m.body with
                    | MessageBody.Summary _ -> Some m.id
                    | _ -> None)
            queuedInputs = queued
            suspended = suspended
            contextWindow = window
            reservedOutput = reserved
            estimatedInput = estimated
            anchored = anchored
            cacheSummary = summary
            cacheTurns = turns
        }

    let internal breakdown mcpPrefix (preview: RequestPreview) =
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
                {
                    kind = kind
                    label = label
                    estimatedTokens = estimatedTokens
                }
                :: top
                |> List.sortByDescending _.estimatedTokens
                |> List.truncate 5

        for tool in preview.request.tools do
            let size = toolChars tool

            match mcpPrefix tool.name with
            | None -> builtinChars <- builtinChars + size
            | Some prefix -> mcpChars <- mcpChars |> Map.change prefix (fun prior -> Some(defaultArg prior 0L + size))

        for KeyValue(prefix, size) in mcpChars do
            includeConsumer "mcp" prefix (charsToTokens size)

        for message in preview.request.messages do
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

        {
            contextWindow = preview.contextWindow
            reservedOutput = preview.reservedOutput
            usableWindow = max 0L (preview.contextWindow - preview.reservedOutput)
            estimatedInput = preview.estimatedInput
            anchoredToReported = preview.anchored
            systemInstructionsTokens = charsToTokens (int64 preview.request.instructions.Length)
            builtinToolsTokens = charsToTokens builtinChars
            mcpToolsTokens = mcpChars |> Map.values |> Seq.sum |> charsToTokens
            userTokens = user
            assistantTokens = assistant
            toolResultsTokens = results
            summaryAndNoticesTokens = other
            microcompactedResults = preview.cleared.Count
            imageParts = images
            cacheAudit = preview.cacheSummary
            spent = preview.session.spent
            topConsumers = top
        }

    /// Compact when the request plus the reserved output would reach the context window.
    let needsCompaction (window: int64) (reservedOutput: int64) (estimatedInput: int64) =
        estimatedInput + reservedOutput >= window
