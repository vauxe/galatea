namespace Galatea.App

open System
open System.Text.Json
open System.Text.Json.Nodes
open System.Threading
open Galatea.Core
open Galatea.Runtime

[<RequireQualifiedAccess>]
type LocalToolsFailure = | InvalidContentLimit

module LocalTools =

    let private textContent (limits: ContentLimits) value =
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
            |> Result.defaultWith (fun failure -> invalidOp ("invalid local-tool diagnostic: " + failure)))

    let private unknown accepted (root: JsonElement) =
        root.EnumerateObject()
        |> Seq.tryFind (fun property -> not (Set.contains property.Name accepted))
        |> Option.map _.Name

    let private required (name: string) (root: JsonElement) =
        match root.TryGetProperty name with
        | true, value -> Ok value
        | false, _ -> Error(sprintf "field '%s' is required" name)

    let private stringValue name (value: JsonElement) =
        if value.ValueKind = JsonValueKind.String && not (isNull (value.GetString())) then
            Ok(value.GetString())
        else
            Error(sprintf "field '%s' must be a string" name)

    let private nonBlank name value =
        stringValue name value
        |> Result.bind (fun text ->
            if String.IsNullOrWhiteSpace text then
                Error(sprintf "field '%s' must not be blank" name)
            else
                Ok text)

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

    let private arguments kind input =
        ToolJson.singleText kind input
        |> Result.bind (MachineJson.parseObject (kind + " arguments"))

    let private parseOpen limits input =
        arguments "open" input
        |> Result.bind (fun root ->
            match unknown (set [ "path"; "offset"; "max_bytes" ]) root with
            | Some field -> Error(sprintf "open does not accept field '%s'" field)
            | None ->
                match
                    required "path" root |> Result.bind (nonBlank "path"),
                    optional "offset" integer64 root,
                    optional "max_bytes" integer32 root
                with
                | Ok path, Ok offset, Ok maximumBytes ->
                    let offset = Option.defaultValue 0L offset

                    if offset < 0L then
                        Error "field 'offset' must be non-negative"
                    elif maximumBytes |> Option.exists (fun value -> value < 1) then
                        Error "field 'max_bytes' must be positive"
                    elif
                        maximumBytes
                        |> Option.exists (fun value -> value > LocalFileLimits.maximumOpenBytes limits)
                    then
                        Error "field 'max_bytes' exceeds the configured bound"
                    else
                        Ok
                            { path = path
                              offset = offset
                              maximumBytes = maximumBytes }
                | Error failure, _, _
                | _, Error failure, _
                | _, _, Error failure -> Error failure)

    let private parseSearch limits input =
        arguments "search" input
        |> Result.bind (fun root ->
            match unknown (set [ "path"; "mode"; "query"; "continuation"; "page_size" ]) root with
            | Some field -> Error(sprintf "search does not accept field '%s'" field)
            | None ->
                let mode name value =
                    stringValue name value
                    |> Result.bind (function
                        | "paths" -> Ok LocalSearchMode.Paths
                        | "text" -> Ok LocalSearchMode.Text
                        | _ -> Error "field 'mode' must be paths or text")

                match
                    optional "path" stringValue root,
                    optional "mode" mode root,
                    required "query" root |> Result.bind (nonBlank "query"),
                    optional "continuation" stringValue root,
                    optional "page_size" integer32 root
                with
                | Ok path, Ok searchMode, Ok query, Ok continuation, Ok pageSize ->
                    let size =
                        pageSize
                        |> Option.defaultValue (min 8 (LocalFileLimits.maximumSearchPageSize limits))

                    if size < 1 || size > LocalFileLimits.maximumSearchPageSize limits then
                        Error "field 'page_size' is outside the configured bound"
                    else
                        Ok
                            { path = path |> Option.defaultValue "."
                              mode = searchMode |> Option.defaultValue LocalSearchMode.Paths
                              query = query
                              continuation = continuation
                              pageSize = size }
                | Error failure, _, _, _, _
                | _, Error failure, _, _, _
                | _, _, Error failure, _, _
                | _, _, _, Error failure, _
                | _, _, _, _, Error failure -> Error failure)

    let private digest name value =
        nonBlank name value
        |> Result.bind (fun text ->
            ContentDigest.tryParse text
            |> Result.mapError (fun _ -> sprintf "field '%s' must be a lowercase SHA-256 digest" name))

    let private parseHunk limits (value: JsonElement) =
        if value.ValueKind <> JsonValueKind.Object then
            Error "each patch hunk must be an object"
        else
            match unknown (set [ "offset"; "old"; "new" ]) value with
            | Some field -> Error(sprintf "patch hunk does not accept field '%s'" field)
            | None ->
                match
                    required "offset" value |> Result.bind (integer64 "offset"),
                    required "old" value |> Result.bind (stringValue "old"),
                    required "new" value |> Result.bind (stringValue "new")
                with
                | Ok offset, Ok oldText, Ok newText when offset >= 0L ->
                    if
                        int64 (Utf8.byteCount oldText) > LocalFileLimits.maximumPatchUtf8Bytes limits
                        || int64 (Utf8.byteCount newText) > LocalFileLimits.maximumPatchUtf8Bytes limits
                    then
                        Error "patch hunk text exceeds the configured bound"
                    else
                        Ok
                            { offset = offset
                              oldText = oldText
                              newText = newText }
                | Ok _, Ok _, Ok _ -> Error "patch hunk offset must be non-negative"
                | Error failure, _, _
                | _, Error failure, _
                | _, _, Error failure -> Error failure

    let private parseChange (limits: LocalFileLimits) (value: JsonElement) =
        if value.ValueKind <> JsonValueKind.Object then
            Error "each patch change must be an object"
        else
            match required "operation" value |> Result.bind (nonBlank "operation") with
            | Error failure -> Error failure
            | Ok "create" ->
                match unknown (set [ "operation"; "path"; "content" ]) value with
                | Some field -> Error(sprintf "create change does not accept field '%s'" field)
                | None ->
                    match
                        required "path" value |> Result.bind (nonBlank "path"),
                        required "content" value |> Result.bind (stringValue "content")
                    with
                    | Ok path, Ok content -> Ok(LocalPatchChange.Create(path, content))
                    | Error failure, _
                    | _, Error failure -> Error failure
            | Ok "update" ->
                match unknown (set [ "operation"; "path"; "expected_digest"; "hunks" ]) value with
                | Some field -> Error(sprintf "update change does not accept field '%s'" field)
                | None ->
                    match
                        required "path" value |> Result.bind (nonBlank "path"),
                        required "expected_digest" value |> Result.bind (digest "expected_digest"),
                        required "hunks" value
                    with
                    | Ok path, Ok expected, Ok hunks when hunks.ValueKind = JsonValueKind.Array ->
                        let items = hunks.EnumerateArray() |> Seq.toList

                        if List.isEmpty items then
                            Error "update requires at least one hunk"
                        elif items.Length > LocalFileLimits.maximumPatchHunks limits then
                            Error "update has too many hunks"
                        else
                            let rec collect parsed =
                                function
                                | [] -> Ok(LocalPatchChange.Update(path, expected, List.rev parsed))
                                | head :: tail ->
                                    parseHunk limits head |> Result.bind (fun hunk -> collect (hunk :: parsed) tail)

                            collect [] items
                    | Ok _, Ok _, Ok _ -> Error "field 'hunks' must be an array"
                    | Error failure, _, _
                    | _, Error failure, _
                    | _, _, Error failure -> Error failure
            | Ok "delete" ->
                match unknown (set [ "operation"; "path"; "expected_digest" ]) value with
                | Some field -> Error(sprintf "delete change does not accept field '%s'" field)
                | None ->
                    match
                        required "path" value |> Result.bind (nonBlank "path"),
                        required "expected_digest" value |> Result.bind (digest "expected_digest")
                    with
                    | Ok path, Ok expected -> Ok(LocalPatchChange.Delete(path, expected))
                    | Error failure, _
                    | _, Error failure -> Error failure
            | Ok _ -> Error "field 'operation' must be create, update, or delete"

    let private parsePatch (limits: LocalFileLimits) input =
        arguments "apply_patch" input
        |> Result.bind (fun root ->
            match unknown (set [ "changes" ]) root with
            | Some field -> Error(sprintf "apply_patch does not accept field '%s'" field)
            | None ->
                required "changes" root
                |> Result.bind (fun changes ->
                    if changes.ValueKind <> JsonValueKind.Array then
                        Error "field 'changes' must be an array"
                    else
                        let items = changes.EnumerateArray() |> Seq.toList

                        if List.isEmpty items then
                            Error "apply_patch requires at least one change"
                        elif items.Length > LocalFileLimits.maximumPatchFiles limits then
                            Error "apply_patch has too many changes"
                        else
                            let rec collect parsed =
                                function
                                | [] -> Ok { changes = List.rev parsed }
                                | head :: tail ->
                                    parseChange limits head
                                    |> Result.bind (fun change -> collect (change :: parsed) tail)

                            collect [] items))

    let private metadata (observation: LocalOpen) (delivery: string) =
        let root = JsonObject()
        root["status"] <- JsonValue.Create "ok"
        root["path"] <- JsonValue.Create(LocalOpen.path observation)
        root["range_digest"] <- JsonValue.Create(observation |> LocalOpen.digest |> ContentDigest.toText)
        root["file_byte_length"] <- JsonValue.Create(LocalOpen.fileByteLength observation)
        root["range_start"] <- JsonValue.Create(LocalOpen.rangeStart observation)
        root["range_end"] <- JsonValue.Create(LocalOpen.rangeEnd observation)
        root["complete"] <- JsonValue.Create(LocalOpen.complete observation)
        root["media_type"] <- JsonValue.Create(LocalOpen.mediaType observation)
        root["delivery"] <- JsonValue.Create delivery
        root.ToJsonString()

    let private openResult limits clock store observation =
        let inlineResult =
            observation
            |> LocalOpen.text
            |> Option.bind (fun body ->
                match
                    ExactText.tryCreate limits.maxInlineUtf8Bytes (metadata observation "inline_text"),
                    ExactText.tryCreate limits.maxInlineUtf8Bytes body
                with
                | Ok header, Ok text ->
                    AgentContent.tryCreate limits [ ContentPart.Text header; ContentPart.Text text ]
                    |> Result.toOption
                | _ -> None)

        match inlineResult with
        | Some content -> Ok content
        | None ->
            let bytes = LocalOpen.bytes observation

            AgentContentStore.publish limits.maxReferencedBytes (clock ()) store (LocalOpen.mediaType observation) bytes
            |> Result.mapError (sprintf "content publication failed: %A")
            |> Result.bind (fun reference ->
                ExactText.tryCreate limits.maxInlineUtf8Bytes (metadata observation "content_ref")
                |> Result.mapError (sprintf "%A")
                |> Result.bind (fun header ->
                    let content =
                        if (LocalOpen.mediaType observation).StartsWith("image/", StringComparison.Ordinal) then
                            ContentPart.Media reference
                        else
                            ContentPart.Reference reference

                    AgentContent.tryCreate limits [ ContentPart.Text header; content ]
                    |> Result.mapError (sprintf "%A")))

    let private searchKind =
        function
        | LocalSearchHitKind.File -> "file"
        | LocalSearchHitKind.Directory -> "directory"
        | LocalSearchHitKind.Text -> "text"

    let private searchPayload page =
        let root = JsonObject()
        root["status"] <- JsonValue.Create "ok"
        root["complete"] <- JsonValue.Create(LocalSearchPage.complete page)
        root["skipped_excluded"] <- JsonValue.Create(LocalSearchPage.skippedExcluded page)
        root["skipped_links"] <- JsonValue.Create(LocalSearchPage.skippedLinks page)
        root["skipped_binary"] <- JsonValue.Create(LocalSearchPage.skippedBinary page)
        root["skipped_oversized"] <- JsonValue.Create(LocalSearchPage.skippedOversized page)
        let hits = JsonArray()

        for hit in LocalSearchPage.hits page do
            let item = JsonObject()
            item["path"] <- JsonValue.Create(LocalSearchHit.path hit)
            item["kind"] <- JsonValue.Create(hit |> LocalSearchHit.kind |> searchKind)

            LocalSearchHit.line hit
            |> Option.iter (fun value -> item["line"] <- JsonValue.Create value)

            LocalSearchHit.byteColumn hit
            |> Option.iter (fun value -> item["byte_column"] <- JsonValue.Create value)

            LocalSearchHit.preview hit
            |> Option.iter (fun value -> item["preview"] <- JsonValue.Create value)

            item["preview_truncated"] <- JsonValue.Create(LocalSearchHit.previewTruncated hit)
            hits.Add item

        root["hits"] <- hits

        LocalSearchPage.continuation page
        |> Option.iter (fun value -> root["continuation"] <- JsonValue.Create value)

        root.ToJsonString()

    let rec private searchResult contentLimits limits authority workingDirectory request =
        LocalFiles.search limits authority workingDirectory request
        |> Result.mapError (fun failure -> sprintf "%A" failure.reason)
        |> Result.bind (fun page ->
            match searchPayload page |> textContent contentLimits with
            | Ok content -> Ok content
            | Error _ when request.pageSize > 1 ->
                searchResult
                    contentLimits
                    limits
                    authority
                    workingDirectory
                    { request with
                        pageSize = max 1 (request.pageSize / 2) }
            | Error _ -> Error "one search result exceeds the retained-result limit")

    let private patchPayload (status: string) (report: LocalPatchReport) =
        let root = JsonObject()
        root["status"] <- JsonValue.Create status
        let confirmed = LocalPatchReport.confirmedPaths report |> Set.ofList
        let unresolved = LocalPatchReport.unresolvedPaths report |> Set.ofList
        let changes = JsonArray()

        for index, (path, digest) in LocalPatchReport.intendedDigests report |> List.indexed do
            let item = JsonObject()
            item["index"] <- JsonValue.Create index
            item["path"] <- JsonValue.Create path
            item["confirmed"] <- JsonValue.Create(Set.contains path confirmed)
            item["unresolved"] <- JsonValue.Create(Set.contains path unresolved)

            digest
            |> Option.iter (fun value -> item["intended_digest"] <- JsonValue.Create(ContentDigest.toText value))

            changes.Add item

        root["changes"] <- changes

        LocalPatchReport.failure report
        |> Option.iter (fun value -> root["failure"] <- JsonValue.Create value)

        root.ToJsonString()

    let private workingDirectory store operationId =
        AgentOperation.workingDirectory store operationId
        |> Result.map (NonBlankText.text >> ExactText.value)
        |> Result.mapError (sprintf "%A")

    let private fingerprint adapter authority =
        CapabilityFingerprint.derive (
            [ adapter; "root=" + LocalAuthority.root authority ]
            @ (authority
               |> LocalAuthority.excluded
               |> List.sortWith (fun left right -> StringComparer.Ordinal.Compare(left, right))
               |> List.map (fun path -> "exclude=" + path))
        )

    let private readHandler adapter contentLimits authority store parse read =
        { adapter = adapter
          fingerprint = fingerprint adapter authority
          replayPolicy = ReplayPolicy.Repeatable
          createsResultEvent = true
          exclusionKey = fun _ _ -> Ok None
          reconcile = None
          execute =
            fun context call cancellation ->
                task {
                    match call with
                    | CapabilityCall.Tool request ->
                        match
                            parse (ToolRequest.input request),
                            workingDirectory store (OperationId.toText context.operationId)
                        with
                        | Error failure, _
                        | _, Error failure -> return CallOutcome.Refused(diagnostic contentLimits failure)
                        | Ok input, Ok directory ->
                            cancellation.ThrowIfCancellationRequested()

                            match read directory input with
                            | Ok result -> return CallOutcome.Returned(Some result)
                            | Error failure -> return CallOutcome.Refused(diagnostic contentLimits failure)
                    | _ -> return CallOutcome.Refused(diagnostic contentLimits "local tools handle only tool calls")
                } }

    let private patchHandler limits contentLimits authority store =
        { adapter = "local:apply_patch"
          fingerprint = fingerprint "local:apply_patch" authority
          replayPolicy = ReplayPolicy.AtMostOnce
          createsResultEvent = true
          exclusionKey = fun _ _ -> Ok None
          reconcile = None
          execute =
            fun context call cancellation ->
                task {
                    match call with
                    | CapabilityCall.Tool request ->
                        match
                            parsePatch limits (ToolRequest.input request),
                            workingDirectory store (OperationId.toText context.operationId)
                        with
                        | Error failure, _
                        | _, Error failure -> return CallOutcome.Refused(diagnostic contentLimits failure)
                        | Ok patch, Ok directory ->
                            cancellation.ThrowIfCancellationRequested()

                            match LocalFiles.applyPatch limits authority directory patch with
                            | LocalPatchOutcome.Refused failure ->
                                return CallOutcome.Refused(diagnostic contentLimits (sprintf "%A" failure.reason))
                            | LocalPatchOutcome.Applied report ->
                                match patchPayload "applied" report |> textContent contentLimits with
                                | Ok result -> return CallOutcome.Returned(Some result)
                                | Error failure -> return CallOutcome.Indeterminate(diagnostic contentLimits failure)
                            | LocalPatchOutcome.Indeterminate report ->
                                match patchPayload "indeterminate" report |> textContent contentLimits with
                                | Ok result -> return CallOutcome.Indeterminate result
                                | Error failure -> return CallOutcome.Indeterminate(diagnostic contentLimits failure)
                    | _ -> return CallOutcome.Refused(diagnostic contentLimits "apply_patch handles only tool calls")
                } }

    let create limits contentLimits authority clock store =
        if contentLimits.maxParts < 2 || contentLimits.maxInlineUtf8Bytes < 256L then
            Error LocalToolsFailure.InvalidContentLimit
        else
            let openHandler =
                readHandler "local:open" contentLimits authority store (parseOpen limits) (fun directory request ->
                    LocalFiles.openPath limits authority directory request
                    |> Result.mapError (fun failure -> sprintf "%A" failure.reason)
                    |> Result.bind (openResult contentLimits clock store))

            let searchHandler =
                readHandler
                    "local:search"
                    contentLimits
                    authority
                    store
                    (parseSearch limits)
                    (searchResult contentLimits limits authority)

            Ok
                [ { name = "open"
                    description =
                      "Open one exact byte range of a regular file below the configured local root. Use range_end as the next offset until complete."
                    inputSchema =
                      """{"type":"object","additionalProperties":false,"required":["path"],"properties":{"path":{"type":"string","minLength":1},"offset":{"type":"integer","minimum":0},"max_bytes":{"type":"integer","minimum":1}}}"""
                    handler = openHandler }
                  { name = "search"
                    description =
                      "Search bounded paths or strict UTF-8 text below the configured local root. Continuations are bound to one filesystem snapshot."
                    inputSchema =
                      """{"type":"object","additionalProperties":false,"required":["query"],"properties":{"path":{"type":"string"},"mode":{"enum":["paths","text"]},"query":{"type":"string","minLength":1},"continuation":{"type":"string"},"page_size":{"type":"integer","minimum":1}}}"""
                    handler = searchHandler }
                  { name = "apply_patch"
                    description =
                      "Apply exact file creates, byte-offset text updates, and deletes below the configured local root. Existing files require an expected digest."
                    inputSchema =
                      """{"type":"object","additionalProperties":false,"required":["changes"],"properties":{"changes":{"type":"array","minItems":1,"items":{"oneOf":[{"type":"object","additionalProperties":false,"required":["operation","path","content"],"properties":{"operation":{"const":"create"},"path":{"type":"string","minLength":1},"content":{"type":"string"}}},{"type":"object","additionalProperties":false,"required":["operation","path","expected_digest","hunks"],"properties":{"operation":{"const":"update"},"path":{"type":"string","minLength":1},"expected_digest":{"type":"string","pattern":"^[0-9a-f]{64}$"},"hunks":{"type":"array","minItems":1,"items":{"type":"object","additionalProperties":false,"required":["offset","old","new"],"properties":{"offset":{"type":"integer","minimum":0},"old":{"type":"string"},"new":{"type":"string"}}}}}},{"type":"object","additionalProperties":false,"required":["operation","path","expected_digest"],"properties":{"operation":{"const":"delete"},"path":{"type":"string","minLength":1},"expected_digest":{"type":"string","pattern":"^[0-9a-f]{64}$"}}}]}}}}"""
                    handler = patchHandler limits contentLimits authority store } ]
