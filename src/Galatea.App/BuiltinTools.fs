namespace Galatea.App

open System
open System.Threading.Tasks
open Galatea.Core
open Galatea.Runtime

// Built-in tools every runtime instance has. The recall tool provides exact memory/history visibility.
module BuiltinTools =

    let recallRef = ToolName "recall"
    let statusRef = ToolName "status"
    let findToolRef = ToolName "find_tool"

    // Render the curated memory, oldest-first, each item tagged with its id so the model can Retire it. Keep content as
    // Parts, so a recalled multimodal memory re-enters the model as a native Image where the provider supports it; the
    // text fallback still carries a copyable [image <hash> <mediaType> <byteLength>] handle.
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

    // recall's exact filter (no relevance ranking, ever). `scope` = "memories" (default curated memories) or
    // "history" (the ledger transcript). query = case-insensitive substring; id = a memory id; since/until = inclusive
    // epoch-ms range; kind/source = history-only (heard|said|called|noted, and who). Stable cursors are afterId for
    // memories and beforeSeq for history/artifacts. scope:blob uses hash/offset; the store supplies the media type. Provided
    // filters AND together; absent → no constraint. A malformed/non-object arg yields the no-op filter (reads all).
    type RecallFilter =
        { query: string option
          id: string option
          since: int64 option
          until: int64 option
          scope: string option
          kind: string option
          source: string option
          limit: int option
          afterId: string option
          beforeSeq: int64 option
          replySeq: int64 option
          hash: string option
          offset: int option }

    let private parseRecallFilter (raw: string) : RecallFilter =
        let empty =
            { query = None
              id = None
              since = None
              until = None
              scope = None
              kind = None
              source = None
              limit = None
              afterId = None
              beforeSeq = None
              replySeq = None
              hash = None
              offset = None }

        if String.IsNullOrWhiteSpace raw then
            empty
        else
            try
                use doc = System.Text.Json.JsonDocument.Parse raw
                let root = doc.RootElement

                if root.ValueKind <> Text.Json.JsonValueKind.Object then
                    empty
                else
                    let str (name: string) =
                        match root.TryGetProperty name with
                        | true, v when v.ValueKind = Text.Json.JsonValueKind.String ->
                            match v.GetString() with
                            | "" -> None
                            | s -> Some s
                        | _ -> None

                    let num (name: string) =
                        match root.TryGetProperty name with
                        | true, v when v.ValueKind = Text.Json.JsonValueKind.Number ->
                            match v.TryGetInt64() with
                            | true, n -> Some n
                            | _ -> None
                        | _ -> None
                    // clamp limit into int range so a huge value reads as "all", never wraps negative (→ silently empty)
                    let limit =
                        num "limit" |> Option.map (fun n -> int (min (max 0L n) (int64 Int32.MaxValue)))

                    { query = str "query"
                      id = str "id"
                      since = num "since"
                      until = num "until"
                      scope = str "scope"
                      kind = str "kind"
                      source = str "source"
                      limit = limit
                      afterId = str "afterId"
                      beforeSeq = num "beforeSeq"
                      replySeq = num "replySeq"
                      hash = str "hash"
                      offset =
                        num "offset"
                        |> Option.map (fun n -> int (min (max 0L n) (int64 Int32.MaxValue))) }
            with _ ->
                empty

    // Keep a memory item only if it satisfies every provided filter (AND). Deterministic and exact — never approximate.
    let private matchesMemory (f: RecallFilter) (it: MemoryItem) : bool =
        let okQuery =
            match f.query with
            | Some q -> (Format.partsText it.content).ToLowerInvariant().Contains(q.ToLowerInvariant())
            | None -> true

        let okId =
            match f.id with
            | Some i -> let (MemoryId id) = it.id in id = i
            | None -> true

        let (Instant c) = it.createdAt

        let okSince =
            match f.since with
            | Some s -> c >= s
            | None -> true

        let okUntil =
            match f.until with
            | Some u -> c <= u
            | None -> true

        okQuery && okId && okSince && okUntil

    let private numField (name: string) (raw: string) : float option =
        if String.IsNullOrWhiteSpace raw then
            None
        else
            try
                use d = System.Text.Json.JsonDocument.Parse raw

                match d.RootElement.TryGetProperty name with
                | true, v when v.ValueKind = Text.Json.JsonValueKind.Number ->
                    match v.TryGetDouble() with
                    | true, n -> Some n
                    | _ -> None
                | _ -> None
            with _ ->
                None

    // Memory/profile and scheduled wake handlers are un-gateable tools (not core commands). Successful mutations carry
    // normalized receipts; committed ToolResolved events, not model-authored arguments or pre-commit handler effects,
    // advance their rebuildable projections.
    let memoryAndWakeTools (memory: CuratedMemory) (clock: Clock) : Map<string, ToolDefinition * ToolRegistry.Handler> =
        let mk name desc (h: ToolRegistry.Handler) =
            name,
            ({ tool = ToolName name
               description = desc
               schema = None },
             h)

        let memoryReturned message edit =
            task {
                match! memory.validate edit with
                | Ok() -> return ToolOutcome.returnedWithReceipt (FileMemory.memoryReceipt edit) [ Text message ]
                | Error reason -> return ToolOutcome.refused "memory_edit_refused" reason
            }

        Map.ofList
            [ mk
                  "remember"
                  "Append or update a memory item kept across runs: {\"content\": \"...\"}. Optional: {\"id\": \"<an id shown in recall>\"} updates that item in place; {\"pin\": true} furnishes the item into every model call's frame (false unpins; omitted keeps its pin); {\"images\": [\"<paste an [image ...] handle from context>\"]} keeps an input image with it. The reserved id \"profile\" is the pinned standing self-entry."
                  (fun (ToolArgs raw) ->
                      task {
                          match FileMemory.parseEditOf "remember" raw with
                          | None -> return ToolOutcome.refused "invalid_args" "remember requires non-empty content"
                          | Some(Error reason) -> return ToolOutcome.refused "invalid_args" reason
                          | Some(Ok e) -> return! memoryReturned "remembered." e
                      })
              mk
                  "retire"
                  "Retire a memory by its id — it stops appearing in recall (and leaves the frame if pinned); the ledger keeps the edit history underneath: {\"id\": \"<the bracketed id shown in recall>\"}."
                  (fun (ToolArgs raw) ->
                      task {
                          match FileMemory.parseEditOf "retire" raw with
                          | None -> return ToolOutcome.refused "invalid_args" "retire requires an id"
                          | Some(Error reason) -> return ToolOutcome.refused "invalid_args" reason
                          | Some(Ok e) -> return! memoryReturned "retired." e
                      })
              mk
                  "wake"
                  "Schedule the next wake: rest now and receive a wake input later: {\"seconds\": <number from now>}."
                  (fun (ToolArgs raw) ->
                      task {
                          match numField "seconds" raw with
                          | Some s when Double.IsFinite s && s >= 0.0 && s * 1000.0 < 9.0e18 ->
                              let (Instant now) = clock.now ()
                              let delay = int64 (s * 1000.0)

                              if now <= Int64.MaxValue - delay then
                                  let instant = Instant(now + delay)

                                  return
                                      ToolOutcome.returnedWithReceipt
                                          (FileWake.receipt instant)
                                          [ Text(sprintf "armed — wake in about %g seconds." s) ]
                              else
                                  return ToolOutcome.refused "wake_out_of_range" "wake time is out of range"
                          | _ ->
                              return
                                  ToolOutcome.refused "invalid_args" "wake requires a non-negative number of seconds"
                      }) ]
        // attach each memory/wake tool's parameter schema (typed args for the model; same channel MCP tools now use)
        |> Map.map (fun name (s, h) ->
            let idSchema desc =
                sprintf
                    """"id":{"type":"string","pattern":"%s","not":{"pattern":"%s"},"minLength":1,"maxLength":%d,"description":"%s"}"""
                    FileMemory.idPattern
                    FileMemory.idInvalidCharPattern
                    FileMemory.idMaxLength
                    desc

            let sc =
                match name with
                | "remember" ->
                    Some(
                        sprintf
                            """{"type":"object","properties":{"content":{"type":"string"},%s,"pin":{"type":"boolean","description":"true furnishes this entry every model call; false unpins non-profile entries; omitted preserves the current pin"},"images":{"type":"array","items":{"type":"string"},"description":"image handles present in context"}},"required":["content"]}"""
                            (idSchema "optional memory id to upsert; 1-80 letters, digits, _ or -")
                    )
                | "retire" ->
                    Some(
                        sprintf
                            """{"type":"object","properties":{%s},"required":["id"]}"""
                            (idSchema "the bracketed id shown in recall")
                    )
                | "wake" ->
                    Some
                        """{"type":"object","properties":{"seconds":{"type":"number","description":"seconds from now to schedule the wake"}},"required":["seconds"]}"""
                | _ -> None

            { s with schema = sc }, h)

    let private pageSize requested =
        requested |> Option.defaultValue 50 |> max 1 |> min 200

    // recall scope:history — project semantic history into a transcript, filtered by exact fields. Each selected
    // semantic event is one cursor unit, so an event with several parts is never split across beforeSeq pages.
    // Channels are `heard`, `said`, `called`, and `noted`; operational attempts and failures never appear here.
    let renderHistory (records: SemanticRecord list) (f: RecallFilter) : ToolOutcome =
        let whoOf (Principal principal) = principal

        let toolByCid =
            records
            |> List.collect (fun record ->
                match record.event with
                | Reply parts ->
                    ReplyPart.calls record.sequence parts
                    |> List.map (fun (callId, contract, _) ->
                        let (ToolName name) = contract.name
                        callId, name)
                | _ -> [])
            |> Map.ofList

        let events =
            records
            |> List.choose (fun record ->
                let (SemanticSeq sequence) = record.sequence

                let entries =
                    match record.event with
                    | Input(principal, parts) ->
                        if List.isEmpty parts then
                            [ 0, "heard", whoOf principal, "(empty input)" ]
                        else
                            parts
                            |> List.mapi (fun index part -> index, "heard", whoOf principal, Format.partsText [ part ])
                    | Reply parts ->
                        if List.isEmpty parts then
                            [ 0, "said", "I", "(empty reply)" ]
                        else
                            parts
                            |> List.mapi (fun index part ->
                                match part with
                                | ReplyPart.Content content -> Some(index, "said", "I", Format.partsText [ content ])
                                | ReplyPart.ToolCall(contract, ToolArgs args) ->
                                    let (ToolName name) = contract.name
                                    Some(index, "called", name, args))
                            |> List.choose id
                    | ToolResolved(cid, o) ->
                        let tool = Map.tryFind cid toolByCid |> Option.defaultValue "tool"

                        match o with
                        | Returned returned ->
                            if List.isEmpty returned.content then
                                [ 0, "noted", tool, "(empty result)" ]
                            else
                                returned.content
                                |> List.mapi (fun index part -> index, "noted", tool, Format.partsText [ part ])
                        | Refused(refusal: ToolRefusal) ->
                            [ 0, "noted", tool, "refused — " + ToolOutcome.refusalText refusal ]
                        | Uncertain uncertainty ->
                            [ 0, "noted", tool, Format.partsText (ToolOutcome.project (Uncertain uncertainty)) ]

                match entries with
                | [] -> None
                | values -> Some(sequence, record.timestamp, values))

        let lc (s: string) = s.ToLowerInvariant()

        let matching =
            events
            |> List.rev
            |> List.choose (fun (sequence, timestamp, entries) ->
                let before = f.beforeSeq |> Option.forall (fun cursor -> sequence < cursor)

                let selected =
                    entries
                    |> List.filter (fun (_, kind, source, body) ->
                        f.id.IsNone
                        && (f.query |> Option.forall (fun query -> lc(body).Contains(lc query)))
                        && (f.since |> Option.forall (fun since -> timestamp >= since))
                        && (f.until |> Option.forall (fun until -> timestamp <= until))
                        && (f.kind |> Option.forall (fun expected -> kind = lc expected))
                        && (f.source |> Option.forall (fun expected -> lc(source).Contains(lc expected))))

                if before && not (List.isEmpty selected) then
                    Some(sequence, timestamp, selected)
                else
                    None)

        let size = pageSize f.limit
        let kept = matching |> List.truncate size
        let hasMore = List.length matching > List.length kept

        let body =
            if List.isEmpty kept then
                if List.isEmpty events then
                    "(no history yet)"
                else
                    "(no matching history)"
            else
                kept
                |> List.collect (fun (sequence, timestamp, entries) ->
                    entries
                    |> List.map (fun (part, kind, source, text) ->
                        sprintf "[seq=%d part=%d ts=%d %s] %s: %s" sequence part timestamp kind source text))
                |> String.concat "\n"

        let cursor =
            if hasMore then
                let sequence, _, _ = List.last kept
                sprintf "\n[nextBeforeSeq: %d]" sequence
            else
                ""

        ToolOutcome.returned [ Text(body + cursor) ]

    let renderArtifacts (artifacts: ProviderArtifact list) (f: RecallFilter) : ToolOutcome =
        let sequenceValue (SemanticSeq sequence) = sequence

        let matching =
            artifacts
            |> List.sortByDescending (fun (artifact: ProviderArtifact) -> sequenceValue artifact.replySeq)
            |> List.filter (fun (artifact: ProviderArtifact) ->
                let sequence = sequenceValue artifact.replySeq

                (f.replySeq |> Option.forall ((=) sequence))
                && (f.beforeSeq |> Option.forall (fun cursor -> sequence < cursor))
                && (f.query
                    |> Option.forall (fun query ->
                        artifact.artifact.ToLowerInvariant().Contains(query.ToLowerInvariant()))))

        let kept = matching |> List.truncate (pageSize f.limit)
        let hasMore = List.length matching > List.length kept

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
            match kept with
            | [] when List.isEmpty artifacts -> "(no provider artifacts yet)"
            | [] -> "(no matching provider artifacts)"
            | values -> values |> List.map render |> String.concat "\n"

        let cursor =
            if hasMore then
                let (SemanticSeq sequence) = (List.last kept).replySeq
                sprintf "\n[nextBeforeSeq: %d]" sequence
            else
                ""

        ToolOutcome.returned [ Text(body + cursor) ]

    let readBlob (blobs: BlobStore) (f: RecallFilter) : Task<ToolOutcome> =
        task {
            match f.hash with
            | None -> return ToolOutcome.refused "blob_hash_required" "scope:blob requires a SHA-256 hash"
            | Some hash when not (Format.isBlobHash hash) ->
                return ToolOutcome.refused "invalid_blob_hash" "hash must be 64 lowercase hexadecimal characters"
            | Some hash ->
                try
                    match! blobs.find hash with
                    | None -> return ToolOutcome.returned [ Text("(blob not found: " + hash + ")") ]
                    | Some(blob, _) when Format.isImageMediaType blob.mediaType ->
                        return ToolOutcome.returned [ Image blob ]
                    | Some(_, bytes) ->
                        let text = Text.Encoding.UTF8.GetString bytes
                        let offset = f.offset |> Option.defaultValue 0 |> min text.Length
                        let requested = f.limit |> Option.defaultValue 8000 |> max 1 |> min 12000
                        let count = min requested (text.Length - offset)
                        let content = text.Substring(offset, count)
                        let next = offset + count

                        let header =
                            if next < text.Length then
                                sprintf "[blob %s offset=%d nextOffset=%d length=%d]\n" hash offset next text.Length
                            else
                                sprintf "[blob %s offset=%d length=%d complete]\n" hash offset text.Length

                        return ToolOutcome.returned [ Text(header + content) ]
                with error ->
                    return ToolOutcome.refused "blob_read_failed" error.Message
        }

    // recall = the inward read of curated memory or an explicitly selected durable scope supplied by the shell.
    let handlers
        (memory: CuratedMemory)
        (clock: Clock)
        (statusReader: (unit -> ToolOutcome) option)
        (recallStored: (RecallFilter -> Task<ToolOutcome>) option)
        (extra: Map<string, ToolRegistry.Entry>)
        : Map<string, ToolRegistry.Entry> =
        let (ToolName name) = recallRef

        let schema =
            { tool = recallRef
              description =
                "Exact bounded recall. No args reads curated memories ordered by id; continue with afterId. scope:history reads semantic events newest-first; continue with beforeSeq. scope:artifacts reads provider-private continuation records. scope:blob reads an exact content hash in bounded pieces using offset, or returns a native image when the stored media type is an image. query/since/until/kind/source filters are exact and combine with AND; limit is clamped to a bounded page."
              schema =
                Some
                    """{"type":"object","properties":{"scope":{"type":"string","enum":["memories","history","artifacts","blob"]},"query":{"type":"string","description":"case-insensitive substring"},"since":{"type":"number","description":"inclusive epoch-ms lower bound"},"until":{"type":"number","description":"inclusive epoch-ms upper bound"},"limit":{"type":"integer","minimum":1,"description":"bounded page size"},"id":{"type":"string","description":"exact memory id"},"afterId":{"type":"string","description":"exclusive memory cursor"},"beforeSeq":{"type":"integer","description":"exclusive history/artifact cursor"},"replySeq":{"type":"integer","description":"exact provider-artifact reply sequence"},"kind":{"type":"string","enum":["heard","said","called","noted"]},"source":{"type":"string"},"hash":{"type":"string","description":"scope:blob SHA-256 hash"},"offset":{"type":"integer","minimum":0,"description":"scope:blob character offset"}}}""" }

        let handler: ToolRegistry.Handler =
            fun (ToolArgs raw) ->
                task {
                    let f = parseRecallFilter raw

                    match f.scope, recallStored with
                    | (None | Some "memories"), _ ->
                        let! all = memory.readAll ()

                        let matching =
                            all
                            |> List.filter (matchesMemory f)
                            |> List.sortBy (fun item -> let (MemoryId id) = item.id in id)
                            |> List.filter (fun item ->
                                let (MemoryId id) = item.id
                                f.afterId |> Option.forall (fun cursor -> String.CompareOrdinal(id, cursor) > 0))

                        let kept = matching |> List.truncate (pageSize f.limit)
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
                    | Some _, Some read -> return! read f
                    | Some scope, None ->
                        return ToolOutcome.returned [ Text(sprintf "(%s is unavailable in this context)" scope) ]
                }
        // recall layered on top of external tools so none can shadow it; then find_tool and status — all
        // un-gateable inward built-ins. A context without live status sources says so through the same stable tool.
        let withRecall =
            Map.add name (ToolRegistry.immediate "builtin/recall:v1" schema handler) extra
        // find_tool: an exact-match search over external tools. It is a search aid, not a permission gate.
        let findSchema =
            { tool = findToolRef
              description =
                "Find an external tool by keyword when many are mounted (e.g. MCP servers): args {\"query\": \"...\"} (or a bare keyword). Returns matching tool names and descriptions; exact substring, no ranking."
              schema =
                Some
                    """{"type":"object","properties":{"query":{"type":"string","description":"keyword to match against mounted tool names and descriptions"}},"required":["query"]}""" }

        let findHandler: ToolRegistry.Handler =
            fun (ToolArgs raw) ->
                let q = (Format.jsonFieldOrBare "query" raw).ToLowerInvariant()

                let body =
                    if q = "" then
                        "(give a keyword to search for a tool)"
                    else
                        let hits =
                            extra
                            |> Map.toList
                            |> List.filter (fun (n, entry) ->
                                n.ToLowerInvariant().Contains q
                                || entry.definition.description.ToLowerInvariant().Contains q)
                            |> List.map (fun (n, entry) -> n + " — " + entry.definition.description)

                        if List.isEmpty hits then
                            "(no tool matches \"" + q + "\")"
                        else
                            String.concat "\n" hits

                Task.FromResult(ToolOutcome.returned [ Text body ])

        let (ToolName fname) = findToolRef

        let withFind =
            Map.add fname (ToolRegistry.immediate "builtin/find-tool:v1" findSchema findHandler) withRecall

        let statusSchema =
            { tool = statusRef
              description =
                "Read the current runtime situation: identity, time, cadence, in-flight commands, armed wakes, the watermark, and substrate health. Runtime condition only — detailed system queries go through run. No args."
              schema = Some """{"type":"object","properties":{}}""" }

        let statusHandler: ToolRegistry.Handler =
            fun _ ->
                statusReader
                |> Option.map (fun reader -> reader ())
                |> Option.defaultValue (ToolOutcome.returned [ Text "(live status is unavailable in this context)" ])
                |> Task.FromResult

        let (ToolName statusName) = statusRef

        let inward =
            Map.add statusName (ToolRegistry.immediate "builtin/status:v1" statusSchema statusHandler) withFind

        // Memory/profile and scheduled wake tools, layered on top (un-gateable — an external tool of the same name can't shadow them).
        // All are immediate semantic intents; their receipts are projected only after the terminal event commits.
        (inward, memoryAndWakeTools memory clock)
        ||> Map.fold (fun accumulated name (definition, handler) ->
            Map.add name (ToolRegistry.immediate ("builtin/" + name + ":v1") definition handler) accumulated)

    // A tool runtime carrying the inward built-ins (recall + find_tool + status) plus any extra external handlers.
    let registry
        (memory: CuratedMemory)
        (clock: Clock)
        (statusReader: (unit -> ToolOutcome) option)
        (recallStored: (RecallFilter -> Task<ToolOutcome>) option)
        (extra: Map<string, ToolRegistry.Entry>)
        : ToolRuntime =
        ToolRegistry.create (handlers memory clock statusReader recallStored extra)
