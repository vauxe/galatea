module internal Galatea.App.Backend.RequestInspection

open Galatea.Agent
open Galatea.App
open Galatea.App.Common
open Galatea.Protocol

let private digest bytes =
    ContentDigest.compute bytes |> ContentDigest.toText

let private redact (bytes: byte array) =
    {
        redaction = "[redacted]"
        bytes = bytes.LongLength
        sha256 = digest bytes
    }

let private redactText = Utf8.encode >> redact

let private builtins =
    [
        "read"
        "edit"
        "write"
        "shell"
        "skill"
        "web_fetch"
        "group_post"
        "group_read"
    ]
    @ (Host.BuiltInTools |> List.map _.name)
    |> Set.ofList

let private tool (spec: ToolSpec) =
    let name = redactText spec.name

    {
        label =
            if builtins.Contains spec.name then
                spec.name
            else
                "[redacted]"
        name_bytes = name.bytes
        name_sha256 = name.sha256
        description = redactText spec.description
        schema = redactText spec.schema
    }

let private message fileLength cleared (value: Galatea.Agent.Message) =
    let size = Utf8.byteCount >> int64

    let role, parts, extra =
        match value.body with
        | MessageBody.Input(source, parts) ->
            let role =
                match source with
                | Source.User -> "user"
                | Source.Peer(PeerOrigin.Session _) -> "peer:session"
                | Source.Peer(PeerOrigin.Group _) -> "peer:group"
                | Source.Task _ -> "task"
                | Source.System _ -> "system"

            role, parts, 0L
        | MessageBody.Assistant turn ->
            "assistant",
            turn.parts,
            ((turn.calls |> List.sumBy (fun call -> size call.name + size call.arguments))
             + (turn.reasoning |> Option.map size |> Option.defaultValue 0L))
        | MessageBody.Result(_, TaskReply.Finished(Outcome.Returned parts)) -> "result", parts, 0L
        | MessageBody.Result(_, TaskReply.Finished(Outcome.Unknown text | Outcome.Failed text | Outcome.Denied text)) ->
            "result", [], size text
        | MessageBody.Result _ -> "result", [], 0L
        | MessageBody.Summary text -> "summary", [], size text
        | MessageBody.Notice text -> "notice", [], size text

    let images =
        parts
        |> List.choose (function
            | Part.Image(file, _) -> Some file
            | _ -> None)

    let lengths = images |> List.choose fileLength

    {
        message = BackendProjection.messageText value.id
        role = role
        cleared = Set.contains value.id cleared
        text_bytes =
            extra
            + (parts
               |> List.sumBy (function
                   | Part.Text text
                   | Part.Saved(_, text)
                   | Part.Diff(text, _) -> size text
                   | Part.TodoList items -> size (TodoItem.confirmation items)
                   | Part.Image _ -> 0L))
        image_parts = images.Length
        media_bytes =
            if lengths.Length = images.Length then
                Some(List.sum lengths)
            else
                None
        payload = StoreJson.encodeBody value.body |> Utf8.encode |> redact
    }

let private turn (value: CacheTurn) =
    let comparison =
        match value.comparison with
        | CacheComparison.Comparable gap -> CacheComparisonSnapshot.Comparable gap
        | CacheComparison.FirstTurn -> CacheComparisonSnapshot.Reset "first_turn"
        | CacheComparison.ModelChanged -> CacheComparisonSnapshot.Reset "model_changed"
        | CacheComparison.Summary -> CacheComparisonSnapshot.Reset "summary"
        | CacheComparison.MissingInput -> CacheComparisonSnapshot.Reset "missing_input"

    {
        message = BackendProjection.messageText value.messageId
        model_sha256 = (redactText value.model).sha256
        usage = BackendProjection.spend value.usage
        hit_rate = value.hitRate
        comparison = comparison
    }

let private notes =
    [
        "Missing cache fields decode as zero. Zero may mean unreported."
        "Only persisted conversation assistant turns on the attached branch are audited. Compaction, classifier and ephemeral calls are excluded."
        "Usage alone cannot distinguish TTL expiry from same-model provider switches."
        $"Estimated shortfall totals count gaps above %d{Context.notableShortfallThreshold} tokens. Per-turn gaps include smaller differences."
        "Message fingerprints cover effective payload metadata, including file references. Media sizes use file lengths when available."
    ]

let page fileLength offset (preview: RequestPreview) =
    let current = preview.session
    let request = preview.request
    let tools = List.map tool request.tools

    let head =
        {
            session = BackendProjection.sessionText current.id
            head = Option.map BackendProjection.messageText current.head
            model = current.settings.model
            provider =
                Config.sessionModel current.settings
                |> Result.toOption
                |> Option.flatten
                |> Option.map _.provider
            permission_mode = PermissionModes.ofCore current.settings.mode
            summary_boundary = Option.map BackendProjection.messageText preview.summaryBoundary
            prefix_frozen = preview.frozen
            instructions = redactText request.instructions
            catalog_sha256 =
                tools
                |> JsonCodec.encodeToBytes (JsonCodec.list ProtocolCodecs.requestToolSnapshot)
                |> digest
            queued_ids_sha256 =
                preview.queuedInputs
                |> List.map (fun m -> BackendProjection.messageText m.id)
                |> JsonCodec.encodeToBytes (JsonCodec.list JsonCodec.string)
                |> digest
            queued_count = preview.queuedInputs.Length
            suspended_tool_turn = preview.suspended
            prospective_compaction =
                Context.needsCompaction preview.contextWindow preview.reservedOutput preview.estimatedInput
            estimated_input = preview.estimatedInput
            anchored_to_reported = preview.anchored
            cutoff = Option.map BackendProjection.messageText preview.cutoff
            reserved_output = preview.reservedOutput
            context_window = preview.contextWindow
            cache_audit = BackendProjection.cacheAudit preview.cacheSummary
        }

    let count =
        List.max
            [
                tools.Length
                request.messages.Length
                preview.queuedInputs.Length
                preview.cacheTurns.Length
            ]

    let size = ClientLimits.requestPreviewPageSize

    let slice list =
        List.skip (min offset (List.length list)) list |> List.truncate size

    if offset > count then
        Error "Request preview changed while paging."
    else
        let result =
            {
                preview_at_current_head = head
                offset = offset
                next_offset = if count - offset > size then Some(offset + size) else None
                tools = slice tools
                messages = slice request.messages |> List.map (message fileLength preview.cleared)
                queued = slice preview.queuedInputs |> List.map (message fileLength Set.empty)
                cache_turns = slice preview.cacheTurns |> List.map turn
                notes = notes
            }

        if
            (JsonCodec.encodeToBytes ProtocolCodecs.requestPreviewSnapshot result).Length >
                ClientLimits.maxReplyUtf8Bytes
        then
            Error "Request preview page exceeds the protocol byte limit."
        else
            Ok result
