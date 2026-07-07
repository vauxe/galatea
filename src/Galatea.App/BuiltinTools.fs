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
    // text fallback still carries a copyable [image <hash> <mediaType>] handle.
    let renderMemoryParts (items: MemoryItem list) : Part list =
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
    // epoch-ms range; kind/source = history-only (heard|said|called|noted|marked|model_error, and who); limit = the most-recent N. Provided
    // filters AND together; absent → no constraint. A malformed/non-object arg yields the no-op filter (reads all).
    type RecallFilter =
        { query: string option
          id: string option
          since: int64 option
          until: int64 option
          scope: string option
          kind: string option
          source: string option
          limit: int option }

    let private parseRecallFilter (raw: string) : RecallFilter =
        let empty =
            { query = None
              id = None
              since = None
              until = None
              scope = None
              kind = None
              source = None
              limit = None }

        if System.String.IsNullOrWhiteSpace raw then
            empty
        else
            try
                use doc = System.Text.Json.JsonDocument.Parse raw
                let root = doc.RootElement

                if root.ValueKind <> System.Text.Json.JsonValueKind.Object then
                    empty
                else
                    let str (name: string) =
                        match root.TryGetProperty name with
                        | true, v when v.ValueKind = System.Text.Json.JsonValueKind.String ->
                            match v.GetString() with
                            | "" -> None
                            | s -> Some s
                        | _ -> None

                    let num (name: string) =
                        match root.TryGetProperty name with
                        | true, v when v.ValueKind = System.Text.Json.JsonValueKind.Number ->
                            match v.TryGetInt64() with
                            | true, n -> Some n
                            | _ -> None
                        | _ -> None
                    // clamp limit into int range so a huge value reads as "all", never wraps negative (→ silently empty)
                    let limit =
                        num "limit"
                        |> Option.map (fun n -> int (min (max 0L n) (int64 System.Int32.MaxValue)))

                    { query = str "query"
                      id = str "id"
                      since = num "since"
                      until = num "until"
                      scope = str "scope"
                      kind = str "kind"
                      source = str "source"
                      limit = limit }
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
            | Some i -> (let (MemoryId id) = it.id in id = i)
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

    // the most-recent `limit` items, preserving oldest-first order; no limit → all.
    let takeRecent (limit: int option) (xs: 'a list) : 'a list =
        match limit with
        | Some n -> xs |> List.skip (max 0 (List.length xs - max 0 n))
        | None -> xs

    let private numField (name: string) (raw: string) : float option =
        if System.String.IsNullOrWhiteSpace raw then
            None
        else
            try
                use d = System.Text.Json.JsonDocument.Parse raw

                match d.RootElement.TryGetProperty name with
                | true, v when v.ValueKind = System.Text.Json.JsonValueKind.Number ->
                    (match v.TryGetDouble() with
                     | true, n -> Some n
                     | _ -> None)
                | _ -> None
            with _ ->
                None

    // Memory/profile and scheduled wake handlers are un-gateable tools (not core commands): upsert memory,
    // retire one, arm the next scheduled wake. Memory and the wake-arm are the shell's; these are the handlers the
    // model reaches them through. (Multimodal memory authoring — attaching an input image — rides through `remember`'s
    // optional "images" field: handles the model was shown rebuild into BlobRefs via Format.imagesField.)
    let memoryAndWakeTools
        (memory: Memory)
        (clock: Clock)
        (armWake: Instant -> unit)
        : Map<string, ToolDefinition * ToolRegistry.Handler> =
        let mk name desc (h: ToolRegistry.Handler) =
            name,
            ({ tool = ToolName name
               description = desc
               schema = None },
             h)

        let memoryReturned message edit =
            task {
                try
                    do! memory.remember edit
                    return Returned [ Text message ]
                with ex ->
                    return Refused("memory edit failed: " + ex.Message)
            }

        Map.ofList
            [ mk
                  "remember"
                  "Append or update a memory item kept across runs: {\"content\": \"...\"}. Optional: {\"id\": \"<an id shown in recall>\"} updates that item in place; {\"pin\": true} furnishes the item into every model call's frame (false unpins; omitted keeps its pin); {\"images\": [\"<paste an [image ...] handle from context>\"]} keeps an input image with it. The reserved id \"profile\" is the pinned standing self-entry."
                  (fun (Args raw) ->
                      task {
                          match FileMemory.parseEditOf "remember" raw with
                          | None -> return Returned [ Text "(remember needs content)" ]
                          | Some(Error reason) ->
                              return Returned [ Text("(remember needs a valid id: " + reason + ")") ]
                          | Some(Ok e) -> return! memoryReturned "remembered." e
                      })
              mk
                  "retire"
                  "Retire a memory by its id — it stops appearing in recall (and leaves the frame if pinned); the ledger keeps the edit history underneath: {\"id\": \"<the bracketed id shown in recall>\"}."
                  (fun (Args raw) ->
                      task {
                          match FileMemory.parseEditOf "retire" raw with
                          | None -> return Returned [ Text "(retire needs an id)" ]
                          | Some(Error reason) -> return Returned [ Text("(retire needs a valid id: " + reason + ")") ]
                          | Some(Ok e) -> return! memoryReturned "retired." e
                      })
              mk
                  "wake"
                  "Schedule the next wake: rest now and receive a wake input later: {\"seconds\": <number from now>}."
                  (fun (Args raw) ->
                      task {
                          match numField "seconds" raw with
                          | Some s when System.Double.IsFinite s && s >= 0.0 && s * 1000.0 < 9.0e18 ->
                              let (Instant now) = clock.now ()
                              let at = now + int64 (s * 1000.0)

                              if at >= now then
                                  armWake (Instant at)
                                  return Returned [ Text(sprintf "armed — wake in about %g seconds." s) ]
                              else
                                  return Returned [ Text "(could not arm: time out of range)" ]
                          | _ -> return Returned [ Text "(wake needs a non-negative number of seconds)" ]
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

    // recall scope:history — fold the ledger into a transcript, filtered (query/since/until/kind/source AND, limit =
    // most-recent N, oldest-first). Channels: `heard` (who = sender), `said` (I), `called` (a tool call the model made — who =
    // the tool, text = its args; so a memory edit's CONTENT is reachable here), `noted` (a tool result — who = the
    // tool name the ToolCall carries), `model_error` (a model-call failure, who = "-"; a tool's no-answer is a ToolResolved Refused,
    // not this). `id` selects a memory, so it has no match here -> honestly empty. Pure; Program supplies the ledger.
    let renderHistory (events: (int64 * Event) list) (f: RecallFilter) : ToolOutcome =
        let whoOf (Sender s) = s
        // attribute a tool result by the ToolCall that issued its ToolCallId (the ToolCall always precedes its ToolResolved in the ledger).
        let toolByCid =
            events
            |> List.collect (fun (_, ev) ->
                match ev with
                | Reply(bs, _) ->
                    bs
                    |> List.choose (function
                        | ToolCall(c, ToolName t, _) -> Some(c, t)
                        | _ -> None)
                | _ -> [])
            |> Map.ofList

        let entries =
            events
            |> List.collect (fun (ts, ev) ->
                match ev with
                | Input(s, parts) -> [ ts, "heard", whoOf s, Format.partsText parts ]
                | Reply(parts, _) ->
                    let text =
                        parts
                        |> List.choose (function
                            | Text t -> Some t
                            | _ -> None)
                        |> String.concat ""

                    let said = if text = "" then [] else [ ts, "said", "I", text ]
                    // every tool call the model made, with its args — so a memory edit's CONTENT (remember content,
                    // retire id) is reachable here: the verbatim past behind the current memory set.
                    let called =
                        parts
                        |> List.choose (function
                            | ToolCall(_, ToolName t, Args a) -> Some(ts, "called", t, a)
                            | _ -> None)

                    said @ called
                | ToolResolved(cid, o) ->
                    let tool = Map.tryFind cid toolByCid |> Option.defaultValue "tool"

                    [ ts,
                      "noted",
                      tool,
                      (match o with
                       | Returned ps -> Format.partsText ps
                       | Refused why -> "refused — " + why) ]
                | Mark note -> [ ts, "marked", "substrate", note ]
                | ModelError d -> [ ts, "model_error", "-", "no answer — " + d ])

        let lc (s: string) = s.ToLowerInvariant()

        let kept =
            entries
            |> List.filter (fun (ts, kind, who, text) ->
                (match f.id with
                 | Some _ -> false
                 | None -> true) // a memory id never matches a transcript event
                && (match f.query with
                    | Some q -> lc(text).Contains(lc q)
                    | None -> true)
                && (match f.since with
                    | Some s -> ts >= s
                    | None -> true)
                && (match f.until with
                    | Some u -> ts <= u
                    | None -> true)
                && (match f.kind with
                    | Some k -> kind = lc k
                    | None -> true)
                && (match f.source with
                    | Some src -> lc(who).Contains(lc src)
                    | None -> true))
            |> takeRecent f.limit

        let body =
            if List.isEmpty kept then
                (if List.isEmpty entries then
                     "(no history yet)"
                 else
                     "(no matching history)")
            else
                kept
                |> List.map (fun (ts, kind, who, text) -> sprintf "[%d %s] %s: %s" ts kind who text)
                |> String.concat "\n"

        Returned [ Text body ]

    // recall = the inward read of curated memory or the durable ledger transcript. scope:memories (default) reads curated memories
    // through the Memory port; scope:history reads the ledger transcript via the shell-supplied `recallHistory` reader
    // (it holds the store). Layered un-gateable on top of external tools as always-available inward built-ins.
    let handlers
        (memory: Memory)
        (clock: Clock)
        (armWake: Instant -> unit)
        (statusReader: (unit -> ToolOutcome) option)
        (recallHistory: (RecallFilter -> ToolOutcome) option)
        (extra: Map<string, ToolDefinition * ToolRegistry.Handler>)
        : Map<string, ToolDefinition * ToolRegistry.Handler> =
        let (ToolName name) = recallRef

        let schema =
            { tool = recallRef
              description =
                "Read this instance's memory or ledger transcript. No args -> curated memories. Optional exact filters as a JSON object (all combined with AND): {\"query\": keyword (case-insensitive substring), \"since\"/\"until\": epoch-ms range, \"limit\": the most-recent N, \"id\": a memory id (selects one memory)}. {\"scope\": \"history\"} reads the full transcript instead: heard messages / replies / tool calls (with their content) / tool results / model errors. With history scope, {\"kind\": \"heard\"|\"said\"|\"called\"|\"noted\"|\"marked\"|\"model_error\", \"source\": source} also filter (an `id` matches no transcript event). Never a relevance guess; exactly what the filter selects: the most-recent N selected, listed oldest-first."
              schema =
                Some
                    """{"type":"object","properties":{"query":{"type":"string","description":"case-insensitive substring"},"since":{"type":"number","description":"epoch-ms lower bound"},"until":{"type":"number","description":"epoch-ms upper bound"},"limit":{"type":"integer","description":"most-recent N"},"id":{"type":"string","description":"a memory id, selects one"},"scope":{"type":"string","description":"set to history to read the transcript instead of memories"},"kind":{"type":"string","description":"with scope=history: heard, said, called, noted, marked, or model_error"},"source":{"type":"string","description":"with scope=history: source name"}}}""" }

        let handler: ToolRegistry.Handler =
            fun (Args raw) ->
                task {
                    let f = parseRecallFilter raw
                    // only the exact token "history" selects the transcript; any other scope (or none) reads memories —
                    // honest either way, never a ModelError.
                    match f.scope, recallHistory with
                    | Some "history", Some hist -> return hist f // the ledger transcript (the shell holds the store)
                    | Some "history", None -> return Returned [ Text "(history is unavailable in this context)" ]
                    | _ ->
                        let! all = memory.readAll ()
                        let kept = all |> List.filter (matchesMemory f) |> takeRecent f.limit
                        // honest emptiness: distinguish "no matching memory" (a filter found nothing) from the
                        // Empty-memory case ("(memory is empty)") renderMemoryParts already states.
                        if List.isEmpty kept && not (List.isEmpty all) then
                            return Returned [ Text "(no matching memory)" ]
                        else
                            return Returned(renderMemoryParts kept)
                }
        // recall layered on top of external tools so none can shadow it; then find_tool; then status — all
        // un-gateable inward built-ins (status only when the shell wired a reader: it needs the live loop state /
        // sessions / clock / substrate the App holds).
        let withRecall = Map.add name (schema, handler) extra
        // find_tool: an exact-match search over deferred external tools, so the long tail of mounted MCP schemas
        // needn't sit in every frame. Resident catalog tools and inward built-ins are already visible.
        let findSchema =
            { tool = findToolRef
              description =
                "Find a deferred external tool by keyword when many are mounted (e.g. MCP servers): args {\"query\": \"...\"} (or a bare keyword). Returns matching tool names and descriptions; exact substring, no ranking. Tools already shown in the current catalog do not need find_tool."
              schema =
                Some
                    """{"type":"object","properties":{"query":{"type":"string","description":"keyword to match against mounted tool names and descriptions"}},"required":["query"]}""" }

        let findHandler: ToolRegistry.Handler =
            fun (Args raw) ->
                let q = (Format.jsonFieldOrBare "query" raw).ToLowerInvariant()

                let body =
                    if q = "" then
                        "(give a keyword to search for a tool)"
                    else
                        let hits =
                            extra
                            |> Map.toList
                            |> List.filter (fun (n, (s, _)) ->
                                n.ToLowerInvariant().Contains q || s.description.ToLowerInvariant().Contains q)
                            |> List.map (fun (n, (s, _)) -> n + " — " + s.description)

                        if List.isEmpty hits then
                            "(no tool matches \"" + q + "\")"
                        else
                            String.concat "\n" hits

                Task.FromResult(Returned [ Text body ])

        let (ToolName fname) = findToolRef
        let withFind = Map.add fname (findSchema, findHandler) withRecall

        let inward =
            match statusReader with
            | None -> withFind
            | Some reader ->
                let statusSchema =
                    { tool = statusRef
                      description =
                        "Read the current runtime situation: identity, time, cadence, in-flight commands, open sessions, armed wakes, the watermark, and substrate health. Runtime condition only — detailed system queries go through run. No args."
                      schema = Some """{"type":"object","properties":{}}""" }

                let statusHandler: ToolRegistry.Handler = fun _ -> Task.FromResult(reader ())
                let (ToolName sname) = statusRef
                Map.add sname (statusSchema, statusHandler) withFind
        // Memory/profile and scheduled wake tools, layered on top (un-gateable — an external tool of the same name can't shadow them)
        (inward, memoryAndWakeTools memory clock armWake)
        ||> Map.fold (fun acc k v -> Map.add k v acc)

    // A Tools registry carrying the inward built-ins (recall + find_tool + status) plus any extra external handlers.
    let registry
        (memory: Memory)
        (clock: Clock)
        (armWake: Instant -> unit)
        (statusReader: (unit -> ToolOutcome) option)
        (recallHistory: (RecallFilter -> ToolOutcome) option)
        (extra: Map<string, ToolDefinition * ToolRegistry.Handler>)
        : Tools =
        ToolRegistry.create (handlers memory clock armWake statusReader recallHistory extra)
