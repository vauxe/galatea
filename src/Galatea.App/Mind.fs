namespace Galatea.App

open System
open System.Net.Http
open System.Text
open System.Text.Json
open System.Threading.Tasks
open Galatea.Core
open Galatea.Runtime // Json (FSharp.SystemTextJson) for the provider request bodies

// Cognition behind the Mind port. Provider-neutral raw HTTP (any compatible base_url, incl. gateways) speaking one of
// three native dialects: OpenAI Chat Completions, the OpenAI Responses API, and Anthropic Messages. The boundary is the
// model's NATIVE interface — native multi-turn messages/items + native tool-calling — not a re-invented text wire.
// assemble furnishes a structured Prompt (system + recent Turns + catalog); each adapter renders it to that provider's
// native request and maps the native response back into a Reply (text + tool calls + reasoning). The shell
// mints a CallId per call and folds the Reply as a Replied event; a Call block and its Result share that CallId, so the
// record renders 1:1 to native tool_use / tool_result. Body-capabilities (remember / revise / retire / wake) are plain
// tools in the catalog now (BuiltinTools.selfTools) — the adapter no longer special-cases them.
//
// Robustness is to the OFFICIAL contracts, not the lenient gateway: verbatim reasoning REPLAY (Anthropic extended
// thinking — the signed thinking block leads a continued tool-use turn; OpenAI Responses — the encrypted_content
// reasoning item leads it, owner-enabled) with drop-on-model/credential change (replayReasoning), and defensive repair
// of an orphaned tool-use/result pair the bounded window can leave
// (repairPairs). The only remaining cross-version concern is the OLD-kernel ledger migration reader (Serialization.fs),
// deferred because no in-production store crosses that boundary yet. ARCHITECTURE § The dialect each adapter speaks.
module MindAdapter =

    // A static singleton (no per-call socket churn) over a SocketsHttpHandler with a bounded PooledConnectionLifetime,
    // so pooled connections recycle and DNS RE-RESOLVES periodically — a process-lifetime HttpClient otherwise pins its
    // connections and never picks up a provider/gateway IP change, exactly the long-uptime failure a continuous-life
    // being would hit. Two PROGRESS-based bounds (never a wall-clock cap on cognition): ConnectTimeout fails an unroutable
    // host fast (not the OS default of minutes); Timeout bounds time-to-response-HEADERS (ResponseHeadersRead — headers
    // arrive BEFORE generation, so this is fast in health and bounds a black-hole that accepts TCP but never answers). The
    // STREAM after headers is bounded by streamIdle, not by this — an active stream is never cut (no ceiling on cognition).
    let private http =
        new HttpClient(
            new SocketsHttpHandler(PooledConnectionLifetime = TimeSpan.FromMinutes 2.0, ConnectTimeout = TimeSpan.FromSeconds 10.0),
            Timeout = TimeSpan.FromSeconds 30.0)
    // No body-imposed output ceiling: the cap is owner-provisioned (ProviderConfig.maxTokens). The body knows no model's
    // limit (some endpoints are self-deployed behind the same wire), so it never guesses one — see openAiBody / anthropicBody.

    // a CallId rendered as the wire's tool-call id string — paired across tool_use ↔ tool_result WITHIN one request, so
    // the provider's own ids never enter the neutral record (the shell's CallId is the only correlation key).
    let wireId (CallId i) = "call_" + string i

    // ---- JSON readers (tolerant) ----
    let private tryProp (el: JsonElement) (name: string) : JsonElement option =
        if el.ValueKind <> JsonValueKind.Object then None
        else match el.TryGetProperty name with true, v -> Some v | _ -> None
    let private strProp (el: JsonElement) (name: string) (dflt: string) =
        match tryProp el name with Some v when v.ValueKind = JsonValueKind.String -> v.GetString() | _ -> dflt
    let private intProp (el: JsonElement) (name: string) : int =
        // a usage count that overflows int32 must not silently read 0 — fall through to int64 and clamp (display-only).
        match tryProp el name with
        | Some v when v.ValueKind = JsonValueKind.Number ->
            match v.TryGetInt32() with
            | true, n -> n
            | _ -> (match v.TryGetInt64() with true, m -> int (min m (int64 System.Int32.MaxValue)) | _ -> 0)
        | _ -> 0
    let private arrProp (el: JsonElement) (name: string) =
        match tryProp el name with Some v when v.ValueKind = JsonValueKind.Array -> v.EnumerateArray() |> List.ofSeq | _ -> []

    // ---- recent Turns → native messages ----

    // Two turns share a wire role-CLASS when they render to the same message role, IGNORING the User sender (the wire has
    // no sender field — it is folded into the text by prefixSenders). So consecutive perceptions from different people /
    // peers / the clock still merge into one user message, as both providers want (cc merges all user content; Anthropic
    // wants strict-ish alternation). Tool and Assistant runs likewise group (a parallel set of tool results in one turn).
    let private sameClass (a: Role) (b: Role) =
        match a, b with
        | User _, User _ -> true
        | Assistant, Assistant -> true
        | Tool, Tool -> true
        | _ -> false

    // Merge consecutive same-class turns into one message. Reasoning is kept from the first turn that carries it — safe
    // because consecutive ASSISTANT turns never arise (the loop drains a turn's tool results before perceiving, so a Tool
    // turn always separates two assistant turns), so a merged assistant message never carries one sub-turn's calls under
    // another's reasoning. If that loop invariant ever changes, the reasoning-replay pairing here must be revisited.
    let private mergeTurns (recent: Turn list) : Turn list =
        ([], recent)
        ||> List.fold (fun acc t ->
            match acc with
            | prev :: rest when sameClass prev.role t.role ->
                { prev with
                    content = prev.content @ t.content
                    reasoning = (match prev.reasoning with Some _ as r -> r | None -> t.reasoning) } :: rest
            | _ -> t :: acc)
        |> List.rev

    // Repair tool-call pairing for the wire (cc's ensureToolResultPairing / codex's normalize_history — run every
    // request): the count-bounded / char-trimmed window can split a Call from its Result. Following both
    // references:
    //   - an orphaned Result (an answer whose Call is gone) is DROPPED — a dangling result with no visible call only
    //     confuses the model; the ledger keeps it and recall reaches the verbatim.
    //   - an orphaned Call (a tool_use whose Result is gone) keeps the call and gets a synthetic error result, so the
    //     pair is complete and the model sees its action was interrupted (unreachable here — a Result always follows its
    //     Call — kept correct).
    //   - an empty assistant reply is dropped (Anthropic rejects content:[]).
    let private repairPairs (recent: Turn list) : Turn list =
        let allBlocks = recent |> List.collect (fun t -> t.content)
        let callIds = allBlocks |> List.choose (function Call (c, _, _) -> Some c | _ -> None) |> Set.ofList
        let resultIds = allBlocks |> List.choose (function Result (c, _, _) -> Some c | _ -> None) |> Set.ofList
        recent
        |> List.collect (fun t ->
            match t.role with
            | Assistant ->
                if List.isEmpty t.content then []
                else
                    let synth =
                        t.content
                        |> List.choose (function
                            | Call (c, tr, _) when not (Set.contains c resultIds) ->
                                Some { role = Tool; content = [ Result(c, tr, Refused "no result — the tool call's result is outside the current view") ]; reasoning = None }
                            | _ -> None)
                    t :: synth
            | Tool ->
                let paired = t.content |> List.filter (function Result (c, _, _) -> Set.contains c callIds | _ -> true)
                if List.isEmpty paired then [] else [ { t with content = paired } ]
            | User _ -> [ t ])

    // a self-describing handle for a perceived image: the model can copy it into a `remember {"images":[...]}` call to
    // keep the image (the handler rebuilds the BlobRef from it). The full hash is needed to fetch the bytes later.
    let private imageMarker (b: BlobRef) = sprintf "[image %s %s]" b.hash b.mediaType

    // The mainstream APIs have no "who" field on a user message, so fold the sender into the text the model reads
    // (a chat-style "<sender>: …" prefix) — preserving attribution across people / peers / the clock that the Role.User
    // carries. View-only (the ledger keeps Perceived verbatim, no prefix). The first text block of a User turn is prefixed.
    let private prefixSenders (recent: Turn list) : Turn list =
        recent
        |> List.map (fun t ->
            match t.role with
            | User (Sender who) when who <> "" ->
                match t.content with
                | Text first :: rest -> { t with content = Text(who + ": " + first) :: rest }
                | content -> { t with content = Text(who + ": ") :: content } // image-first / empty → a bare label
            | _ -> t)

    // repairPairs can drop the whole bounded window to empty (a lone orphaned tool-result, or an empty assistant reply),
    // and the providers reject an empty messages array — so guarantee at least one message. A non-empty window may
    // legitimately BEGIN on an assistant/tool turn: current Anthropic (Opus 4.8 / Sonnet 4.6 / Haiku 4.5) and OpenAI
    // models all accept an assistant-first request, and the docs allow it ("you can include multiple user and assistant
    // messages"), so no leading-user anchor is needed. The real hard constraints are (a) a non-empty array, (b) a
    // user-role FINAL message on the 4.6+ family that dropped assistant prefill — the single-writer loop guarantees it,
    // thinking only when the newest turn is a perception or tool-result, never a bare reply (a no-tool reply is a rest, so
    // an assistant turn is never sent as the tail) — and (c) tool-call pairing (repairPairs). View-only; ledger untouched.
    let private ensureNonEmpty (recent: Turn list) : Turn list =
        match recent with
        | [] -> [ { role = User(Sender ""); content = [ Text "(continuing)" ]; reasoning = None } ]
        | _ -> recent

    // The view-shaping pipeline shared by both adapters: repair orphaned tool pairs, guarantee a non-empty payload, fold
    // senders into the text, then coalesce same-class runs into one message each. Pure; the ledger is untouched.
    let private prepare (recent: Turn list) : Turn list =
        recent |> repairPairs |> ensureNonEmpty |> prefixSenders |> mergeTurns

    let private textBlock (x: string) : obj = box {| ``type`` = "text"; text = x |}             // OpenAI Chat / Anthropic text part
    let private inputTextBlock (x: string) : obj = box {| ``type`` = "input_text"; text = x |}  // OpenAI Responses text part
    // a missing blob never breaks the wire and is never fabricated — an honest text marker in place of the image
    let private imageUnavailable: obj = textBlock "[image unavailable]"
    let openAiImg (blobs: Blobs) (b: BlobRef) : Task<obj> =
        task {
            match! blobs.get b.hash with
            | Some bytes -> return box {| ``type`` = "image_url"; image_url = {| url = sprintf "data:%s;base64,%s" b.mediaType (Convert.ToBase64String bytes) |} |}
            | None -> return imageUnavailable
        }
    let anthropicImg (blobs: Blobs) (b: BlobRef) : Task<obj> =
        task {
            match! blobs.get b.hash with
            | Some bytes -> return box {| ``type`` = "image"; source = {| ``type`` = "base64"; media_type = b.mediaType; data = Convert.ToBase64String bytes |} |}
            | None -> return imageUnavailable
        }
    // OpenAI Responses image part: a flat input_image carrying the data URL directly (no nested image_url object like Chat).
    let responsesImg (blobs: Blobs) (b: BlobRef) : Task<obj> =
        task {
            match! blobs.get b.hash with
            | Some bytes -> return box {| ``type`` = "input_image"; image_url = sprintf "data:%s;base64,%s" b.mediaType (Convert.ToBase64String bytes) |}
            | None -> return inputTextBlock "[image unavailable]"
        }

    // One block of a User/perception turn → native content parts. The providers differ only in the text-part constructor
    // (Chat/Anthropic {type:"text"} vs the Responses API {type:"input_text"}) and the native image builder: Text → a text
    // part; Image → a copyable handle marker (so the model can `remember` it) + the native image block; Call/Result are
    // handled by the role builders, not here.
    let private blockPart (textPart: string -> obj) (img: BlobRef -> Task<obj>) (b: Block) : Task<obj[]> =
        task {
            match b with
            | Text x -> return [| textPart x |]
            | Image im -> let! native = img im in return [| textPart (imageMarker im); native |]
            | _ -> return [||]
        }

    // text + image content of a turn (Call/Result handled separately by the role builders)
    let private textOf (blocks: Block list) = blocks |> List.choose (function Text t -> Some t | _ -> None) |> String.concat ""
    let private callsOf (blocks: Block list) = blocks |> List.choose (function Call (id, ToolRef t, Args a) -> Some(id, t, a) | _ -> None)
    let private resultsOf (blocks: Block list) = blocks |> List.choose (function Result (id, ToolRef t, o) -> Some(id, t, o) | _ -> None)
    // For the OpenAI tool message (whose `content` is a STRING): render the outcome to text, keeping a hashed
    // "[image <hash> <mediaType>]" handle for any image — OpenAI's tool content can't carry the image natively, but the
    // hash lets the model still `remember` / recall it.
    let private outcomeWireText (o: Outcome) : string =
        match o with
        | Refused why -> "refused — " + why
        | Returned ps -> ps |> List.map (function Text t -> t | Image b -> imageMarker b | b -> Format.partsText [ b ]) |> String.concat ""

    // For the Anthropic tool_result (whose `content` may be a block ARRAY): when the outcome carries images, render the
    // copyable handle plus a NATIVE image block per image (the bytes reach the model); a text-only / refused outcome stays a
    // plain string (simplest, always valid).
    let private anthropicToolResultContent (blobs: Blobs) (o: Outcome) : Task<obj> =
        task {
            match o with
            | Refused why -> return box ("refused — " + why)
            | Returned ps when ps |> List.exists (function Image _ -> true | _ -> false) ->
                let! chunks =
                    ps
                    |> List.map (fun b ->
                        task {
                            match b with
                            | Text x -> return [| box {| ``type`` = "text"; text = x |} |]
                            | Image im ->
                                let! native = anthropicImg blobs im
                                return [| box {| ``type`` = "text"; text = imageMarker im |}; native |]
                            | _ -> return [| box {| ``type`` = "text"; text = Format.partsText [ b ] |} |]
                        })
                    |> List.toArray |> Task.WhenAll
                return box (Array.concat chunks)
            | Returned ps -> return box (Format.partsText ps)
        }
    let private argsObj (a: string) : obj = try (use d = JsonDocument.Parse(if String.IsNullOrWhiteSpace a then "{}" else a) in box (d.RootElement.Clone())) with _ -> box {| |}

    // OpenAI Chat Completions messages from the recent Turns. Assistant text is a plain string; user content is an array
    // of blocks (media rides there); tool calls are assistant tool_calls (arguments = the opaque JSON STRING); a tool
    // result is a role:"tool" message paired by tool_call_id.
    let openAiMessages (blobs: Blobs) (recent: Turn list) : Task<obj list> =
        task {
            let out = System.Collections.Generic.List<obj>()
            for t in prepare recent do
                match t.role with
                | Assistant ->
                    let calls = callsOf t.content
                    let tc =
                        calls |> List.map (fun (id, name, a) -> box {| id = wireId id; ``type`` = "function"; ``function`` = {| name = name; arguments = a |} |})
                    if List.isEmpty tc then out.Add(box {| role = "assistant"; content = textOf t.content |})
                    else out.Add(box {| role = "assistant"; content = textOf t.content; tool_calls = List.toArray tc |})
                | Tool ->
                    for (id, _, o) in resultsOf t.content do
                        out.Add(box {| role = "tool"; tool_call_id = wireId id; content = outcomeWireText o |})
                | User _ ->
                    let! parts = t.content |> List.map (blockPart textBlock (openAiImg blobs)) |> List.toArray |> Task.WhenAll
                    out.Add(box {| role = "user"; content = Array.concat parts |})
            return List.ofSeq out
        }

    // Anthropic Messages from the recent Turns. Content is always an array of blocks; a tool result is a tool_result
    // block in a USER message (paired by tool_use_id), and (strict ordering) must lead its content.
    // Replay the assistant's verbatim model-bound reasoning block(s) on a tool-use turn — BOTH providers require them when
    // continuing a reasoning turn that called a tool (Anthropic: the signed thinking block; OpenAI Responses: the
    // reasoning item carrying encrypted_content, which a store:false continuation needs), and BOTH bind it to the issuing
    // model/credential, so it is replayed ONLY to the same model. Stored as {model, blocks:[...]} so a turn knows its
    // origin model; a different provider's raw reasoning won't parse → also dropped (the safe default). Gated on a tool
    // turn: only the continuation requires the reasoning block; a plain answer (the end of a cycle) does not.
    let private replayReasoning (model: string) (t: Turn) : obj[] =
        let hasTools = t.content |> List.exists (function Call _ -> true | _ -> false)
        if not hasTools then [||]
        else
            match t.reasoning with
            | Some env ->
                try
                    use doc = JsonDocument.Parse env
                    let root = doc.RootElement
                    if strProp root "model" "" = model then
                        match root.TryGetProperty "blocks" with
                        | true, b when b.ValueKind = JsonValueKind.Array -> [| for e in b.EnumerateArray() -> box (e.Clone()) |]
                        | _ -> [||]
                    else [||] // a different model / provider / credential produced it → drop (the signature / encrypted state would 400)
                with _ -> [||]
            | None -> [||]

    let anthropicMessages (blobs: Blobs) (model: string) (recent: Turn list) : Task<obj list> =
        task {
            let blockOf = blockPart textBlock (anthropicImg blobs)
            // Build (wireRole, isToolResult, content) per turn. BOTH a Tool turn (tool_result blocks) and a User turn render
            // to wire role "user"; the assistant turn (with its thinking blocks leading, per Anthropic's ordering) is
            // "assistant". The isToolResult tag lets the coalescer hoist tool_result blocks to the FRONT of a merged user
            // message (cc's hoistToolResults) — Anthropic requires tool_result to lead, whatever order the turns arrived.
            let entries = System.Collections.Generic.List<string * bool * obj[]>()
            for t in prepare recent do
                match t.role with
                | Assistant ->
                    let! textParts = t.content |> List.choose (function Text _ as b -> Some b | _ -> None) |> List.map blockOf |> List.toArray |> Task.WhenAll
                    let tus = callsOf t.content |> List.map (fun (id, name, a) -> box {| ``type`` = "tool_use"; id = wireId id; name = name; input = argsObj a |})
                    entries.Add("assistant", false, Array.concat [ replayReasoning model t; Array.concat textParts; List.toArray tus ])
                | Tool ->
                    let trs = System.Collections.Generic.List<obj>()
                    for (id, _, o) in resultsOf t.content do
                        let! content = anthropicToolResultContent blobs o // native image blocks when the result carries an image
                        trs.Add(box {| ``type`` = "tool_result"; tool_use_id = wireId id; content = content |})
                    entries.Add("user", true, trs.ToArray())
                | User _ ->
                    let! parts = t.content |> List.map blockOf |> List.toArray |> Task.WhenAll
                    entries.Add("user", false, Array.concat parts)
            // Group consecutive same-wire-role entries into ONE message (Anthropic rejects consecutive same-role; cc
            // likewise merges all user content). Within a merged USER message, tool_result blocks lead the text/image
            // blocks — the order Anthropic requires after a tool_use, regardless of the turns' arrival order. (Hoisting
            // can't strand a tool_result from its tool_use: the loop's drain-before-perceive discipline keeps a turn's
            // calls and their results in one cascade, so all results in a merged user run share the one preceding
            // assistant message.)
            let groups =
                ([], List.ofSeq entries)
                ||> List.fold (fun acc (role, isTr, content) ->
                    match acc with
                    | (pr, items) :: rest when pr = role -> (pr, (isTr, content) :: items) :: rest
                    | _ -> (role, [ (isTr, content) ]) :: acc)
                |> List.rev
                |> List.map (fun (role, items) -> role, List.rev items)
            return
                groups
                |> List.map (fun (role, items) ->
                    let content =
                        if role = "assistant" then items |> List.collect (fun (_, c) -> List.ofArray c) |> List.toArray
                        else
                            let toolBlocks = items |> List.filter fst |> List.collect (fun (_, c) -> List.ofArray c)
                            let otherBlocks = items |> List.filter (fst >> not) |> List.collect (fun (_, c) -> List.ofArray c)
                            (toolBlocks @ otherBlocks) |> List.toArray
                    box {| role = role; content = content |})
        }

    // OpenAI Responses API `input` items from the recent Turns. Flatter than the others: a turn is NOT a single message
    // but a run of sibling items — an assistant turn becomes its replayed `reasoning` item(s) (leading, when it called a
    // tool — a store:false continuation needs the encrypted reasoning, model-bound so dropped on a model change), then an
    // `output_text` message item (when it spoke), then a `function_call` item per tool call (arguments = the opaque JSON
    // STRING); a tool turn becomes a `function_call_output` item per result (paired by `call_id`, the output rendered to a
    // STRING with hashed image handles); a user turn a `message` of `input_text` / `input_image` parts. No tool_result
    // hoisting / role coalescing / lead-ordering is needed — the items are flat siblings. The system prompt is NOT a
    // message here; it rides the top-level `instructions`.
    let responsesInput (blobs: Blobs) (model: string) (recent: Turn list) : Task<obj list> =
        task {
            let userPart = blockPart inputTextBlock (responsesImg blobs)
            let out = System.Collections.Generic.List<obj>()
            for t in prepare recent do
                match t.role with
                | Assistant ->
                    for r in replayReasoning model t do out.Add r // the reasoning item(s) lead the turn's items (before the function_call they produced)
                    let say = textOf t.content
                    if say <> "" then out.Add(box {| ``type`` = "message"; role = "assistant"; content = [| box {| ``type`` = "output_text"; text = say |} |] |})
                    for (id, name, a) in callsOf t.content do
                        out.Add(box {| ``type`` = "function_call"; call_id = wireId id; name = name; arguments = a |})
                | Tool ->
                    for (id, _, o) in resultsOf t.content do
                        out.Add(box {| ``type`` = "function_call_output"; call_id = wireId id; output = outcomeWireText o |})
                | User _ ->
                    let! parts = t.content |> List.map userPart |> List.toArray |> Task.WhenAll
                    out.Add(box {| ``type`` = "message"; role = "user"; content = Array.concat parts |})
            return List.ofSeq out
        }

    // ---- native tool definitions from the catalog (body-caps are already in it; no special injection) ----
    let private anyObj = box {| ``type`` = "object"; additionalProperties = true |}
    // A tool's parameter schema for the wire: its advertised JSON Schema when present (e.g. an MCP server's inputSchema —
    // dropping it would make the model guess the args from the description alone), else accept-any. Parsed once per render;
    // a malformed schema falls back to anyObj rather than breaking the request.
    let private schemaObj (s: ToolSchema) : obj =
        match s.schema with
        | Some j -> (try (use d = JsonDocument.Parse j in box (d.RootElement.Clone())) with _ -> anyObj)
        | None -> anyObj
    let openAiTools (catalog: ToolCatalog) : obj[] =
        catalog.tools |> List.map (fun s -> let (ToolRef n) = s.tool in box {| ``type`` = "function"; ``function`` = {| name = n; description = s.description; parameters = schemaObj s |} |}) |> List.toArray
    let anthropicTools (catalog: ToolCatalog) : obj[] =
        catalog.tools |> List.map (fun s -> let (ToolRef n) = s.tool in box {| name = n; description = s.description; input_schema = schemaObj s |}) |> List.toArray
    // Responses declares a function tool FLAT (name/description/parameters at the top level, not nested under `function`).
    let responsesTools (catalog: ToolCatalog) : obj[] =
        catalog.tools |> List.map (fun s -> let (ToolRef n) = s.tool in box {| ``type`` = "function"; name = n; description = s.description; parameters = schemaObj s; strict = false |}) |> List.toArray

    // ---- HTTP ----
    // In-think retry exists for ONE purpose: absorb a MOMENTARY transient (a brief 429 / 529 / 5xx / network blip) so a
    // few-second hiccup is not mistaken for "the mind is unreachable". It is NOT for waiting out an outage — that would
    // block the single-writer loop (the being goes deaf, with no human to abort it, unlike cc/codex). A sustained failure
    // is handled FAR better by the being's own life: fault → rest → the next perception / a self-scheduled `wake` re-thinks
    // from the lossless ledger (non-blocking, cancellable, visible, nothing lost). So retry is bounded by a brief WALL-CLOCK
    // budget — NOT an attempt count: this budget caps the BACKOFF between attempts, while the per-attempt time-to-headers
    // timeout (http.Timeout) caps each attempt, so the worst-case deaf-time is the budget plus at most one in-flight attempt
    // (~50s) — finite and small, NOT attempts × timeout (the multi-minute trap a max-attempt count over a slow/black-hole
    // endpoint would hit). The Stopwatch gates BETWEEN attempts; it never pre-empts a healthy slow-to-headers attempt.
    let private retryBudget = TimeSpan.FromSeconds 20.0
    let private baseDelayMs = 500.0
    let private maxDelayMs = 8000.0 // backoff cap — small, so several real retries fit inside retryBudget

    // The stream-idle backstop: if a flowing SSE stream goes silent (no line) for this long, the read is torn down and the
    // think faults honestly (→ Faulted; the being never freezes). It bounds INACTIVITY, not total duration — each received
    // line re-arms it — so a long-but-active think (extended reasoning, a long generation) is never cut, only a genuine
    // stall. This is the always-on never-freezes guarantee for a streaming mind; an OPTIONAL hard wall-clock cap on the
    // whole think is the deployment's separate knob (Loop.Env.timeout, no cap by default). cc/codex bound the stream the
    // same way (an idle/no-data watchdog, not a total-duration ceiling).
    let private streamIdle = TimeSpan.FromSeconds 120.0

    // Did the provider REJECT the request because the prompt exceeds the model's context window? (A 400/413 whose body
    // names the limit — OpenAI `context_length_exceeded` / "maximum context length"; Anthropic "prompt is too long".) On a
    // match the caller raises ContextWindowExceeded, which the loop recovers from by re-thinking on a smaller tail; any
    // OTHER 4xx is a real request fault, surfaced as-is. A small marker set covers the OpenAI + Anthropic wordings.
    let private isContextOverflow (code: int) (body: string) : bool =
        (code = 400 || code = 413)
        && (let b = body.ToLowerInvariant() in
            // OpenAI (+ most gateways): context_length_exceeded / "maximum context length"; Anthropic: "prompt is too long"
            // (400) and request_too_large (413); common gateway wordings: "input is too long" / "reduce the length".
            [ "context_length_exceeded"; "maximum context length"; "context window"; "prompt is too long"; "input is too long"; "reduce the length"; "request_too_large" ]
            |> List.exists b.Contains)

    // The next wait before a retry, in ms. A `Retry-After` is the provider's EXACT directive — honored verbatim (never
    // capped); whether we can afford it is the budget's call below, not a silent truncation. Otherwise exponential
    // backoff + jitter, capped at maxDelayMs.
    let private nextDelayMs (n: int) (after: TimeSpan option) : float =
        match after with
        | Some d when d > TimeSpan.Zero -> d.TotalMilliseconds
        | _ ->
            let exp = min (baseDelayMs * (2.0 ** float (n - 1))) maxDelayMs
            exp * (0.75 + 0.5 * System.Random.Shared.NextDouble()) // ±25% jitter

    // Send, absorbing a MOMENTARY transient, and return the SUCCESS response (headers read; the caller streams the body).
    // A 429 / 408 / 5xx (incl. 529 overloaded) or a network / time-to-headers fault is NOT "the mind is unreachable" — the
    // model is reachable, just briefly busy — so it retries with exponential backoff + jitter, honoring `Retry-After`,
    // UNTIL the brief wall-clock `retryBudget` is spent. Past that, the provider isn't momentarily-busy but unavailable for
    // this attempt: throw → the shell folds a Faulted, and the being resumes on its OWN time (rest + re-engage), never the
    // loop blocking longer. A `Retry-After` that wouldn't fit the remaining budget likewise faults now. A 4xx other than
    // 408/429 is a real request fault — surfaced at once, never retried. (This covers establishing the response; once a
    // stream is flowing, the stream-idle backstop takes over — an active stream is never cut.)
    let private sendWithRetry (url: string) (headers: (string * string) list) (body: string) (ct: System.Threading.CancellationToken) : Task<HttpResponseMessage> =
        let elapsed = System.Diagnostics.Stopwatch.StartNew() // the budget spans ALL attempts — backoff sleeps AND slow per-attempt waits (a black-hole burns it, not an attempt count)
        let rec attempt (n: int) : Task<HttpResponseMessage> =
            task {
                let! outcome =
                    task {
                        try
                            let req = new HttpRequestMessage(HttpMethod.Post, url)
                            for (k, v) in headers do req.Headers.TryAddWithoutValidation(k, v) |> ignore
                            req.Content <- new StringContent(body, Encoding.UTF8, "application/json")
                            let! resp = http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct)
                            if resp.IsSuccessStatusCode then
                                return Ok resp // the caller owns + disposes it (read whole, or streamed)
                            else
                                let! txt = resp.Content.ReadAsStringAsync()
                                let code = int resp.StatusCode
                                let after =
                                    match resp.Headers.RetryAfter with
                                    | null -> None
                                    | ra when ra.Delta.HasValue -> Some ra.Delta.Value
                                    | ra when ra.Date.HasValue -> Some(ra.Date.Value - DateTimeOffset.UtcNow)
                                    | _ -> None
                                resp.Dispose() // ResponseHeadersRead holds the connection open until disposed — release it before retrying
                                return Error(code, code = 408 || code = 429 || code >= 500, after, (if txt.Length > 300 then txt.Substring(0, 300) else txt))
                        with
                        | :? HttpRequestException as ex -> return Error(0, true, None, ex.Message) // network — transient
                        | :? TaskCanceledException as ex -> return Error(0, true, None, ex.Message) // connect / time-to-headers timeout — transient
                    }
                match outcome with
                | Ok resp -> return resp
                | _ when ct.IsCancellationRequested ->
                    // OUR deadline cancelled the call (a deployment hard-cap / shutdown). Propagate a benign OCE: stop
                    // retrying, never surface a fabricated HTTP-0 fault into the abandoned think task.
                    return raise (System.OperationCanceledException ct)
                | Error(code, retryable, after, msg) ->
                    let delay = nextDelayMs n after
                    if retryable && elapsed.Elapsed.TotalMilliseconds + delay <= retryBudget.TotalMilliseconds then
                        do! Task.Delay(int delay, ct) // honor cancellation during backoff
                        return! attempt (n + 1)
                    elif retryable then
                        // the momentary-transient budget is spent (or a Retry-After longer than it) — not unreachable
                        // forever, just not now: fault and let the being resume on its own time, never block the loop more.
                        return failwithf "provider unavailable (no success within %.0fs): %s" elapsed.Elapsed.TotalSeconds msg
                    elif isContextOverflow code msg then
                        return raise (ContextWindowExceeded msg) // RECOVERABLE: the loop re-thinks on a smaller tail, not a generic fault
                    else
                        return failwithf "provider HTTP %d: %s" code msg
            }
        attempt 1

    // Read a Server-Sent-Events stream, calling `onData` with each non-blank `data:` payload (the opaque JSON of one event,
    // or Chat's `[DONE]` terminal marker), so a streaming adapter can surface text deltas live and prove completion. The
    // connection is established with the same transient retry; a mid-stream read or parse fault throws (→ Faulted).
    // An idle deadline (streamIdle) fires only on INACTIVITY — re-armed before each read, so a flowing stream pushes it
    // out indefinitely (no total-duration ceiling) and only a genuine stall tears the read down. It is linked to `ct`, so
    // the caller's cancellation (a deployment hard-cap, shutdown) still tears the stream down promptly past its deadline.
    let private readSse (url: string) (headers: (string * string) list) (body: string) (onData: string -> unit) (ct: System.Threading.CancellationToken) : Task<unit> =
        task {
            use! resp = sendWithRetry url (("Accept", "text/event-stream") :: headers) body ct
            use! stream = resp.Content.ReadAsStreamAsync ct
            use reader = new System.IO.StreamReader(stream)
            use idle = System.Threading.CancellationTokenSource.CreateLinkedTokenSource ct
            let mutable go = true
            while go do
                idle.CancelAfter streamIdle // (re)arm the idle deadline for THIS read; each received line pushes it out
                let! line = reader.ReadLineAsync idle.Token // a stall (or the caller's cancellation) tears the read down → Faulted
                match line with
                | null -> go <- false
                | l when l.StartsWith "data:" ->
                    let payload = l.Substring(5).Trim()
                    if payload <> "" then onData payload
                | _ -> ()
        }

    // ---- response → Reply (the streaming assemblers parse the wire; extractResponses is reused by responsesStreamReply
    // on the assembled output items — malformed → throws → Faulted) ----
    // OpenAI Responses: the (non-streaming) response is a single object whose `output` is an array of items. Assistant
    // text lives in `message` items' `output_text` content parts; tool calls are `function_call` items (arguments = a
    // JSON string, as in Chat); reasoning is captured as the verbatim `reasoning` items WITH their `encrypted_content`
    // (only when present — i.e. when the body enabled reasoning + include), as a re-emittable JSON array for replay,
    // dropping the server item `id` (a store:false continuation has no persisted item, and codex strips ids likewise).
    let extractResponses (txt: string) : Reply =
        use doc = JsonDocument.Parse txt
        let output = arrProp doc.RootElement "output"
        let say =
            output
            |> List.filter (fun it -> strProp it "type" "" = "message")
            |> List.collect (fun it -> arrProp it "content")
            |> List.filter (fun c -> strProp c "type" "" = "output_text")
            |> List.map (fun c -> strProp c "text" "")
            |> String.concat ""
        let calls =
            let requiredCallString field (it: JsonElement) =
                match tryProp it field with
                | Some v when v.ValueKind = JsonValueKind.String ->
                    let value = v.GetString()
                    if System.String.IsNullOrWhiteSpace value then failwithf "responses function_call missing %s" field
                    else value
                | _ -> failwithf "responses function_call missing %s" field
            output
            |> List.filter (fun it -> strProp it "type" "" = "function_call")
            |> List.map (fun it -> { tool = ToolRef(requiredCallString "name" it); args = Args(requiredCallString "arguments" it) })
        let reasoning =
            output
            |> List.filter (fun it -> strProp it "type" "" = "reasoning")
            |> List.choose (fun it ->
                match tryProp it "encrypted_content" with
                | Some ec when ec.ValueKind = JsonValueKind.String ->
                    let summary = match tryProp it "summary" with Some s when s.ValueKind = JsonValueKind.Array -> s.GetRawText() | _ -> "[]"
                    Some(sprintf "{\"type\":\"reasoning\",\"summary\":%s,\"encrypted_content\":%s}" summary (ec.GetRawText())) // id dropped
                | _ -> None)
            |> function [] -> None | xs -> Some("[" + String.concat "," xs + "]") // a re-emittable JSON array of the reasoning items
        { say = say; calls = calls; reasoning = reasoning }

    // Stream the Responses SSE: surface each `output_text.delta` live via `stream` (the spoken words, as they form), and
    // collect each completed `output_item.done` item; `response.completed` and `response.incomplete` are terminal, with
    // incomplete committing the partial turn instead of faulting. The collected items are exactly the non-streaming
    // `output[]` shape, so the assembled Reply reuses `extractResponses` verbatim — no second parser. A malformed event
    // line faults at the provider boundary; reasoning deltas aren't surfaced (the encrypted reasoning rides the completed
    // item, captured by extractResponses). The kernel still folds one atomic reply.
    let responsesStreamReply (stream: string -> unit) (reportUsage: string -> unit) (url: string) (headers: (string * string) list) (body: string) (ct: System.Threading.CancellationToken) : Task<Reply> =
        task {
            let items = System.Collections.Generic.List<string>()
            let outputText = StringBuilder()
            let mutable outputTextDone = None
            let refusalText = StringBuilder()
            let mutable refusalTextDone = None
            let mutable hasMessageItem = false
            let mutable pendingFunctionCall = false
            let mutable terminal = false
            let mutable failure = None // an in-band provider failure — surfaced honestly, never a fabricated partial
            let messageItem text =
                sprintf """{"type":"message","role":"assistant","content":[{"type":"output_text","text":%s}]}""" (JsonSerializer.Serialize text)
            let addItem (it: JsonElement) =
                let kind = strProp it "type" ""
                if kind = "message" then hasMessageItem <- true
                if kind = "function_call" then pendingFunctionCall <- false
                items.Add(it.GetRawText())
            let terminalResponse (root: JsonElement) =
                terminal <- true
                match tryProp root "response" with
                | Some r ->
                    match tryProp r "usage" with
                    | Some u ->
                        let cached = tryProp u "input_tokens_details" |> Option.map (fun d -> intProp d "cached_tokens") |> Option.defaultValue 0 // OpenAI automatic prefix caching, read portion
                        reportUsage (sprintf "in=%d out=%d%s" (intProp u "input_tokens") (intProp u "output_tokens") (if cached > 0 then sprintf " cache_read=%d" cached else ""))
                    | None -> ()
                    match tryProp r "output" with
                    | Some output when output.ValueKind = JsonValueKind.Array ->
                        if output.GetArrayLength() > 0 then
                            items.Clear()
                            hasMessageItem <- false
                            for it in output.EnumerateArray() do addItem it
                            pendingFunctionCall <- false
                    | _ -> ()
                | None -> ()
            let incompleteReason (root: JsonElement) =
                tryProp root "response"
                |> Option.bind (fun r -> tryProp r "incomplete_details")
                |> Option.bind (fun d -> tryProp d "reason")
                |> Option.bind (fun v -> if v.ValueKind = JsonValueKind.String then Some(v.GetString()) else None)
            let onData (payload: string) =
                use d = JsonDocument.Parse payload
                let root = d.RootElement
                match strProp root "type" "" with
                | "response.output_text.delta" ->
                    let delta = strProp root "delta" ""
                    outputText.Append delta |> ignore
                    stream delta // the spoken words, live
                | "response.output_text.done" ->
                    let text =
                        match tryProp root "text" with
                        | Some t when t.ValueKind = JsonValueKind.String -> t.GetString()
                        | _ -> outputText.ToString()
                    outputTextDone <- Some text
                | "response.output_item.added" ->
                    match tryProp root "item" with
                    | Some it when strProp it "type" "" = "function_call" -> pendingFunctionCall <- true
                    | _ -> ()
                | "response.function_call_arguments.delta" | "response.function_call_arguments.done" ->
                    pendingFunctionCall <- true
                | "response.output_item.done" ->
                    match tryProp root "item" with
                    | Some it -> addItem it
                    | None -> failure <- Some "response output_item.done was missing item"
                | "response.refusal.delta" | "response.refusal.done" ->
                    let text =
                        match tryProp root "refusal" with
                        | Some r when r.ValueKind = JsonValueKind.String -> r.GetString()
                        | _ -> strProp root "delta" ""
                    if text <> "" then
                        if strProp root "type" "" = "response.refusal.done" then
                            refusalTextDone <- Some text
                        else
                            refusalText.Append text |> ignore
                            stream text
                | "response.completed" ->
                    terminalResponse root
                | "response.incomplete" ->
                    terminalResponse root
                    match incompleteReason root with
                    | Some "max_output_tokens" -> ()
                    | Some reason -> failure <- Some("responses stream incomplete: " + reason)
                    | None -> failure <- Some "responses stream incomplete without a usable reason"
                | "response.failed" | "error" ->
                    // a genuine provider failure mid-stream. Capture a best-effort reason; raised after the stream drains.
                    let strAt (path: string list) =
                        (Some root, path) ||> List.fold (fun el k -> el |> Option.bind (fun e -> tryProp e k))
                        |> Option.bind (fun v -> if v.ValueKind = JsonValueKind.String then Some(v.GetString()) else None)
                    failure <- Some([ [ "message" ]; [ "error"; "message" ]; [ "response"; "error"; "message" ] ] |> List.tryPick strAt |> Option.defaultValue (strProp root "type" "stream failed"))
                | _ -> ()
            do! readSse url headers body onData ct
            match failure with
            | Some why -> return failwithf "responses stream failed: %s" why // → the shell folds Faulted, never a fabricated reply
            | None when pendingFunctionCall -> return failwith "responses stream ended with an incomplete function_call"
            | None when not terminal -> return failwith "responses stream ended before a terminal response event"
            | None ->
                let text =
                    let output = outputTextDone |> Option.defaultValue (outputText.ToString())
                    if output <> "" then output
                    else refusalTextDone |> Option.defaultValue (refusalText.ToString())
                let finalItems =
                    [ if text <> "" && not hasMessageItem then yield messageItem text
                      for it in items -> it ]
                return extractResponses (sprintf "{\"output\":[%s]}" (String.concat "," finalItems))
        }

    // Stream the OpenAI Chat Completions SSE. Unlike Responses (whole items), Chat delivers FRAGMENTS: `delta.content`
    // accrues the spoken text (surfaced live), `delta.tool_calls[]` fragments accrue per `index` (name early, arguments
    // across chunks), `delta.reasoning_content` accrues the reasoning (captured for recall, never spoken). The terminal
    // `[DONE]` is forwarded by readSse and marks completion here. Assembled into one atomic Reply.
    let openAiStreamReply (stream: string -> unit) (reportUsage: string -> unit) (url: string) (headers: (string * string) list) (body: string) (ct: System.Threading.CancellationToken) : Task<Reply> =
        task {
            let say = StringBuilder()
            let reasoning = StringBuilder()
            let calls = System.Collections.Generic.SortedDictionary<int, StringBuilder * StringBuilder>() // index → (name, args)
            let mutable completed = false
            let mutable finishReasonToolCalls = false
            let mutable failure = None // an in-band provider failure (a 200 stream that then carries {"error":...}) — surfaced honestly, never a fabricated partial
            let onData (payload: string) =
                if payload = "[DONE]" then
                    completed <- true
                else
                    use d = JsonDocument.Parse payload
                    (match tryProp d.RootElement "error" with Some e when e.ValueKind = JsonValueKind.Object -> failure <- Some(strProp e "message" "stream error") | _ -> ()) // honest at the boundary, same as the Responses path
                    (match tryProp d.RootElement "usage" with
                     | Some u when u.ValueKind = JsonValueKind.Object ->
                         let cached = tryProp u "prompt_tokens_details" |> Option.map (fun pd -> intProp pd "cached_tokens") |> Option.defaultValue 0 // OpenAI automatic prefix caching, read portion
                         reportUsage (sprintf "in=%d out=%d%s" (intProp u "prompt_tokens") (intProp u "completion_tokens") (if cached > 0 then sprintf " cache_read=%d" cached else ""))
                     | _ -> ()) // final chunk, when stream_options.include_usage
                    match arrProp d.RootElement "choices" with
                    | first :: _ ->
                        match tryProp first "finish_reason" with
                        | Some fr when fr.ValueKind = JsonValueKind.String && fr.GetString() = "content_filter" ->
                            failure <- Some "content omitted by provider content filter"
                        | Some fr when fr.ValueKind = JsonValueKind.String && fr.GetString() = "tool_calls" ->
                            finishReasonToolCalls <- true
                        | _ -> ()
                        match tryProp first "delta" with
                        | Some delta ->
                            (match strProp delta "content" "" with "" -> () | c -> say.Append c |> ignore; stream c)
                            (match strProp delta "refusal" "" with "" -> () | r -> say.Append r |> ignore; stream r)
                            reasoning.Append(strProp delta "reasoning_content" "") |> ignore
                            for tc in arrProp delta "tool_calls" do
                                let idx = match tryProp tc "index" with Some v when v.ValueKind = JsonValueKind.Number -> v.GetInt32() | _ -> 0
                                let nameB, argsB = match calls.TryGetValue idx with | true, e -> e | _ -> (let e = StringBuilder(), StringBuilder() in calls.[idx] <- e; e)
                                match tryProp tc "function" with
                                | Some fn -> nameB.Append(strProp fn "name" "") |> ignore; argsB.Append(strProp fn "arguments" "") |> ignore
                                | None -> ()
                        | None -> ()
                    | [] -> ()
            do! readSse url headers body onData ct
            match failure with
            | Some why -> return failwithf "openai stream failed: %s" why // → the shell folds Faulted, never a fabricated reply
            | None when not completed -> return failwith "openai stream ended before [DONE]"
            | None when calls |> Seq.exists (fun kv -> let (n, a) = kv.Value in n.Length = 0 || a.Length = 0) ->
                return failwith "openai stream ended with an incomplete tool_call"
            | None when finishReasonToolCalls && calls.Count = 0 ->
                return failwith "openai stream ended with tool_calls finish_reason but no tool call"
            | None ->
                let toolCalls = [ for kv in calls do let (n, a) = kv.Value in if n.Length > 0 then yield { tool = ToolRef(n.ToString()); args = Args(a.ToString()) } ]
                return { say = say.ToString(); calls = toolCalls; reasoning = (match reasoning.ToString() with "" -> None | r -> Some r) }
        }

    // Stream the Anthropic Messages SSE. Blocks arrive by `index`: content_block_start names the block's kind (text /
    // tool_use / thinking / redacted_thinking) and a tool_use's id+name; content_block_delta accrues it (text_delta → the
    // spoken text, surfaced live; input_json_delta → the tool args; thinking_delta / signature_delta → the reasoning block,
    // reconstructed verbatim with its signature for replay). Assembled into one atomic Reply; `reasoning` is the
    // re-emittable thinking-blocks array (same shape extractAnthropic captures), enveloped with the model by the provider.
    let anthropicStreamReply (stream: string -> unit) (reportUsage: string -> unit) (url: string) (headers: (string * string) list) (body: string) (ct: System.Threading.CancellationToken) : Task<Reply> =
        task {
            let say = StringBuilder()
            let mutable usageIn, usageOut = 0, 0 // input on message_start, output on message_delta — reported together at the end
            let mutable cacheRead, cacheWrite = 0, 0 // prompt-cache read/creation tokens (message_start) — display-only, surfaces cache effectiveness like cc
            let mutable completed = false
            let mutable sawMessageDelta = false
            let mutable failure = None // an in-band provider failure (a mid-stream `error` event, or a classifier refusal) — surfaced honestly, never a fabricated partial
            // index → (kind, toolName, toolId, accumulator: text/json, thinkingSig)
            let blocks = System.Collections.Generic.SortedDictionary<int, string * string ref * string ref * StringBuilder * string ref>()
            let ensure idx kind name id = match blocks.TryGetValue idx with | true, e -> e | _ -> (let e = (kind, ref name, ref id, StringBuilder(), ref "") in blocks.[idx] <- e; e)
            let onData (payload: string) =
                use d = JsonDocument.Parse payload
                let root = d.RootElement
                let idx = match tryProp root "index" with Some v when v.ValueKind = JsonValueKind.Number -> v.GetInt32() | _ -> 0
                match strProp root "type" "" with
                | "message_start" ->
                    match tryProp root "message" |> Option.bind (fun m -> tryProp m "usage") with
                    | Some u ->
                        usageIn <- intProp u "input_tokens"
                        cacheRead <- intProp u "cache_read_input_tokens"
                        cacheWrite <- intProp u "cache_creation_input_tokens"
                    | None -> ()
                | "message_delta" ->
                    sawMessageDelta <- true
                    (match tryProp root "usage" with Some u -> usageOut <- intProp u "output_tokens" | None -> ())
                    // a safety-classifier refusal arrives as delta.stop_reason="refusal" (HTTP 200; the streamed partial is
                    // discarded): surface it as a fault, never a silent empty rest — the body renders no reply the model didn't give.
                    match tryProp root "delta" |> Option.bind (fun dl -> tryProp dl "stop_reason") with
                    | Some sr when sr.ValueKind = JsonValueKind.String && sr.GetString() = "refusal" -> failure <- Some "the model declined this request (classifier refusal)"
                    | _ -> ()
                | "content_block_start" ->
                    match tryProp root "content_block" with
                    | Some cb ->
                        let (_, _, _, acc, _) = ensure idx (strProp cb "type" "") (strProp cb "name" "") (strProp cb "id" "")
                        if strProp cb "type" "" = "tool_use" && strProp cb "name" "" = "" then
                            failure <- Some "anthropic tool_use block missing name"
                        if strProp cb "type" "" = "redacted_thinking" then acc.Append(strProp cb "data" "") |> ignore // redacted blocks carry `data` at start, no deltas
                    | None -> ()
                | "content_block_delta" ->
                    match tryProp root "delta" with
                    | Some delta ->
                        let current = match blocks.TryGetValue idx with | true, e -> Some e | _ -> None
                        let (_, _, _, acc, sg) = ensure idx "" "" ""
                        match strProp delta "type" "" with
                        | "text_delta" ->
                            match current with
                            | Some(k, _, _, _, _) when k = "text" -> let t = strProp delta "text" "" in say.Append t |> ignore; stream t
                            | _ -> failure <- Some "anthropic text delta without text block"
                        | "thinking_delta" -> acc.Append(strProp delta "thinking" "") |> ignore
                        | "input_json_delta" ->
                            match current with
                            | Some(k, _, _, _, _) when k = "tool_use" -> acc.Append(strProp delta "partial_json" "") |> ignore
                            | _ -> failure <- Some "anthropic tool args delta without tool_use block"
                        | "signature_delta" -> sg.Value <- sg.Value + strProp delta "signature" ""
                        | _ -> ()
                    | None -> ()
                | "message_stop" -> completed <- true
                | "error" ->
                    // a genuine provider failure mid-stream (e.g. overloaded_error) — captured here, raised after the
                    // stream drains, so the shell folds a Faulted rather than a fabricated empty/partial reply.
                    let why = match tryProp root "error" |> Option.bind (fun e -> tryProp e "message") with Some m when m.ValueKind = JsonValueKind.String -> m.GetString() | _ -> "stream error"
                    failure <- Some why
                | _ -> ()
            do! readSse url headers body onData ct
            match failure with
            | Some why -> return failwithf "anthropic stream failed: %s" why // → the shell folds Faulted, never a fabricated reply
            | None when not completed -> return failwith "anthropic stream ended before message_stop"
            | None when not sawMessageDelta -> return failwith "anthropic stream ended before message_delta"
            | None ->
                if usageIn > 0 || usageOut > 0 || cacheRead > 0 || cacheWrite > 0 then
                    let cache = (if cacheRead > 0 then sprintf " cache_read=%d" cacheRead else "") + (if cacheWrite > 0 then sprintf " cache_write=%d" cacheWrite else "")
                    reportUsage (sprintf "in=%d out=%d%s" usageIn usageOut cache)
                let calls = [ for kv in blocks do let (k, n, _, acc, _) = kv.Value in if k = "tool_use" && n.Value <> "" then yield { tool = ToolRef n.Value; args = Args(let a = acc.ToString() in if a = "" then "{}" else a) } ]
                let thinking =
                    [ for kv in blocks do
                        let (k, _, _, acc, sg) = kv.Value
                        match k with
                        | "thinking" -> yield sprintf "{\"type\":\"thinking\",\"thinking\":%s,\"signature\":%s}" (JsonSerializer.Serialize(acc.ToString())) (JsonSerializer.Serialize sg.Value)
                        | "redacted_thinking" -> yield sprintf "{\"type\":\"redacted_thinking\",\"data\":%s}" (JsonSerializer.Serialize(acc.ToString())) // parity with extractAnthropic
                        | _ -> () ]
                return { say = say.ToString(); calls = calls; reasoning = (match thinking with [] -> None | xs -> Some("[" + String.concat "," xs + "]")) }
        }

    // ---- request bodies (native multi-turn `messages` + native `tools`; tools omitted when empty) ----
    let renderSystem (p: Prompt) : string = Format.partsText p.system

    // A stable per-being key derived from the standing frame (constitution + profile): OpenAI uses it to route
    // identical-prefix requests to the same automatic prompt cache. Changes only when the profile is revised.
    let private cacheKeyOf (s: string) =
        System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes s)
        |> Array.map (fun b -> b.ToString("x2")) |> String.concat "" |> fun h -> h.Substring(0, 32)

    // The bodies are built as a Map<string,obj> so each provider-conditional field (an omitted max_tokens / system /
    // tools, an optional thinking, a cache breakpoint) is simply present-or-absent — no combinatorial record matrix.
    // OpenAI: `max_tokens` is OPTIONAL — omit it (None) so the server applies the model's own max (no body ceiling, and
    // the body need not know any model's limit). `prompt_cache_key` rides on every request (free automatic prefix caching).
    let openAiBody (model: string) (system: string) (msgs: obj list) (tools: obj[]) (maxTokens: int option) : string =
        let messages = (if system = "" then msgs else box {| role = "system"; content = system |} :: msgs) |> List.toArray
        [ "model", box model
          "messages", box messages
          "stream", box true // SSE: content/tool_call fragments assemble in openAiStreamReply, deltas surface live
          "stream_options", box {| include_usage = true |} // ask for the final usage chunk (observability only)
          "prompt_cache_key", box (cacheKeyOf system) ]
        @ (match maxTokens with Some n -> [ "max_tokens", box n ] | None -> [])
        @ (if tools.Length > 0 then [ "tools", box tools; "tool_choice", box "auto" ] else [])
        |> Map.ofList
        |> Json.serialize

    // The conversation-prefix cache breakpoint (cc's addCacheBreakpoints): mark the LAST message's LAST content block with
    // cache_control:ephemeral, so the turn-so-far is cached for the next request (the system breakpoint already caches the
    // stable [tools → system] prefix; this extends caching across the growing transcript). A serialize→augment round-trip
    // keeps it generic over the block's shape (text / tool_use / tool_result / image); a trailing thinking block is skipped
    // (cc — a signed thinking block takes no breakpoint). Official host only (the caller gates on cacheSystem).
    let private cacheLastBlock (msgs: obj list) : obj list =
        match List.rev msgs with
        | last :: rest ->
            let augmented =
                try
                    use d = JsonDocument.Parse(Json.serialize last)
                    let root = d.RootElement
                    let content = arrProp root "content" |> List.toArray
                    if content.Length = 0 then last
                    else
                        let i = content.Length - 1
                        let blocks =
                            content
                            |> Array.mapi (fun j (el: JsonElement) ->
                                if j <> i then box (el.Clone())
                                else
                                    match strProp el "type" "" with
                                    | "thinking" | "redacted_thinking" -> box (el.Clone()) // a signed thinking block takes no breakpoint
                                    | _ ->
                                        let m = System.Collections.Generic.Dictionary<string, obj>()
                                        for p in el.EnumerateObject() do m.[p.Name] <- box (p.Value.Clone())
                                        m.["cache_control"] <- box {| ``type`` = "ephemeral" |}
                                        box m)
                        box {| role = strProp root "role" ""; content = blocks |}
                with _ -> last // caching is an optimization — on any round-trip failure, send the message unmarked (still valid)
            List.rev (augmented :: rest)
        | [] -> msgs

    // Anthropic: `max_tokens` is REQUIRED (the caller only builds this provider when the owner provisioned one). `system`
    // is omitted when empty (Anthropic rejects an empty system). When `cacheSystem` (the official host, which supports it)
    // the stable frame is sent as a cache_control:ephemeral block (caching the [tools → system] prefix), AND the last
    // message's last block gets a breakpoint (caching the transcript-so-far, cc's addCacheBreakpoints) — two breakpoints,
    // under Anthropic's max of four; a gateway gets the plain string and no message breakpoint. `reasoningEffort` is
    // OWNER-PROVISIONED (a resource knob like maxTokens, never a disposition): when set, adaptive thinking is enabled at
    // that effort (the current Claude-family shape: `thinking:{type:adaptive}` + `output_config:{effort}`; the legacy
    // `{type:enabled, budget_tokens}` is removed — it 400s on Opus 4.7+/Fable 5), and the signed thinking blocks it
    // returns are replayed verbatim across a tool-use continuation (replayReasoning); `display:summarized` so the
    // reasoning summary is recallable. When None, thinking is not requested (the body never guesses a model's capability).
    let anthropicBody (model: string) (system: string) (msgs: obj list) (tools: obj[]) (maxTokens: int) (cacheSystem: bool) (reasoningEffort: string option) : string =
        let msgs = if cacheSystem then cacheLastBlock msgs else msgs // the conversation-prefix breakpoint, official host only
        let systemVal: obj =
            if cacheSystem then box [| box {| ``type`` = "text"; text = system; cache_control = {| ``type`` = "ephemeral" |} |} |]
            else box system
        [ "model", box model
          "max_tokens", box maxTokens
          "stream", box true // SSE: content_block deltas assemble in anthropicStreamReply, text surfaces live
          "messages", box (List.toArray msgs) ]
        @ (if system <> "" then [ "system", systemVal ] else [])
        @ (match reasoningEffort with
           | Some eff -> [ "thinking", box {| ``type`` = "adaptive"; display = "summarized" |}; "output_config", box {| effort = eff |} ]
           | None -> [])
        @ (if tools.Length > 0 then [ "tools", box tools ] else [])
        |> Map.ofList
        |> Json.serialize

    // OpenAI Responses: the system prompt is the top-level `instructions` string (omitted when empty), the conversation
    // is `input` (not `messages`), and `store:false` keeps it stateless (we replay the full history every turn, never
    // chain by previous_response_id). `max_output_tokens` is OPTIONAL — omitted when None (the server's own max), as in
    // Chat. `prompt_cache_key` rides every request. `reasoningEffort` is OWNER-PROVISIONED (a resource knob like
    // maxTokens / pace, never a disposition): when set, the body enables reasoning at that effort + a summary and asks
    // for `reasoning.encrypted_content` in the output (so a store:false tool-use continuation can replay the reasoning,
    // which the API requires); when None, no reasoning is requested (the body never guesses a model's capability).
    let responsesBody (model: string) (instructions: string) (input: obj list) (tools: obj[]) (maxTokens: int option) (reasoningEffort: string option) : string =
        [ "model", box model
          "input", box (List.toArray input)
          "store", box false
          "stream", box true // SSE: deltas surface live, items assemble as they complete (responsesStreamReply)
          "prompt_cache_key", box (cacheKeyOf instructions) ]
        @ (if instructions <> "" then [ "instructions", box instructions ] else [])
        @ (match maxTokens with Some n -> [ "max_output_tokens", box n ] | None -> [])
        @ (match reasoningEffort with Some eff -> [ "reasoning", box {| effort = eff; summary = "auto" |}; "include", box [| "reasoning.encrypted_content" |] ] | None -> [])
        @ (if tools.Length > 0 then [ "tools", box tools; "tool_choice", box "auto" ] else [])
        |> Map.ofList
        |> Json.serialize

    // Is this the official Anthropic API host (vs a compatible gateway)? Used for auth AND for prompt caching: the
    // official API supports cache_control / the block-array system; a gateway may only accept the plain string form.
    let isOfficialAnthropic (baseUrl: string) : bool =
        match Uri.TryCreate(baseUrl, UriKind.Absolute) with
        | true, u -> u.Host.EndsWith(".anthropic.com", StringComparison.OrdinalIgnoreCase) || u.Host.Equals("anthropic.com", StringComparison.OrdinalIgnoreCase)
        | _ -> false

    // Anthropic auth, chosen by host: the official API uses x-api-key, gateways use a Bearer token (never both).
    let anthropicAuth (baseUrl: string) (key: string) : (string * string) list =
        [ (if isOfficialAnthropic baseUrl then ("x-api-key", key) else ("Authorization", "Bearer " + key)); ("anthropic-version", "2023-06-01") ]

    // ---- providers (each implements the Mind port) ----
    // `key` is a THUNK, resolved fresh on every request (not captured once) — a continuous-life being must survive a key
    // ROTATION (a 90-day rotation, a short-lived token) without a restart, the same long-uptime concern PooledConnectionLifetime
    // handles for DNS. The secret is still read only from the env var named by keyEnv (Config.resolveKey); re-reading per call
    // just means a rotated value takes effect at once (a removed key → empty auth → an honest 401 → Faulted).
    // Bind a reply's reasoning to THIS model so a later turn replays it only to the same model (drop-on-swap). One source
    // of truth for the envelope shape, shared by the Anthropic + Responses providers (Chat carries no replayable reasoning).
    let private envelopeReasoning (model: string) (reply: Reply) : Reply =
        { reply with reasoning = reply.reasoning |> Option.map (fun blocks -> sprintf "{\"model\":%s,\"blocks\":%s}" (JsonSerializer.Serialize model) blocks) }

    let openAi (model: string) (baseUrl: string) (key: unit -> string) (blobs: Blobs) (maxTokens: int option) (stream: string -> unit) (reportUsage: string -> unit) : Mind =
        { think =
            fun prompt ct ->
                task {
                    let! msgs = openAiMessages blobs prompt.recent
                    let body = openAiBody model (renderSystem prompt) msgs (openAiTools prompt.catalog) maxTokens
                    return! openAiStreamReply stream reportUsage (baseUrl.TrimEnd('/') + "/chat/completions") [ "Authorization", "Bearer " + key () ] body ct
                } }

    let anthropic (model: string) (baseUrl: string) (key: unit -> string) (blobs: Blobs) (maxTokens: int) (reasoningEffort: string option) (stream: string -> unit) (reportUsage: string -> unit) : Mind =
        let cacheSystem = isOfficialAnthropic baseUrl // cache_control / block-array system only where the official API supports it
        { think =
            fun prompt ct ->
                task {
                    let! msgs = anthropicMessages blobs model prompt.recent
                    let body = anthropicBody model (renderSystem prompt) msgs (anthropicTools prompt.catalog) maxTokens cacheSystem reasoningEffort
                    let! reply = anthropicStreamReply stream reportUsage (baseUrl.TrimEnd('/') + "/v1/messages") (anthropicAuth baseUrl (key ())) body ct
                    return envelopeReasoning model reply
                } }

    let responses (model: string) (baseUrl: string) (key: unit -> string) (blobs: Blobs) (maxTokens: int option) (reasoningEffort: string option) (stream: string -> unit) (reportUsage: string -> unit) : Mind =
        { think =
            fun prompt ct ->
                task {
                    let! input = responsesInput blobs model prompt.recent
                    let body = responsesBody model (renderSystem prompt) input (responsesTools prompt.catalog) maxTokens reasoningEffort
                    let! reply = responsesStreamReply stream reportUsage (baseUrl.TrimEnd('/') + "/responses") [ "Authorization", "Bearer " + key () ] body ct
                    return envelopeReasoning model reply
                } }

    // A deterministic, no-network mind for when no key is configured. Honestly flags it's the stub and echoes the last
    // inbound turn; never pretends to think.
    let stub: Mind =
        { think =
            fun prompt _ct ->
                let last =
                    prompt.recent
                    |> List.tryFindBack (fun t -> match t.role with User _ -> true | _ -> false)
                    |> Option.map (fun t -> textOf t.content)
                    |> Option.defaultValue ""
                let say =
                    if last = "" then "(no mind configured — I'm the stub; set a provider key to let me think)"
                    else "(stub mind, not really thinking) I heard: " + last
                Task.FromResult { say = say; calls = []; reasoning = None } }

    let defaultBaseUrl =
        function
        | "openai" | "openai-responses" -> "https://api.openai.com/v1"
        | "anthropic" -> "https://api.anthropic.com"
        | _ -> ""

    // Discover a model's token limits from the provider's models endpoint, so the attention window is sized to the
    // model's ACTUAL context — without a hardcoded per-model table (which goes stale) or a local tokenizer. Anthropic
    // GET /v1/models/{id} reports max_input_tokens (the input window) and max_tokens (the output cap); OpenAI's
    // /v1/models/{id} reports neither (id/object/created/owned_by only), so for OpenAI the owner must set contextWindow.
    // Best-effort and bounded (10s): a non-2xx, a network/parse failure, a self-deployed gateway without the endpoint, or
    // a missing field all yield None — the caller then falls to the stub and asks the owner to configure it explicitly.
    // Returns (maxInputTokens, maxOutputTokens). The body still never GUESSES a limit — it reads the provider's own number.
    let discoverModel (active: string) (baseUrl: string) (key: string) (model: string) : Task<int option * int option> =
        task {
            try
                let trimmed = baseUrl.TrimEnd('/')
                let target =
                    match active with
                    | "anthropic" -> Some(trimmed + "/v1/models/" + Uri.EscapeDataString model, anthropicAuth baseUrl key)
                    | "openai" | "openai-responses" -> Some(trimmed + "/models/" + Uri.EscapeDataString model, [ "Authorization", "Bearer " + key ])
                    | _ -> None
                match target with
                | None -> return (None, None)
                | Some(url, headers) ->
                    use req = new HttpRequestMessage(HttpMethod.Get, url)
                    for (k, v) in headers do req.Headers.TryAddWithoutValidation(k, v) |> ignore
                    use cts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds 10.0)
                    let! resp = http.SendAsync(req, cts.Token)
                    if not resp.IsSuccessStatusCode then return (None, None)
                    else
                        let! body = resp.Content.ReadAsStringAsync()
                        use doc = JsonDocument.Parse body
                        let root = doc.RootElement
                        let intField (name: string) =
                            match root.TryGetProperty name with
                            | true, v when v.ValueKind = JsonValueKind.Number -> (match v.TryGetInt32() with true, n -> Some n | _ -> None)
                            | _ -> None
                        return (intField "max_input_tokens", intField "max_tokens")
            with _ -> return (None, None)
        }

    // `stream` is the live-token sink (the shell's faces.stream): every adapter surfaces its spoken text deltas through it
    // as they arrive over SSE; the stub doesn't stream, so it never calls it. `reportUsage` carries the server's own token
    // usage (in=/out=) for the `status` tool — display-only observability, never a body-imposed budget (that stays chars).
    let fromConfig (blobs: Blobs) (stream: string -> unit) (reportUsage: string -> unit) (cfg: MindConfig) : Mind =
        match Config.activeProvider cfg with
        | Some p when Option.isSome (Config.resolveKey p) ->
            // a thunk re-read on every request, so a key rotated in the env takes effect without a restart (the
            // long-uptime concern for a continuous being); an empty re-read → an honest 401 → Faulted, never a crash.
            let key () = Config.resolveKey p |> Option.defaultValue ""
            let baseUrl = p.baseUrl |> Option.defaultValue (defaultBaseUrl cfg.active)
            match cfg.active with
            | "openai" -> openAi p.model baseUrl key blobs p.maxTokens stream reportUsage // Chat Completions; None → the field is omitted (the server's own max)
            | "openai-responses" -> responses p.model baseUrl key blobs p.maxTokens p.reasoningEffort stream reportUsage // Responses API; reasoning enabled iff reasoningEffort set
            | "anthropic" ->
                match p.maxTokens with
                | Some mt -> anthropic p.model baseUrl key blobs mt p.reasoningEffort stream reportUsage // adaptive thinking enabled iff reasoningEffort set
                | None -> stub // Anthropic requires max_tokens and the body never guesses it → unconfigured, like a missing key
            | _ -> stub
        | _ -> stub // no active provider or no key at startup → stub (an unconfigured mind, surfaced honestly)
