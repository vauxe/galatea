namespace Galatea.App

open System
open System.Text.Json
open System.Text.Json.Nodes
open System.Threading
open Galatea.Core
open Galatea.Runtime

module RecallTool =

    let private textContent limits value =
        ExactText.tryCreate limits.maxInlineUtf8Bytes value
        |> Result.mapError (sprintf "%A")
        |> Result.bind (fun text ->
            AgentContent.tryCreate limits [ ContentPart.Text text ]
            |> Result.mapError (sprintf "%A"))

    let private diagnostic limits reason =
        JsonSerializer.Serialize
            {| status = "refused"
               reason = reason |}
        |> textContent limits
        |> Result.defaultWith (fun _ ->
            textContent limits "{\"status\":\"refused\"}"
            |> Result.defaultWith (fun failure -> invalidOp ("invalid recall diagnostic: " + failure)))

    let private unknown accepted (root: JsonElement) =
        root.EnumerateObject()
        |> Seq.tryFind (fun property -> not (Set.contains property.Name accepted))
        |> Option.map _.Name

    let private stringValue name (value: JsonElement) =
        if value.ValueKind = JsonValueKind.String && not (isNull (value.GetString())) then
            let text = value.GetString()

            if String.IsNullOrWhiteSpace text then
                Error(sprintf "field '%s' must not be blank" name)
            else
                Ok text
        else
            Error(sprintf "field '%s' must be a string" name)

    let private integer64 name (value: JsonElement) =
        let mutable parsed = 0L

        if value.ValueKind = JsonValueKind.Number && value.TryGetInt64(&parsed) then
            Ok parsed
        else
            Error(sprintf "field '%s' must be an integer" name)

    let private integer32 name value =
        integer64 name value
        |> Result.bind (fun parsed ->
            if parsed < int64 Int32.MinValue || parsed > int64 Int32.MaxValue then
                Error(sprintf "field '%s' must fit a signed 32-bit integer" name)
            else
                Ok(int parsed))

    let private optional (name: string) parse (root: JsonElement) =
        match root.TryGetProperty name with
        | false, _ -> Ok None
        | true, value -> parse name value |> Result.map Some

    let private scope name value =
        stringValue name value
        |> Result.bind (function
            | "history" -> Ok AgentRecallScope.History
            | "memory" -> Ok AgentRecallScope.Memory
            | "content" -> Ok AgentRecallScope.Content
            | _ -> Error "field 'scope' must be history, memory, or content")

    let private parse maximumPageSize input =
        ToolJson.singleText "recall" input
        |> Result.bind (MachineJson.parseObject "recall arguments")
        |> Result.bind (fun root ->
            match
                unknown
                    (set
                        [ "scope"
                          "text"
                          "source"
                          "kind"
                          "identity"
                          "from"
                          "until"
                          "continuation"
                          "page_size" ])
                    root
            with
            | Some field -> Error(sprintf "recall does not accept field '%s'" field)
            | None ->
                match
                    optional "scope" scope root,
                    optional "text" stringValue root,
                    optional "source" stringValue root,
                    optional "kind" stringValue root,
                    optional "identity" stringValue root,
                    optional "from" integer64 root,
                    optional "until" integer64 root,
                    optional "continuation" stringValue root,
                    optional "page_size" integer32 root
                with
                | Ok requestedScope,
                  Ok text,
                  Ok source,
                  Ok kind,
                  Ok identity,
                  Ok fromValue,
                  Ok untilValue,
                  Ok continuation,
                  Ok pageSize ->
                    let size = pageSize |> Option.defaultValue (min 8 maximumPageSize)

                    if size < 1 || size > maximumPageSize then
                        Error "field 'page_size' is outside the configured bound"
                    else
                        Ok
                            { filter =
                                { scope = requestedScope
                                  text = text
                                  source = source
                                  kind = kind
                                  identity = identity
                                  fromInclusive = fromValue |> Option.map Instant
                                  untilInclusive = untilValue |> Option.map Instant }
                              continuation = continuation
                              pageSize = size }
                | Error failure, _, _, _, _, _, _, _, _
                | _, Error failure, _, _, _, _, _, _, _
                | _, _, Error failure, _, _, _, _, _, _
                | _, _, _, Error failure, _, _, _, _, _
                | _, _, _, _, Error failure, _, _, _, _
                | _, _, _, _, _, Error failure, _, _, _
                | _, _, _, _, _, _, Error failure, _, _
                | _, _, _, _, _, _, _, Error failure, _
                | _, _, _, _, _, _, _, _, Error failure -> Error failure)

    let private contentNode content =
        let values = JsonArray()

        for part in AgentContent.content content do
            let item = JsonObject()

            match part with
            | ContentPart.Text text ->
                item["type"] <- JsonValue.Create "text"
                item["text"] <- JsonValue.Create(ExactText.value text)
            | ContentPart.Media reference
            | ContentPart.Reference reference ->
                item["type"] <-
                    JsonValue.Create(
                        match part with
                        | ContentPart.Media _ -> "media"
                        | _ -> "reference"
                    )

                item["digest"] <- JsonValue.Create(reference |> ExactContentRef.digest |> ContentDigest.toText)
                item["media_type"] <- JsonValue.Create(ExactContentRef.mediaType reference)
                item["byte_length"] <- JsonValue.Create(ExactContentRef.byteLength reference)

                ExactContentRef.preview reference
                |> Option.iter (fun value -> item["preview"] <- JsonValue.Create(ExactText.value value))

            values.Add item

        values

    let private referenceNode reference =
        let value = JsonObject()
        value["digest"] <- JsonValue.Create(reference |> ExactContentRef.digest |> ContentDigest.toText)
        value["media_type"] <- JsonValue.Create(ExactContentRef.mediaType reference)
        value["byte_length"] <- JsonValue.Create(ExactContentRef.byteLength reference)
        value

    let private scopeText =
        function
        | AgentRecallScope.History -> "history"
        | AgentRecallScope.Memory -> "memory"
        | AgentRecallScope.Content -> "content"

    let private exactnessText =
        function
        | AgentRecallExactness.Exact -> "exact"
        | AgentRecallExactness.Reference -> "reference"
        | AgentRecallExactness.Unavailable -> "unavailable"

    let private itemNode includeContent (item: AgentRecallItem) =
        let value = JsonObject()
        value["scope"] <- JsonValue.Create(scopeText item.scope)
        value["identity"] <- JsonValue.Create item.identity

        item.position
        |> Option.iter (fun position -> value["position"] <- JsonValue.Create position)

        item.recordedAt
        |> Option.iter (fun (Instant recordedAt) -> value["recorded_at"] <- JsonValue.Create recordedAt)

        value["kind"] <- JsonValue.Create item.kind
        let sources = JsonArray()

        for source in item.sources do
            sources.Add(JsonValue.Create source)

        value["sources"] <- sources
        value["exactness"] <- JsonValue.Create(exactnessText item.exactness)

        match item.content, item.contentReference with
        | Some content, _ when includeContent ->
            value["content"] <- contentNode content
            value["delivery"] <- JsonValue.Create "inline"
        | Some _, _ ->
            value["delivery"] <- JsonValue.Create "omitted"
            value["content_omitted"] <- JsonValue.Create "result_capacity"
        | None, Some reference ->
            value["content_ref"] <- referenceNode reference
            value["delivery"] <- JsonValue.Create "reference"
        | None, None -> value["delivery"] <- JsonValue.Create "unavailable"

        value

    let private payload includeContent (page: AgentRecallPage) =
        let root = JsonObject()
        root["status"] <- JsonValue.Create "ok"
        let items = JsonArray()

        for item in page.items do
            items.Add(itemNode includeContent item)

        root["items"] <- items

        page.continuation
        |> Option.iter (fun value -> root["continuation"] <- JsonValue.Create value)

        root.ToJsonString()

    let rec private read
        contentLimits
        viewLimits
        (limits: AgentRecallLimits)
        store
        agent
        thread
        (request: AgentRecallRequest)
        includeContent
        =
        AgentRecall.search contentLimits viewLimits limits agent thread request store
        |> Result.mapError (sprintf "%A")
        |> Result.bind (fun page ->
            match payload includeContent page |> textContent contentLimits with
            | Ok content -> Ok content
            | Error _ when request.pageSize > 1 ->
                read
                    contentLimits
                    viewLimits
                    limits
                    store
                    agent
                    thread
                    { request with
                        pageSize = max 1 (request.pageSize / 2) }
                    includeContent
            | Error _ when includeContent ->
                payload false page
                |> textContent contentLimits
                |> Result.mapError (fun _ -> "one recall item's metadata exceeds the retained-result limit")
            | Error _ -> Error "one recall item's metadata exceeds the retained-result limit")

    let create contentLimits viewLimits (limits: AgentRecallLimits) store =
        if
            limits.maximumPageSize < 1
            || limits.maximumScannedItems < limits.maximumPageSize
        then
            Error "recall limits are invalid"
        else
            let handler =
                { adapter = "state:recall"
                  fingerprint = CapabilityFingerprint.derive [ "state:recall" ]
                  replayPolicy = ReplayPolicy.Repeatable
                  createsResultEvent = true
                  exclusionKey = fun _ _ -> Ok None
                  reconcile = None
                  execute =
                    fun context call (_: CancellationToken) ->
                        task {
                            match call with
                            | CapabilityCall.Tool request ->
                                match
                                    parse limits.maximumPageSize (ToolRequest.input request),
                                    AgentOperation.thread store (OperationId.toText context.operationId),
                                    AgentSession.read viewLimits store
                                with
                                | Error failure, _, _ -> return CallOutcome.Refused(diagnostic contentLimits failure)
                                | _, Error failure, _ ->
                                    return CallOutcome.Refused(diagnostic contentLimits (sprintf "%A" failure))
                                | _, _, Error failure ->
                                    return CallOutcome.Refused(diagnostic contentLimits (sprintf "%A" failure))
                                | Ok recall, Ok caller, Ok state ->
                                    match
                                        read
                                            contentLimits
                                            viewLimits
                                            limits
                                            store
                                            (AgentState.agent state)
                                            (ThreadContext.id caller)
                                            recall
                                            true
                                    with
                                    | Ok content -> return CallOutcome.Returned(Some content)
                                    | Error failure -> return CallOutcome.Refused(diagnostic contentLimits failure)
                            | _ -> return CallOutcome.Refused(diagnostic contentLimits "recall handles only tool calls")
                        } }

            Ok
                { name = "recall"
                  description =
                    "Search retained history, current memory, and retained content metadata by scope, text, source, kind, identity, or time. Results use snapshot-bound pagination."
                  inputSchema =
                    """{"type":"object","additionalProperties":false,"properties":{"scope":{"enum":["history","memory","content"]},"text":{"type":"string","minLength":1},"source":{"type":"string","minLength":1},"kind":{"type":"string","minLength":1},"identity":{"type":"string","minLength":1},"from":{"type":"integer"},"until":{"type":"integer"},"continuation":{"type":"string","minLength":1},"page_size":{"type":"integer","minimum":1}}}"""
                  handler = handler }
