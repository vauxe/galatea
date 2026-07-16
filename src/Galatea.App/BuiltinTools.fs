namespace Galatea.App

open System
open System.Threading.Tasks
open Galatea.Core
open Galatea.Runtime

// Built-in tools every runtime instance has. The recall tool provides exact memory/history visibility.
module BuiltinTools =

    let recallRef = ToolName "recall"
    let statusRef = ToolName "status"

    // Render curated memory in the supplied deterministic order, tagging each item with its id so the model can retire
    // it. Keep content as Parts, so a recalled multimodal memory re-enters the model as a native Image where the
    // provider supports it; the text fallback still carries a copyable [image <hash> <mediaType> <byteLength>] handle.
    let renderMemoryParts (items: MemoryItem list) : ContentPart list =
        if List.isEmpty items then
            [ Text "(memory is empty)" ]
        else
            items
            |> List.mapi (fun idx i ->
                let (MemoryId id) = i.id

                [ Text(sprintf "%s- [%s]%s " (if idx = 0 then "" else "\n") id (if i.pinned then " (pinned)" else "")) ]
                @ i.content)
            |> List.concat

    type private MemoryRecall =
        { query: string option
          id: string option
          since: int64 option
          until: int64 option
          limit: int option
          afterId: string option }

    [<RequireQualifiedAccess>]
    type HistoryKind =
        | Heard
        | Said
        | Called
        | Noted

    module HistoryKind =
        let text =
            function
            | HistoryKind.Heard -> "heard"
            | HistoryKind.Said -> "said"
            | HistoryKind.Called -> "called"
            | HistoryKind.Noted -> "noted"

        let tryParse =
            function
            | "heard" -> Some HistoryKind.Heard
            | "said" -> Some HistoryKind.Said
            | "called" -> Some HistoryKind.Called
            | "noted" -> Some HistoryKind.Noted
            | _ -> None

    type HistoryRecall =
        { query: string option
          since: int64 option
          until: int64 option
          kind: HistoryKind option
          source: string option
          limit: int option
          beforeSeq: int64 option }

    type ArtifactRecall =
        { query: string option
          limit: int option
          beforeSeq: int64 option
          replySeq: int64 option }

    type BlobRecall =
        { hash: string
          offset: int option
          length: int option }

    [<RequireQualifiedAccess>]
    type StoredRecallRequest =
        | History of HistoryRecall
        | Artifacts of ArtifactRecall
        | Blob of BlobRecall

    [<RequireQualifiedAccess>]
    type private RecallRequest =
        | Memories of MemoryRecall
        | Stored of StoredRecallRequest

    let private parseRecallRequest (raw: string) : Result<RecallRequest, ToolRefusal> =
        let invalid (error: exn) =
            Error
                { code = "invalid_args"
                  detail = error.Message }

        try
            let root =
                match MachineJson.parseObject "recall arguments" raw with
                | Ok value -> value
                | Error reason -> raise (FormatException reason)

            let properties = root.EnumerateObject() |> Seq.toList

            let requireOnly scope names =
                let allowed = Set.ofList names

                properties
                |> List.tryFind (fun property -> not (Set.contains property.Name allowed))
                |> Option.iter (fun property ->
                    raise (
                        FormatException(sprintf "recall field '%s' is not valid for scope '%s'" property.Name scope)
                    ))

            let str (name: string) =
                match root.TryGetProperty name with
                | false, _ -> None
                | true, value when value.ValueKind = Text.Json.JsonValueKind.String ->
                    let text = value.GetString()

                    if String.IsNullOrWhiteSpace text then
                        raise (FormatException(sprintf "recall field '%s' must be a non-empty string" name))

                    Some text
                | _ -> raise (FormatException(sprintf "recall field '%s' must be a string" name))

            let requiredString name =
                str name
                |> Option.defaultWith (fun () -> raise (FormatException(sprintf "recall field '%s' is required" name)))

            let integer (name: string) =
                match root.TryGetProperty name with
                | false, _ -> None
                | true, value when value.ValueKind = Text.Json.JsonValueKind.Number ->
                    let styles =
                        Globalization.NumberStyles.AllowLeadingSign
                        ||| Globalization.NumberStyles.AllowDecimalPoint
                        ||| Globalization.NumberStyles.AllowExponent

                    match Int64.TryParse(value.GetRawText(), styles, Globalization.CultureInfo.InvariantCulture) with
                    | true, number -> Some number
                    | _ ->
                        raise (FormatException(sprintf "recall field '%s' must be an integer in the Int64 range" name))
                | _ -> raise (FormatException(sprintf "recall field '%s' must be an integer" name))

            let integerAtLeast name minimum =
                match integer name with
                | Some value when value < minimum ->
                    raise (FormatException(sprintf "recall field '%s' must be at least %d" name minimum))
                | value -> value

            let boundedInteger name minimum maximum =
                match integerAtLeast name minimum with
                | Some value when value > maximum ->
                    raise (FormatException(sprintf "recall field '%s' must be at most %d" name maximum))
                | Some value -> Some(int value)
                | None -> None

            let interval () =
                let since = integer "since"
                let until = integer "until"

                match since, until with
                | Some lower, Some upper when lower > upper ->
                    raise (FormatException "recall field 'since' must not exceed 'until'")
                | _ -> since, until

            let listLimit () = boundedInteger "limit" 1L 200L

            let activeScope = str "scope" |> Option.defaultValue "memories"

            match activeScope with
            | "memories" ->
                requireOnly "memories" [ "scope"; "query"; "id"; "since"; "until"; "limit"; "afterId" ]
                let since, until = interval ()

                RecallRequest.Memories
                    { query = str "query"
                      id = str "id"
                      since = since
                      until = until
                      limit = listLimit ()
                      afterId = str "afterId" }
            | "history" ->
                requireOnly "history" [ "scope"; "query"; "since"; "until"; "limit"; "beforeSeq"; "kind"; "source" ]

                let since, until = interval ()

                let kind =
                    match str "kind" with
                    | Some value ->
                        HistoryKind.tryParse value
                        |> Option.orElseWith (fun () ->
                            raise (FormatException(sprintf "recall field 'kind' has unsupported value '%s'" value)))
                    | None -> None

                RecallRequest.Stored(
                    StoredRecallRequest.History
                        { query = str "query"
                          since = since
                          until = until
                          kind = kind
                          source = str "source"
                          limit = listLimit ()
                          beforeSeq = integerAtLeast "beforeSeq" 1L }
                )
            | "artifacts" ->
                requireOnly "artifacts" [ "scope"; "query"; "limit"; "beforeSeq"; "replySeq" ]

                let beforeSeq = integerAtLeast "beforeSeq" 1L
                let replySeq = integerAtLeast "replySeq" 1L

                if beforeSeq.IsSome && replySeq.IsSome then
                    raise (FormatException "recall fields 'beforeSeq' and 'replySeq' are mutually exclusive")

                RecallRequest.Stored(
                    StoredRecallRequest.Artifacts
                        { query = str "query"
                          limit = listLimit ()
                          beforeSeq = beforeSeq
                          replySeq = replySeq }
                )
            | "blob" ->
                requireOnly "blob" [ "scope"; "hash"; "offset"; "length" ]
                let hash = requiredString "hash"

                if not (Format.isSha256Hex hash) then
                    raise (FormatException "recall field 'hash' must be 64 lowercase hexadecimal characters")

                RecallRequest.Stored(
                    StoredRecallRequest.Blob
                        { hash = hash
                          offset = boundedInteger "offset" 0L (int64 Int32.MaxValue)
                          length = boundedInteger "length" 1L 12000L }
                )
            | unsupported ->
                raise (FormatException(sprintf "recall field 'scope' has unsupported value '%s'" unsupported))
            |> Ok
        with :? FormatException as error ->
            invalid error

    // Keep a memory item only if it satisfies every provided filter (AND). Deterministic and exact — never approximate.
    let private matchesMemory (filter: MemoryRecall) (item: MemoryItem) : bool =
        let matchesQuery =
            match filter.query with
            | Some query -> (Format.partsText item.content).ToLowerInvariant().Contains(query.ToLowerInvariant())
            | None -> true

        let matchesId =
            match filter.id with
            | Some expected -> let (MemoryId id) = item.id in id = expected
            | None -> true

        let (Instant committedAt) = item.committedAt

        let matchesSince =
            match filter.since with
            | Some since -> committedAt >= since
            | None -> true

        let matchesUntil =
            match filter.until with
            | Some until -> committedAt <= until
            | None -> true

        matchesQuery && matchesId && matchesSince && matchesUntil

    let private parseClosedToolObject
        (tool: string)
        (allowed: Set<string>)
        (raw: string)
        (parse: Text.Json.JsonElement -> Result<'value, string>)
        : Result<'value, string> =
        match MachineJson.parseObject (sprintf "%s arguments" tool) raw with
        | Error reason -> Error reason
        | Ok root ->
            match
                root.EnumerateObject()
                |> Seq.tryFind (fun property -> not (Set.contains property.Name allowed))
            with
            | Some property -> Error(sprintf "%s does not accept field '%s'" tool property.Name)
            | None -> parse root

    // JSON Schema's `integer` is a mathematical value, not a lexical form: 1, 1.0, and 1e0 are equivalent. Parsing the
    // raw token preserves the exact Int64 value instead of routing an absolute instant through floating point.
    let private tryParseWakeInstant (value: Text.Json.JsonElement) =
        let styles =
            Globalization.NumberStyles.AllowLeadingSign
            ||| Globalization.NumberStyles.AllowDecimalPoint
            ||| Globalization.NumberStyles.AllowExponent

        match Int64.TryParse(value.GetRawText(), styles, Globalization.CultureInfo.InvariantCulture) with
        | true, milliseconds when milliseconds >= 0L -> Some(Instant milliseconds)
        | _ -> None

    let private parseWakeArgs (raw: string) : Result<Instant, string> =
        parseClosedToolObject "wake" (set [ "at" ]) raw (fun root ->
            match root.TryGetProperty "at" with
            | false, _ -> Error "wake requires field 'at'"
            | true, value when value.ValueKind = Text.Json.JsonValueKind.Number ->
                match tryParseWakeInstant value with
                | Some instant -> Ok instant
                | _ -> Error "wake field 'at' must be an integer between 0 and 9223372036854775807"
            | _ -> Error "wake field 'at' must be an integer")

    let private parseNoArgs (tool: string) (raw: string) : Result<unit, string> =
        parseClosedToolObject tool Set.empty raw (fun _ -> Ok())

    // Memory/profile and scheduled wake handlers are un-gateable tools (not core commands). Their rebuildable
    // projections advance only from a recorded call closed by a successful terminal event.
    let memoryAndWakeTools (memory: CuratedMemory) : Map<string, ToolDefinition * ToolRegistry.Handler> =
        let mk name desc schema (h: ToolRegistry.Handler) =
            name,
            ({ tool = ToolName name
               description = desc
               schema = Some schema },
             h)

        let idSchema desc =
            sprintf
                """"id":{"type":"string","pattern":"%s","minLength":1,"maxLength":%d,"description":"%s"}"""
                FileMemory.idPattern
                FileMemory.idMaxLength
                desc

        let memoryReturned message edit =
            task {
                match! memory.validate edit with
                | Ok() -> return ToolOutcome.returned [ Text message ]
                | Error reason -> return ToolOutcome.refused "memory_edit_refused" reason
            }

        Map.ofList
            [ mk
                  "remember"
                  "Append or update a memory item kept across runs: {\"content\": \"...\"}. Optional: {\"id\": \"<an id shown in recall>\"} updates that item in place; {\"pin\": true} furnishes the item into every model call's frame (false unpins; omitted keeps its pin); {\"images\": [\"<paste an [image ...] handle from context>\"]} keeps an input image with it. The reserved id \"profile\" is the pinned standing self-entry."
                  (sprintf
                      """{"type":"object","additionalProperties":false,"properties":{"content":{"type":"string","minLength":1,"pattern":"\\S"},%s,"pin":{"type":"boolean","description":"true furnishes this entry every model call; false unpins non-profile entries; omitted preserves the current pin"},"images":{"type":"array","items":{"type":"string"},"description":"image handles present in context; one invalid handle refuses the complete edit"}},"required":["content"]}"""
                      (idSchema "optional memory id to upsert; 1-80 letters, digits, _ or -"))
                  (fun (ToolArgs raw) ->
                      task {
                          match FileMemory.parseRemember raw with
                          | Error reason -> return ToolOutcome.refused "invalid_args" reason
                          | Ok edit -> return! memoryReturned "remembered." edit
                      })
              mk
                  "retire"
                  "Retire a memory by its id — it stops appearing in recall (and leaves the frame if pinned); the ledger keeps the edit history underneath: {\"id\": \"<the bracketed id shown in recall>\"}."
                  (sprintf
                      """{"type":"object","additionalProperties":false,"properties":{%s},"required":["id"]}"""
                      (idSchema "the bracketed id shown in recall"))
                  (fun (ToolArgs raw) ->
                      task {
                          match FileMemory.parseRetire raw with
                          | Error reason -> return ToolOutcome.refused "invalid_args" reason
                          | Ok edit -> return! memoryReturned "retired." edit
                      })
              mk
                  "wake"
                  "Schedule the next wake at an absolute Unix millisecond instant: {\"at\": <unix milliseconds>}."
                  """{"type":"object","additionalProperties":false,"properties":{"at":{"type":"integer","minimum":0,"maximum":9223372036854775807,"description":"absolute Unix time in milliseconds"}},"required":["at"]}"""
                  (fun (ToolArgs raw) ->
                      task {
                          match parseWakeArgs raw with
                          | Ok(Instant milliseconds) ->
                              return ToolOutcome.returned [ Text(sprintf "armed — wake at %d." milliseconds) ]
                          | Error reason -> return ToolOutcome.refused "invalid_args" reason
                      }) ]

    let private pageSize requested =
        match requested with
        | None -> 50
        | Some size when 1 <= size && size <= 200 -> size
        | Some size -> invalidArg "requested" (sprintf "recall page size %d is outside 1..200" size)

    // recall scope:history — project semantic history into a transcript, filtered by exact fields. Each selected
    // semantic event is one cursor unit, so an event with several parts is never split across beforeSeq pages.
    // Channels are `heard`, `said`, `called`, and `noted`; operational attempts and failures never appear here.
    let private projectHistory (history: Store.SemanticHistoryRecord) =
        let record = history.record
        let (SemanticSeq sequence) = record.sequence
        let whoOf (Principal principal) = principal

        let entries =
            match record.event with
            | Input(principal, parts) ->
                if List.isEmpty parts then
                    [ 0, HistoryKind.Heard, whoOf principal, "(empty input)" ]
                else
                    parts
                    |> List.mapi (fun index part ->
                        index, HistoryKind.Heard, whoOf principal, Format.partsText [ part ])
            | Reply parts ->
                if List.isEmpty parts then
                    [ 0, HistoryKind.Said, "I", "(empty reply)" ]
                else
                    parts
                    |> List.mapi (fun index part ->
                        match part with
                        | ReplyPart.Content content -> index, HistoryKind.Said, "I", Format.partsText [ content ]
                        | ReplyPart.ToolCall(contract, ToolArgs args) ->
                            let (ToolName name) = contract.name
                            index, HistoryKind.Called, name, args)
            | ToolResolved(_, outcome) ->
                let tool =
                    history.tool
                    |> Option.map (fun (ToolName name) -> name)
                    |> Option.defaultWith (fun () -> invalidOp "a recalled tool result has no tool attribution")

                match outcome with
                | Returned returned ->
                    if List.isEmpty returned.content then
                        [ 0, HistoryKind.Noted, tool, "(empty result)" ]
                    else
                        returned.content
                        |> List.mapi (fun index part -> index, HistoryKind.Noted, tool, Format.partsText [ part ])
                | Refused refusal -> [ 0, HistoryKind.Noted, tool, "refused — " + ToolOutcome.refusalText refusal ]
                | Uncertain uncertainty ->
                    [ 0, HistoryKind.Noted, tool, Format.partsText (ToolOutcome.project (Uncertain uncertainty)) ]

        sequence, record.timestamp, entries

    let private selectHistory (filter: HistoryRecall) history =
        let sequence, timestamp, entries = projectHistory history
        let lowercase (text: string) = text.ToLowerInvariant()

        let selected =
            entries
            |> List.filter (fun (_, kind, source, body) ->
                (filter.query
                 |> Option.forall (fun query -> (lowercase body).Contains(lowercase query)))
                && (filter.since |> Option.forall (fun since -> timestamp >= since))
                && (filter.until |> Option.forall (fun until -> timestamp <= until))
                && (filter.kind |> Option.forall ((=) kind))
                && (filter.source
                    |> Option.forall (fun expected -> (lowercase source).Contains(lowercase expected))))

        if
            (filter.beforeSeq |> Option.forall (fun cursor -> sequence < cursor))
            && not (List.isEmpty selected)
        then
            Some(sequence, timestamp, selected)
        else
            None

    let private historyOutcome hadHistory hasMore kept =
        let body =
            if List.isEmpty kept then
                if hadHistory then
                    "(no matching history)"
                else
                    "(no history yet)"
            else
                kept
                |> List.collect (fun (sequence, timestamp, entries) ->
                    entries
                    |> List.map (fun (part, kind, source, text) ->
                        sprintf
                            "[seq=%d part=%d ts=%d %s] %s: %s"
                            sequence
                            part
                            timestamp
                            (HistoryKind.text kind)
                            source
                            text))
                |> String.concat "\n"

        let cursor =
            if hasMore then
                let sequence, _, _ = List.last kept
                sprintf "\n[nextBeforeSeq: %d]" sequence
            else
                ""

        ToolOutcome.returned [ Text(body + cursor) ]

    // Pure page rendering for tests and adapters that already own a bounded descending page.
    let renderHistory (records: Store.SemanticHistoryRecord list) (filter: HistoryRecall) : ToolOutcome =
        let matching = records |> List.choose (selectHistory filter)
        let size = pageSize filter.limit
        let kept = matching |> List.truncate size
        historyOutcome (not (List.isEmpty records)) (List.length matching > List.length kept) kept

    // Exact filtered recall over a bounded page reader. Rare matches may scan the whole store, but live memory never
    // grows with store history: only one fixed page and at most limit + 1 matching semantic events are retained.
    let recallHistory
        (readPage: SemanticSeq option -> int -> Store.SemanticHistoryRecord list)
        (filter: HistoryRecall)
        : ToolOutcome =
        let size = pageSize filter.limit
        let batchSize = 64
        let hadHistory = not (List.isEmpty (readPage None 1))

        let found =
            Collections.Generic.List<int64 * int64 * (int * HistoryKind * string * string) list>()

        let mutable cursor = filter.beforeSeq |> Option.map SemanticSeq
        let mutable scanning = true

        while scanning && found.Count <= size do
            let page = readPage cursor batchSize

            for record in page do
                if found.Count <= size then
                    match selectHistory filter record with
                    | Some selected -> found.Add selected
                    | None -> ()

            match List.tryLast page with
            | Some last when List.length page = batchSize && found.Count <= size -> cursor <- Some last.record.sequence
            | _ -> scanning <- false

        let kept = found |> Seq.truncate size |> List.ofSeq
        historyOutcome hadHistory (found.Count > size) kept

    let private matchesArtifact (filter: ArtifactRecall) (artifact: ProviderArtifact) =
        let (SemanticSeq sequence) = artifact.replySeq

        (filter.replySeq |> Option.forall ((=) sequence))
        && (filter.beforeSeq |> Option.forall (fun cursor -> sequence < cursor))
        && (filter.query
            |> Option.forall (fun query -> artifact.artifact.ToLowerInvariant().Contains(query.ToLowerInvariant())))

    let private artifactOutcome hadArtifacts hasMore (artifacts: ProviderArtifact list) =
        let render (artifact: ProviderArtifact) =
            let (SemanticSeq replySequence) = artifact.replySeq
            let (SemanticSeq basedOn) = artifact.basedOn
            let (Digest frameDigest) = artifact.frameDigest
            let (ModelIdentity model) = artifact.model
            let (AuthorityRevision authorityRevision) = artifact.authorityRevision
            let (CatalogRevision catalogRevision) = artifact.catalogRevision
            let (Digest artifactDigest) = artifact.artifactDigest

            sprintf
                "[replySeq=%d basedOn=%d model=%s provider=%s endpoint=%s credentialPrincipal=%s authorityRevision=%s catalogRevision=%s frameDigest=%s artifactHash=%s]\n%s"
                replySequence
                basedOn
                model
                artifact.provider
                artifact.endpoint
                artifact.credentialPrincipal
                authorityRevision
                catalogRevision
                frameDigest
                artifactDigest
                artifact.artifact

        let body =
            match artifacts with
            | [] when not hadArtifacts -> "(no provider artifacts yet)"
            | [] -> "(no matching provider artifacts)"
            | values -> values |> List.map render |> String.concat "\n"

        let cursor =
            if hasMore then
                let (SemanticSeq sequence) = (List.last artifacts).replySeq
                sprintf "\n[nextBeforeSeq: %d]" sequence
            else
                ""

        ToolOutcome.returned [ Text(body + cursor) ]

    let renderArtifacts (artifacts: ProviderArtifact list) (filter: ArtifactRecall) : ToolOutcome =
        let matching =
            artifacts
            |> List.sortByDescending (fun artifact -> let (SemanticSeq sequence) = artifact.replySeq in sequence)
            |> List.filter (matchesArtifact filter)

        let size = pageSize filter.limit
        let kept = matching |> List.truncate size
        artifactOutcome (not (List.isEmpty artifacts)) (List.length matching > List.length kept) kept

    let recallArtifacts
        (readPage: SemanticSeq option -> int -> ProviderArtifact list)
        (readExact: SemanticSeq -> ProviderArtifact option)
        (filter: ArtifactRecall)
        : ToolOutcome =
        let hadArtifacts = not (List.isEmpty (readPage None 1))
        let size = pageSize filter.limit

        match filter.replySeq with
        | Some sequence ->
            let kept =
                readExact (SemanticSeq sequence)
                |> Option.filter (matchesArtifact filter)
                |> Option.toList

            artifactOutcome hadArtifacts false kept
        | None ->
            let batchSize = 64
            let found = Collections.Generic.List<ProviderArtifact>()
            let mutable cursor = filter.beforeSeq |> Option.map SemanticSeq
            let mutable scanning = true

            while scanning && found.Count <= size do
                let page = readPage cursor batchSize

                for artifact in page do
                    if found.Count <= size && matchesArtifact filter artifact then
                        found.Add artifact

                match List.tryLast page with
                | Some last when List.length page = batchSize && found.Count <= size -> cursor <- Some last.replySeq
                | _ -> scanning <- false

            let kept = found |> Seq.truncate size |> List.ofSeq
            artifactOutcome hadArtifacts (found.Count > size) kept

    let readBlob (blobs: BlobStore) (request: BlobRecall) : Task<ToolOutcome> =
        task {
            let hash = request.hash

            if String.IsNullOrWhiteSpace hash || not (Format.isSha256Hex hash) then
                return ToolOutcome.refused "invalid_blob_hash" "hash must be 64 lowercase hexadecimal characters"
            else
                try
                    match! blobs.find hash with
                    | None ->
                        return ToolOutcome.refused "blob_not_found" (sprintf "no blob exists at content hash '%s'" hash)
                    | Some(blob, _) when Format.isImageMediaType blob.mediaType ->
                        if request.offset.IsSome || request.length.IsSome then
                            return
                                ToolOutcome.refused
                                    "blob_image_paging_unsupported"
                                    "image blobs must be recalled without offset or length"
                        else
                            return ToolOutcome.returned [ Image blob ]
                    | Some(_, bytes) ->
                        let decoded =
                            try
                                Ok(Text.UTF8Encoding(false, true).GetString bytes)
                            with :? Text.DecoderFallbackException ->
                                Error(
                                    ToolOutcome.refused
                                        "blob_invalid_utf8"
                                        "non-image blob bytes are not valid UTF-8 text"
                                )

                        match decoded with
                        | Error refusal -> return refusal
                        | Ok text ->
                            let boundaries = ResizeArray<int>()
                            let mutable utf16Offset = 0
                            boundaries.Add utf16Offset

                            while utf16Offset < text.Length do
                                let rune = Text.Rune.GetRuneAt(text, utf16Offset)
                                utf16Offset <- utf16Offset + rune.Utf16SequenceLength
                                boundaries.Add utf16Offset

                            let scalarLength = boundaries.Count - 1

                            match request.offset with
                            | Some offset when offset < 0 ->
                                return ToolOutcome.refused "invalid_blob_offset" "blob offset must be at least 0"
                            | Some offset when offset > scalarLength ->
                                return
                                    ToolOutcome.refused
                                        "invalid_blob_offset"
                                        (sprintf "blob offset %d exceeds Unicode scalar length %d" offset scalarLength)
                            | _ ->
                                match request.length with
                                | Some length when length < 1 || length > 12000 ->
                                    return
                                        ToolOutcome.refused
                                            "invalid_blob_length"
                                            "blob length must be between 1 and 12000 Unicode scalar values"
                                | _ ->
                                    let offset = request.offset |> Option.defaultValue 0
                                    let requested = request.length |> Option.defaultValue 8000
                                    let count = min requested (scalarLength - offset)
                                    let startIndex = boundaries[offset]
                                    let endIndex = boundaries[offset + count]
                                    let content = text.Substring(startIndex, endIndex - startIndex)
                                    let next = offset + count

                                    let header =
                                        if next < scalarLength then
                                            sprintf
                                                "[blob %s offset=%d nextOffset=%d length=%d]\n"
                                                hash
                                                offset
                                                next
                                                scalarLength
                                        else
                                            sprintf "[blob %s offset=%d length=%d complete]\n" hash offset scalarLength

                                    return ToolOutcome.returned [ Text(header + content) ]
                with error ->
                    return ToolOutcome.refused "blob_read_failed" error.Message
        }

    let recallStored (storeDir: string) (blobs: BlobStore) (request: StoredRecallRequest) : Task<ToolOutcome> =
        match request with
        | StoredRecallRequest.History filter ->
            Task.FromResult(recallHistory (Store.readSemanticBefore storeDir) filter)
        | StoredRecallRequest.Artifacts filter ->
            Task.FromResult(
                recallArtifacts
                    (Store.readProviderArtifactsBefore storeDir)
                    (Store.tryReadProviderArtifact storeDir)
                    filter
            )
        | StoredRecallRequest.Blob filter -> readBlob blobs filter

    let private recallScope =
        function
        | StoredRecallRequest.History _ -> "history"
        | StoredRecallRequest.Artifacts _ -> "artifacts"
        | StoredRecallRequest.Blob _ -> "blob"

    // recall = the inward read of curated memory or an explicitly selected durable scope supplied by the shell.
    let handlers
        (memory: CuratedMemory)
        (clock: Clock)
        (statusReader: (unit -> ToolOutcome) option)
        (recallStored: (StoredRecallRequest -> Task<ToolOutcome>) option)
        (extra: Map<string, ToolRegistry.Entry>)
        : Map<string, ToolRegistry.Entry> =
        let (ToolName name) = recallRef

        let schema =
            { tool = recallRef
              description =
                "Exact recall. {} reads curated memories ordered by id; afterId is exclusive. history and artifacts are newest-first and beforeSeq is exclusive. Artifact replySeq is exact and cannot be combined with beforeSeq. blob reads exact-hash text by Unicode-scalar offset/length; images return whole and reject paging fields. query is a case-insensitive substring and filters combine with AND. Invalid or inapplicable fields are refused. List limits are 1-200 items; blob length is 1-12000 scalars."
              schema =
                Some(
                    String.concat
                        ""
                        [ """{"type":"object","oneOf":["""
                          """{"type":"object","additionalProperties":false,"properties":{"scope":{"type":"string","enum":["memories"]},"query":{"type":"string","minLength":1,"pattern":"\\S"},"id":{"type":"string","minLength":1,"pattern":"\\S"},"since":{"type":"integer","minimum":-9223372036854775808,"maximum":9223372036854775807},"until":{"type":"integer","minimum":-9223372036854775808,"maximum":9223372036854775807},"limit":{"type":"integer","minimum":1,"maximum":200},"afterId":{"type":"string","minLength":1,"pattern":"\\S"}}}"""
                          """,{"type":"object","additionalProperties":false,"properties":{"scope":{"type":"string","enum":["history"]},"query":{"type":"string","minLength":1,"pattern":"\\S"},"since":{"type":"integer","minimum":-9223372036854775808,"maximum":9223372036854775807},"until":{"type":"integer","minimum":-9223372036854775808,"maximum":9223372036854775807},"kind":{"type":"string","enum":["heard","said","called","noted"]},"source":{"type":"string","minLength":1,"pattern":"\\S"},"limit":{"type":"integer","minimum":1,"maximum":200},"beforeSeq":{"type":"integer","minimum":1,"maximum":9223372036854775807}},"required":["scope"]}"""
                          """,{"type":"object","additionalProperties":false,"properties":{"scope":{"type":"string","enum":["artifacts"]},"query":{"type":"string","minLength":1,"pattern":"\\S"},"limit":{"type":"integer","minimum":1,"maximum":200},"beforeSeq":{"type":"integer","minimum":1,"maximum":9223372036854775807},"replySeq":{"type":"integer","minimum":1,"maximum":9223372036854775807}},"required":["scope"],"not":{"required":["beforeSeq","replySeq"]}}"""
                          """,{"type":"object","additionalProperties":false,"properties":{"scope":{"type":"string","enum":["blob"]},"hash":{"type":"string","pattern":"^[0-9a-f]{64}$"},"offset":{"type":"integer","minimum":0,"maximum":2147483647},"length":{"type":"integer","minimum":1,"maximum":12000}},"required":["scope","hash"]}"""
                          "]}" ]
                ) }

        let handler: ToolRegistry.Handler =
            fun (ToolArgs raw) ->
                task {
                    match parseRecallRequest raw with
                    | Error refusal -> return Refused refusal
                    | Ok request ->
                        match request with
                        | RecallRequest.Memories filter ->
                            let! all = memory.readAll ()

                            let matching =
                                all
                                |> List.filter (matchesMemory filter)
                                |> List.sortBy (fun item -> let (MemoryId id) = item.id in id)
                                |> List.filter (fun item ->
                                    let (MemoryId id) = item.id

                                    filter.afterId
                                    |> Option.forall (fun cursor -> String.CompareOrdinal(id, cursor) > 0))

                            let kept = matching |> List.truncate (pageSize filter.limit)
                            let hasMore = List.length matching > List.length kept

                            if List.isEmpty kept && not (List.isEmpty all) then
                                return ToolOutcome.returned [ Text "(no matching memory)" ]
                            else
                                let content = renderMemoryParts kept

                                let cursor =
                                    if hasMore then
                                        let (MemoryId id) = (List.last kept).id
                                        [ Text(sprintf "\n[nextAfterId: %s]" id) ]
                                    else
                                        []

                                return ToolOutcome.returned (content @ cursor)
                        | RecallRequest.Stored stored ->
                            match recallStored with
                            | Some read -> return! read stored
                            | None ->
                                return
                                    ToolOutcome.refused
                                        "recall_scope_unavailable"
                                        (sprintf "recall scope '%s' is unavailable in this context" (recallScope stored))
                }
        // Recall and status are un-gateable substrate self-reads. A context without live status sources says so through
        // the same stable tool; every other name remains owner-selected external reach.
        let withRecall =
            Map.add name (ToolRegistry.immediate "builtin/recall:v1" schema handler) extra

        let statusSchema =
            { tool = statusRef
              description =
                "Read the current runtime situation: identity, time, cadence, armed wakes, the watermark, and substrate health. Runtime condition only — detailed system queries go through run. Pass {}."
              schema = Some """{"type":"object","additionalProperties":false,"properties":{}}""" }

        let statusHandler: ToolRegistry.Handler =
            fun (ToolArgs raw) ->
                match parseNoArgs "status" raw with
                | Error reason -> Task.FromResult(ToolOutcome.refused "invalid_args" reason)
                | Ok() ->
                    statusReader
                    |> Option.map (fun reader -> reader ())
                    |> Option.defaultValue (
                        ToolOutcome.returned [ Text "(live status is unavailable in this context)" ]
                    )
                    |> Task.FromResult

        let (ToolName statusName) = statusRef

        let inward =
            Map.add statusName (ToolRegistry.immediate "builtin/status:v1" statusSchema statusHandler) withRecall

        // Memory/profile and scheduled wake tools, layered on top (un-gateable — an external tool of the same name can't shadow them).
        (inward, memoryAndWakeTools memory)
        ||> Map.fold (fun accumulated name (definition, handler) ->
            Map.add name (ToolRegistry.immediate ("builtin/" + name + ":v1") definition handler) accumulated)

    // A tool runtime carrying the inward self-read built-ins (recall + status) plus any extra external handlers.
    let registry
        (memory: CuratedMemory)
        (clock: Clock)
        (statusReader: (unit -> ToolOutcome) option)
        (recallStored: (StoredRecallRequest -> Task<ToolOutcome>) option)
        (extra: Map<string, ToolRegistry.Entry>)
        : ToolRuntime =
        ToolRegistry.create (handlers memory clock statusReader recallStored extra)
