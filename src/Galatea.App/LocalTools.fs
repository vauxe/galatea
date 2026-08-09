namespace Galatea.App

open System
open System.Globalization
open System.Text.Json
open System.Text.Json.Nodes
open System.Threading
open Galatea.Core
open Galatea.Runtime

[<RequireQualifiedAccess>]
type LocalToolsFailure =
    | ResultCapacityTooSmall
    | ContentShapeTooSmall

module LocalTools =

    [<Literal>]
    let authority = "galatea.local-files.unconfined"

    let private implementation name =
        ContentDigest.compute 256L (Utf8.encode ("galatea-local-" + name + "-v1"))
        |> Result.defaultWith (fun failure ->
            invalidOp (sprintf "could not identify the %s implementation: %A" name failure))

    let private openImplementation = implementation "open"
    let private searchImplementation = implementation "search"
    let private patchImplementation = implementation "apply-patch"

    let private singleText = ToolJson.singleText "local tool"
    let private unknownField = ToolJson.unknownField
    let private required = ToolJson.required "local tool"
    let private stringValue = ToolJson.stringValue ""
    let private nonBlankString = ToolJson.nonBlankString ""
    let private integer64 = ToolJson.integer64 ""
    let private integer32 = ToolJson.integer32 ""
    let private optional = ToolJson.optional

    let private parseOpen input =
        singleText input
        |> Result.bind (MachineJson.parseObject "open arguments")
        |> Result.bind (fun root ->
            match unknownField (Set.singleton "path") root with
            | Some field -> Error(sprintf "open does not accept field '%s'" field)
            | None -> required "path" root |> Result.bind (nonBlankString "path"))

    let private searchMode name value =
        stringValue name value
        |> Result.bind (function
            | "paths" -> Ok LocalSearchMode.Paths
            | "text" -> Ok LocalSearchMode.Text
            | _ -> Error "search field 'mode' must be 'paths' or 'text'")

    let private parseSearch limits input =
        singleText input
        |> Result.bind (MachineJson.parseObject "search arguments")
        |> Result.bind (fun root ->
            let allowed = Set.ofList [ "path"; "mode"; "query"; "continuation"; "page_size" ]

            match unknownField allowed root with
            | Some field -> Error(sprintf "search does not accept field '%s'" field)
            | None ->
                match
                    optional "path" stringValue root,
                    optional "mode" searchMode root,
                    required "query" root |> Result.bind (nonBlankString "query"),
                    optional "continuation" stringValue root,
                    optional "page_size" integer32 root
                with
                | Ok path, Ok mode, Ok query, Ok continuation, Ok pageSize ->
                    let pageSize =
                        pageSize
                        |> Option.defaultValue (min 8 (LocalFileLimits.maximumSearchPageSize limits))

                    if pageSize < 1 || pageSize > LocalFileLimits.maximumSearchPageSize limits then
                        Error "search field 'page_size' is outside the configured bound"
                    else
                        Ok
                            { path = path |> Option.defaultValue "."
                              mode = mode |> Option.defaultValue LocalSearchMode.Paths
                              query = query
                              continuation = continuation
                              pageSize = pageSize }
                | Error failure, _, _, _, _
                | _, Error failure, _, _, _
                | _, _, Error failure, _, _
                | _, _, _, Error failure, _
                | _, _, _, _, Error failure -> Error failure)

    let private parseDigest name value =
        nonBlankString name value
        |> Result.bind (fun text ->
            ContentDigest.tryParse text
            |> Result.mapError (fun _ -> sprintf "field '%s' must be a lowercase SHA-256 digest" name))

    let private parseHunk limits (value: JsonElement) =
        if value.ValueKind <> JsonValueKind.Object then
            Error "each patch hunk must be an object"
        else
            match unknownField (Set.ofList [ "offset"; "old"; "new" ]) value with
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
            match required "operation" value |> Result.bind (nonBlankString "operation") with
            | Error failure -> Error failure
            | Ok "create" ->
                match unknownField (Set.ofList [ "operation"; "path"; "content" ]) value with
                | Some field -> Error(sprintf "create change does not accept field '%s'" field)
                | None ->
                    match
                        required "path" value |> Result.bind (nonBlankString "path"),
                        required "content" value |> Result.bind (stringValue "content")
                    with
                    | Ok path, Ok content -> Ok(LocalPatchChange.Create(path, content))
                    | Error failure, _
                    | _, Error failure -> Error failure
            | Ok "update" ->
                match unknownField (Set.ofList [ "operation"; "path"; "expected_digest"; "hunks" ]) value with
                | Some field -> Error(sprintf "update change does not accept field '%s'" field)
                | None ->
                    match
                        required "path" value |> Result.bind (nonBlankString "path"),
                        required "expected_digest" value |> Result.bind (parseDigest "expected_digest"),
                        required "hunks" value
                    with
                    | Ok path, Ok digest, Ok hunks when hunks.ValueKind = JsonValueKind.Array ->
                        if hunks.GetArrayLength() > LocalFileLimits.maximumPatchHunks limits then
                            Error "update change has too many hunks"
                        else
                            hunks.EnumerateArray()
                            |> Seq.fold
                                (fun state hunk ->
                                    match state, parseHunk limits hunk with
                                    | Ok collected, Ok parsed -> Ok(parsed :: collected)
                                    | Error failure, _
                                    | _, Error failure -> Error failure)
                                (Ok [])
                            |> Result.map (List.rev >> fun parsed -> LocalPatchChange.Update(path, digest, parsed))
                    | Ok _, Ok _, Ok _ -> Error "field 'hunks' must be an array"
                    | Error failure, _, _
                    | _, Error failure, _
                    | _, _, Error failure -> Error failure
            | Ok "delete" ->
                match unknownField (Set.ofList [ "operation"; "path"; "expected_digest" ]) value with
                | Some field -> Error(sprintf "delete change does not accept field '%s'" field)
                | None ->
                    match
                        required "path" value |> Result.bind (nonBlankString "path"),
                        required "expected_digest" value |> Result.bind (parseDigest "expected_digest")
                    with
                    | Ok path, Ok digest -> Ok(LocalPatchChange.Delete(path, digest))
                    | Error failure, _
                    | _, Error failure -> Error failure
            | Ok _ -> Error "patch field 'operation' must be 'create', 'update', or 'delete'"

    let private parsePatch (limits: LocalFileLimits) input =
        singleText input
        |> Result.bind (MachineJson.parseObject "apply_patch arguments")
        |> Result.bind (fun root ->
            match unknownField (Set.singleton "changes") root with
            | Some field -> Error(sprintf "apply_patch does not accept field '%s'" field)
            | None ->
                match required "changes" root with
                | Error failure -> Error failure
                | Ok changes when changes.ValueKind <> JsonValueKind.Array ->
                    Error "apply_patch field 'changes' must be an array"
                | Ok changes when changes.GetArrayLength() > LocalFileLimits.maximumPatchFiles limits ->
                    Error "apply_patch has too many changes"
                | Ok changes ->
                    changes.EnumerateArray()
                    |> Seq.fold
                        (fun state change ->
                            match state, parseChange limits change with
                            | Ok collected, Ok parsed -> Ok(parsed :: collected)
                            | Error failure, _
                            | _, Error failure -> Error failure)
                        (Ok [])
                    |> Result.map (List.rev >> fun parsed -> { changes = parsed }))

    let private addString (target: JsonObject) (name: string) (value: string) = target[name] <- JsonValue.Create value

    let private addInt64 (target: JsonObject) (name: string) (value: int64) = target[name] <- JsonValue.Create value

    let private addBool (target: JsonObject) (name: string) (value: bool) = target[name] <- JsonValue.Create value

    let private contentSize = ToolResult.size

    let private exact maximum value =
        ExactText.tryCreate maximum value |> Result.toOption

    let private textContent = ToolResult.tryText

    let private diagnostic contentLimits maximum status reason =
        JsonSerializer.Serialize
            {| status = status
               reason = reason
               mode = "unconfined" |}
        |> textContent contentLimits maximum
        |> Option.orElseWith (fun () -> textContent contentLimits maximum "{\"status\":\"unavailable\"}")
        |> Option.defaultWith (fun () -> invalidOp "validated local-tool result capacity became unusable")

    let private workingDirectory agent attempt =
        Operations.openWorkingDirectory agent (ActionAttempt.action attempt)
        |> Result.map (NonBlankText.text >> ExactText.value)

    let private openMetadata observation delivery =
        let value = JsonObject()
        addString value "status" "ok"
        addString value "mode" "unconfined"
        addString value "path" (LocalOpen.path observation)
        addString value "digest" (observation |> LocalOpen.digest |> ContentDigest.toText)
        addInt64 value "byte_length" (LocalOpen.byteLength observation)
        addString value "media_type" (LocalOpen.mediaType observation)
        addString value "delivery" delivery
        value.ToJsonString()

    let private openResult contentLimits maximum agent observation =
        let inlineResult =
            observation
            |> LocalOpen.text
            |> Option.bind (fun value ->
                match
                    exact contentLimits.maxInlineUtf8Bytes (openMetadata observation "inline_text"),
                    exact contentLimits.maxInlineUtf8Bytes value
                with
                | Some metadata, Some body ->
                    StateContent.tryCreate contentLimits [ AgentContent.Text metadata; AgentContent.Text body ]
                    |> Result.toOption
                    |> Option.filter (fun content -> contentSize content <= maximum)
                | _ -> None)

        match inlineResult with
        | Some content -> Ok content
        | None ->
            let bytes = LocalOpen.bytes observation
            let byteLength = bytes.LongLength

            if byteLength > contentLimits.maxReferencedBytes || byteLength > maximum then
                Error "opened bytes exceed retained-result capacity"
            else
                let metadata = openMetadata observation "content_ref"

                match exact contentLimits.maxInlineUtf8Bytes metadata with
                | None -> Error "open metadata exceeds retained-result capacity"
                | Some metadataText when ExactText.utf8ByteLength metadataText > maximum - byteLength ->
                    Error "open result exceeds retained-result capacity"
                | Some metadataText ->
                    match
                        Content.publish
                            contentLimits.maxReferencedBytes
                            (Agent.store agent)
                            (LocalOpen.mediaType observation)
                            bytes
                    with
                    | Error failure -> Error(sprintf "content publication failed: %A" failure.reason)
                    | Ok reference ->
                        let part =
                            if (LocalOpen.mediaType observation).StartsWith("image/", StringComparison.Ordinal) then
                                AgentContent.Media reference
                            else
                                AgentContent.Reference reference

                        StateContent.tryCreate contentLimits [ AgentContent.Text metadataText; part ]
                        |> Result.mapError (sprintf "open result is invalid: %A")
                        |> Result.bind (fun content ->
                            if contentSize content <= maximum then
                                Ok content
                            else
                                Error "open result exceeds retained-result capacity")

    let private searchKind =
        function
        | LocalSearchHitKind.File -> "file"
        | LocalSearchHitKind.Directory -> "directory"
        | LocalSearchHitKind.Text -> "text"

    let private searchPayload page =
        let root = JsonObject()
        addString root "status" "ok"
        addString root "mode" "unconfined"
        addBool root "complete" (LocalSearchPage.complete page)
        addInt64 root "skipped_excluded" (int64 (LocalSearchPage.skippedExcluded page))
        addInt64 root "skipped_links" (int64 (LocalSearchPage.skippedLinks page))
        addInt64 root "skipped_binary" (int64 (LocalSearchPage.skippedBinary page))
        addInt64 root "skipped_oversized" (int64 (LocalSearchPage.skippedOversized page))
        let hits = JsonArray()

        page
        |> LocalSearchPage.hits
        |> List.iter (fun hit ->
            let value = JsonObject()
            addString value "path" (LocalSearchHit.path hit)
            addString value "kind" (hit |> LocalSearchHit.kind |> searchKind)

            LocalSearchHit.line hit |> Option.iter (int64 >> addInt64 value "line")

            LocalSearchHit.byteColumn hit |> Option.iter (addInt64 value "byte_column")

            LocalSearchHit.preview hit |> Option.iter (addString value "preview")

            addBool value "preview_truncated" (LocalSearchHit.previewTruncated hit)
            hits.Add value)

        root["hits"] <- hits

        LocalSearchPage.continuation page |> Option.iter (addString root "continuation")

        root.ToJsonString()

    let rec private searchRead contentLimits maximum limits authority workingDirectory request =
        match LocalFiles.search limits authority workingDirectory request with
        | Error failure -> Error(sprintf "%A" failure.reason)
        | Ok page ->
            match searchPayload page |> textContent contentLimits maximum with
            | Some content -> Ok content
            | None when request.pageSize > 1 ->
                searchRead
                    contentLimits
                    maximum
                    limits
                    authority
                    workingDirectory
                    { request with
                        pageSize = max 1 (request.pageSize / 2) }
            | None -> Error "one search result exceeds retained-result capacity"

    let private patchIndexes report =
        let paths = LocalPatchReport.intendedDigests report |> List.map fst
        let confirmed = LocalPatchReport.confirmedPaths report |> Set.ofList
        let unresolved = LocalPatchReport.unresolvedPaths report |> Set.ofList

        paths
        |> List.mapi (fun index path -> index, path)
        |> List.fold
            (fun (confirmedIndexes, unresolvedIndexes) (index, path) ->
                (if Set.contains path confirmed then
                     index :: confirmedIndexes
                 else
                     confirmedIndexes),
                (if Set.contains path unresolved then
                     index :: unresolvedIndexes
                 else
                     unresolvedIndexes))
            ([], [])
        |> fun (confirmedIndexes, unresolvedIndexes) -> List.rev confirmedIndexes, List.rev unresolvedIndexes

    let private indexArray (values: int list) =
        let result = JsonArray()
        values |> List.iter (fun value -> result.Add(JsonValue.Create value))
        result

    let private patchPayload status report includeDetails includeFailure =
        let root = JsonObject()
        addString root "status" status
        addString root "mode" "unconfined"
        let confirmed, unresolved = patchIndexes report
        root["confirmed_indexes"] <- indexArray confirmed
        root["unresolved_indexes"] <- indexArray unresolved

        match LocalPatchReport.failure report, includeFailure with
        | Some failure, true -> addString root "failure" failure
        | Some _, false -> addString root "failure_omitted" "result_capacity"
        | None, _ -> ()

        if includeDetails then
            let intended = JsonArray()

            LocalPatchReport.intendedDigests report
            |> List.iteri (fun index (path, digest) ->
                let item = JsonObject()
                addInt64 item "index" (int64 index)
                addString item "path" path
                digest |> Option.iter (ContentDigest.toText >> addString item "intended_digest")
                intended.Add item)

            root["changes"] <- intended
        else
            addString root "details_omitted" "result_capacity"

        root.ToJsonString()

    let private patchResult contentLimits maximum status report =
        patchPayload status report true true
        |> textContent contentLimits maximum
        |> Option.orElseWith (fun () -> patchPayload status report false true |> textContent contentLimits maximum)
        |> Option.orElseWith (fun () -> patchPayload status report false false |> textContent contentLimits maximum)
        |> Option.defaultWith (fun () -> invalidOp "preflighted patch report no longer fits")

    let private patchPreflight contentLimits maximum changeCount =
        let all = [ 0 .. changeCount - 1 ]
        let root = JsonObject()
        addString root "status" "uncertain"
        addString root "mode" "unconfined"
        root["confirmed_indexes"] <- indexArray all
        root["unresolved_indexes"] <- indexArray all
        addString root "details_omitted" "result_capacity"
        addString root "failure_omitted" "result_capacity"
        root.ToJsonString() |> textContent contentLimits maximum |> Option.isSome

    let private inspectionPayload inspection =
        let root = JsonObject()
        addString root "status" "reconciled"
        addString root "mode" "unconfined"
        addString root "state" (LocalPatchInspection.state inspection)
        let items = JsonArray()

        inspection
        |> LocalPatchInspection.items
        |> List.iteri (fun index (path, state) ->
            let item = JsonObject()
            addInt64 item "index" (int64 index)
            addString item "path" path

            addString
                item
                "state"
                (match state with
                 | LocalPatchObservedState.Original -> "original"
                 | LocalPatchObservedState.Intended -> "intended"
                 | LocalPatchObservedState.Changed -> "changed")

            items.Add item)

        root["changes"] <- items
        root.ToJsonString()

    let private invokeRead contentLimits maximum agent read request =
        let attempt = ToolInvocationRequest.attempt request

        match workingDirectory agent attempt with
        | Error failure ->
            ToolInvocation.Refused(
                diagnostic contentLimits maximum "refused" (sprintf "%A" failure.reason),
                Some ResourceUsage.zero
            )
        | Ok directory ->
            match read directory with
            | Ok content -> ToolInvocation.Completed(content, Some ResourceUsage.zero)
            | Error failure ->
                ToolInvocation.Refused(diagnostic contentLimits maximum "refused" failure, Some ResourceUsage.zero)

    let private readReconciliation contentLimits maximum reason =
        ToolReconciliation.ProvenStopped(
            diagnostic contentLimits maximum "observation_unavailable" reason,
            Some ResourceUsage.zero
        )

    let private openAdapter contentLimits maximum limits authority agent =
        let prepare input =
            match parseOpen input with
            | Error failure -> Error(diagnostic contentLimits maximum "refused" failure)
            | Ok path ->
                Ok(fun request (_: CancellationToken) ->
                    task {
                        return
                            invokeRead
                                contentLimits
                                maximum
                                agent
                                (fun directory ->
                                    LocalFiles.openPath limits authority directory path
                                    |> Result.mapError (fun failure -> sprintf "%A" failure.reason)
                                    |> Result.bind (openResult contentLimits maximum agent))
                                request
                    })

        let reconcile _ (_: CancellationToken) =
            task { return readReconciliation contentLimits maximum "the earlier path bytes were not retained" }

        ToolAdapter.create openImplementation prepare reconcile

    let private searchAdapter contentLimits maximum limits authority agent =
        let prepare input =
            match parseSearch limits input with
            | Error failure -> Error(diagnostic contentLimits maximum "refused" failure)
            | Ok searchRequest ->
                Ok(fun request (_: CancellationToken) ->
                    task {
                        return
                            invokeRead
                                contentLimits
                                maximum
                                agent
                                (fun directory ->
                                    searchRead contentLimits maximum limits authority directory searchRequest)
                                request
                    })

        let reconcile _ (_: CancellationToken) =
            task { return readReconciliation contentLimits maximum "the earlier search snapshot was not retained" }

        ToolAdapter.create searchImplementation prepare reconcile

    let private patchAdapter contentLimits maximum limits authority agent =
        let prepare input =
            match parsePatch limits input with
            | Error failure -> Error(diagnostic contentLimits maximum "refused" failure)
            | Ok patchRequest when not (patchPreflight contentLimits maximum patchRequest.changes.Length) ->
                Error(diagnostic contentLimits maximum "refused" "patch outcome metadata exceeds result capacity")
            | Ok patchRequest ->
                Ok(fun request (_: CancellationToken) ->
                    task {
                        let attempt = ToolInvocationRequest.attempt request

                        match workingDirectory agent attempt with
                        | Error failure ->
                            return
                                ToolInvocation.Refused(
                                    diagnostic contentLimits maximum "refused" (sprintf "%A" failure.reason),
                                    Some ResourceUsage.zero
                                )
                        | Ok directory ->
                            match LocalFiles.applyPatch limits authority directory patchRequest with
                            | LocalPatchOutcome.Applied report ->
                                return
                                    ToolInvocation.Completed(
                                        patchResult contentLimits maximum "applied" report,
                                        Some ResourceUsage.zero
                                    )
                            | LocalPatchOutcome.Refused failure ->
                                return
                                    ToolInvocation.Refused(
                                        diagnostic contentLimits maximum "refused" (sprintf "%A" failure.reason),
                                        Some ResourceUsage.zero
                                    )
                            | LocalPatchOutcome.Uncertain report ->
                                return
                                    ToolInvocation.Uncertain(
                                        patchResult contentLimits maximum "uncertain" report,
                                        Some ResourceUsage.zero
                                    )
                    })

        let reconcile request (_: CancellationToken) =
            task {
                let attempt = ToolRecoveryRequest.attempt request

                match parsePatch limits (ActionAttempt.request attempt), workingDirectory agent attempt with
                | Ok patchRequest, Ok directory ->
                    match LocalFiles.inspectPatch limits authority directory patchRequest with
                    | Ok inspection ->
                        let evidence =
                            inspectionPayload inspection
                            |> textContent contentLimits maximum
                            |> Option.orElseWith (fun () ->
                                JsonSerializer.Serialize
                                    {| status = "reconciled"
                                       mode = "unconfined"
                                       state = LocalPatchInspection.state inspection
                                       details_omitted = "result_capacity" |}
                                |> textContent contentLimits maximum)
                            |> Option.defaultWith (fun () ->
                                diagnostic contentLimits maximum "reconciled" "inspection metadata unavailable")

                        return ToolReconciliation.ProvenStopped(evidence, Some ResourceUsage.zero)
                    | Error failure ->
                        return
                            ToolReconciliation.ProvenStopped(
                                diagnostic contentLimits maximum "inspection_failed" (sprintf "%A" failure.reason),
                                Some ResourceUsage.zero
                            )
                | Error failure, _ ->
                    return
                        ToolReconciliation.ProvenStopped(
                            diagnostic contentLimits maximum "inspection_failed" failure,
                            Some ResourceUsage.zero
                        )
                | _, Error failure ->
                    return
                        ToolReconciliation.ProvenStopped(
                            diagnostic contentLimits maximum "inspection_failed" (sprintf "%A" failure.reason),
                            Some ResourceUsage.zero
                        )
            }

        ToolAdapter.create patchImplementation prepare reconcile

    let private binding credential implementation =
        ActionBinding.tryCreate "galatea-local-unconfined" implementation authority credential
        |> Result.defaultWith (fun failure -> invalidOp (sprintf "could not construct local-tool binding: %A" failure))

    let private safety effect repeatability =
        { effect = Some effect
          repeatability = Some repeatability
          conflicts = Some ConflictScope.broad
          recovery = Some RecoveryRule.ReconcileOnly }

    let private registration
        name
        description
        schema
        adapter
        credential
        implementation
        attemptLimits
        resources
        reservation
        safetyClaims
        =
        { discovery =
            { name = name
              description = description
              inputSchema = schema
              adapter = adapter }
          grant =
            { binding = binding credential implementation
              limits = attemptLimits
              resources = resources
              reservation = reservation
              notificationRule = None
              safety = safetyClaims }
          availability = ToolAvailability.Published }

    let create limits stateLimits localAuthority agent attemptLimits resources reservation =
        let contentLimits = StateLimits.content stateLimits

        let maximum =
            min contentLimits.maxInlineUtf8Bytes (ActionAttemptLimits.maximumResultBytes attemptLimits)

        if maximum < 256L then
            Error LocalToolsFailure.ResultCapacityTooSmall
        elif contentLimits.maxParts < 2 then
            Error LocalToolsFailure.ContentShapeTooSmall
        else
            let credential =
                LocalAuthority.root localAuthority
                :: (LocalAuthority.excluded localAuthority |> List.sort)
                |> List.map (fun value -> (Utf8.byteCount value).ToString(CultureInfo.InvariantCulture) + ":" + value)
                |> String.concat "\n"
                |> Utf8.encode
                |> ContentDigest.compute Int64.MaxValue
                |> Result.defaultWith (fun failure -> invalidOp (sprintf "local authority digest failed: %A" failure))
                |> ContentDigest.toText
                |> fun digest -> "root:" + digest

            let safeRead =
                Repeatability.tryProvenSafe "repetition has no local write effect but is not used for recovery"
                |> Result.defaultWith (fun failure -> invalidOp (sprintf "local read safety is invalid: %A" failure))

            let openSchema =
                """{"type":"object","additionalProperties":false,"required":["path"],"properties":{"path":{"type":"string","minLength":1}}}"""

            let searchSchema =
                """{"type":"object","additionalProperties":false,"required":["query"],"properties":{"path":{"type":"string"},"mode":{"enum":["paths","text"]},"query":{"type":"string","minLength":1},"continuation":{"type":"string"},"page_size":{"type":"integer","minimum":1}}}"""

            let patchSchema =
                """{"type":"object","additionalProperties":false,"required":["changes"],"properties":{"changes":{"type":"array","minItems":1,"items":{"oneOf":[{"type":"object","additionalProperties":false,"required":["operation","path","content"],"properties":{"operation":{"const":"create"},"path":{"type":"string","minLength":1},"content":{"type":"string"}}},{"type":"object","additionalProperties":false,"required":["operation","path","expected_digest","hunks"],"properties":{"operation":{"const":"update"},"path":{"type":"string","minLength":1},"expected_digest":{"type":"string","pattern":"^[0-9a-f]{64}$"},"hunks":{"type":"array","minItems":1,"items":{"type":"object","additionalProperties":false,"required":["offset","old","new"],"properties":{"offset":{"type":"integer","minimum":0},"old":{"type":"string"},"new":{"type":"string"}}}}}},{"type":"object","additionalProperties":false,"required":["operation","path","expected_digest"],"properties":{"operation":{"const":"delete"},"path":{"type":"string","minLength":1},"expected_digest":{"type":"string","pattern":"^[0-9a-f]{64}$"}}}]}}}}"""

            Ok
                [ registration
                      "open"
                      "Open one exact regular-file value through the configured UNCONFINED local adapter. Path checks are permission checks, not sandbox confinement."
                      openSchema
                      (openAdapter contentLimits maximum limits localAuthority agent)
                      credential
                      openImplementation
                      attemptLimits
                      resources
                      reservation
                      (safety ActionEffectKind.ReadOnly safeRead)
                  registration
                      "search"
                      "Search bounded paths or strict UTF-8 text through the configured UNCONFINED local adapter with a snapshot-bound continuation."
                      searchSchema
                      (searchAdapter contentLimits maximum limits localAuthority agent)
                      credential
                      searchImplementation
                      attemptLimits
                      resources
                      reservation
                      (safety ActionEffectKind.ReadOnly safeRead)
                  registration
                      "apply_patch"
                      "Apply exact create, UTF-8 byte-offset update, and delete changes through the configured UNCONFINED local adapter. All inputs are checked before target writes; partial proof loss is uncertain."
                      patchSchema
                      (patchAdapter contentLimits maximum limits localAuthority agent)
                      credential
                      patchImplementation
                      attemptLimits
                      resources
                      reservation
                      (safety ActionEffectKind.Mutating Repeatability.unsafeToRepeat) ]
