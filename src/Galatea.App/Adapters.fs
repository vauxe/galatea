namespace Galatea.App

open System
open System.IO
open System.Threading.Tasks
open Galatea.Core

// Rendering parts to plain text (the expressed output; an image becomes a short marker). The one place the App flattens
// multimodal content to a string, for logs and the self-read.
module Format =
    // Lowercase-hex of a SHA-256 digest — the one content-address encoding, shared by the blob store + memory ids.
    let hex (bytes: byte[]) : string =
        System.Security.Cryptography.SHA256.HashData bytes |> Array.map (fun b -> b.ToString("x2")) |> String.concat ""

    let isBlobHash (hash: string) =
        hash.Length = 64 && hash |> Seq.forall (fun c -> ('0' <= c && c <= '9') || ('a' <= c && c <= 'f'))

    let isImageMediaType (mediaType: string) =
        match mediaType with
        | "image/png"
        | "image/jpeg"
        | "image/gif"
        | "image/webp" -> true
        | _ -> false

    let partsText (parts: Block list) : string =
        parts
        |> List.map (function
            | Text t -> t
            | Image b -> "[image " + b.hash + " " + b.mediaType + "]"
            | Call (_, ToolRef t, _) -> "[call " + t + "]"
            | Result (_, ToolRef t, _) -> "[result " + t + "]")
        |> String.concat ""

    // Extract a tool's single string argument: either a bare keyword, or the named string field of a {field: "..."}
    // JSON object. "" on absence / wrong shape / parse failure (the call site turns that into an honest-empty result).
    // The one definition of this arg convention, shared by find_tool ("query") and skill ("name") so they can't drift.
    let jsonFieldOrBare (field: string) (raw: string) : string =
        let r = if isNull raw then "" else raw.Trim()
        if r.StartsWith "{" then
            try
                use d = System.Text.Json.JsonDocument.Parse r
                match d.RootElement.TryGetProperty field with
                | true, v when v.ValueKind = System.Text.Json.JsonValueKind.String -> v.GetString()
                | _ -> ""
            with _ -> ""
        else
            r

    // The image file types the runtime recognizes (an image is ingested as a native Image part, anything else as text).
    // The one definition, shared by fs_read (WorldTools) and the console `@image` ingest (Program), so they can't drift.
    let imageMediaTypeOf (path: string) : string option =
        match (System.IO.Path.GetExtension path).ToLowerInvariant() with
        | ".png" -> Some "image/png"
        | ".jpg"
        | ".jpeg" -> Some "image/jpeg"
        | ".gif" -> Some "image/gif"
        | ".webp" -> Some "image/webp"
        | _ -> None

    // Parse a remember call's optional "images" field: a JSON array of the self-describing handles the adapter showed
    // the model ("[image <hash> <mediaType>]" — brackets/prefix tolerated). Each rebuilds a BlobRef directly (the bytes
    // are already in the store). The ONE definition, shared by the live remember handler and the ledger-replay rebuild
    // (FileMemory.editOf), so multimodal memory authoring reconstructs identically on replay.
    let imagesField (raw: string) : Block list =
        if System.String.IsNullOrWhiteSpace raw then []
        else
            try
                use d = System.Text.Json.JsonDocument.Parse raw
                match d.RootElement.TryGetProperty "images" with
                | true, arr when arr.ValueKind = System.Text.Json.JsonValueKind.Array ->
                    [ for e in arr.EnumerateArray() do
                        if e.ValueKind = System.Text.Json.JsonValueKind.String then
                            let s = e.GetString().Trim().TrimStart('[').Trim()
                            let s = (if s.StartsWith "image " then s.Substring 6 else s).TrimEnd(']').Trim()
                            match s.Split(' ') with
                            | [| h; mt |] when isBlobHash h && isImageMediaType mt -> yield Image { hash = h; mediaType = mt }
                            | _ -> () ]
                | _ -> []
            with _ -> []

// Wall-clock time — stamps memory createdAt and a firing Wake (the Woke's Instant).
module SystemClock =
    let create () : Clock =
        { now = fun () -> Instant(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) }

// Compute pacing: a minimum interval (ms) between Think dispatches — slows self-scheduled own-time cognition, never forbids
// it (and never bounds the NUMBER of steps, only their rate, so an arbitrarily long task still runs). 0 = off.
module Pace =
    let minInterval (clock: Clock) (ms: int64) : unit -> Task<unit> =
        if ms <= 0L then
            fun () -> Task.FromResult()
        else
            let last = ref 0L
            fun () ->
                task {
                    let (Instant now) = clock.now ()
                    let wait = last.Value + ms - now
                    if wait > 0L then do! Task.Delay(int (min wait (int64 Int32.MaxValue)))
                    let (Instant t) = clock.now ()
                    last.Value <- t
                }

// Content-addressed blob store for perceived media: bytes named by their SHA-256 under blobs/; only the small
// BlobRef enters the ledger / State. Content-addressing gives free dedup and idempotent writes. Durable (fsync)
// before the referencing event is journaled, so replay never points at absent bytes.
module FileBlobs =

    let private blobDir (dir: string) = Path.Combine(dir, "blobs")

    let private hashOf (bytes: byte[]) = Format.hex bytes

    let create (dir: string) : Blobs =
        Directory.CreateDirectory(blobDir dir) |> ignore
        { put =
            fun mediaType bytes ->
                task {
                    let hash = hashOf bytes
                    let path = Path.Combine(blobDir dir, hash)
                    if not (File.Exists path) then // identical bytes already on disk → keep it (idempotent)
                        use fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None)
                        fs.Write(bytes, 0, bytes.Length)
                        fs.Flush true // durable before the referencing Perceived is committed
                    return { hash = hash; mediaType = mediaType }
                }
          get =
            fun hash ->
                if not (Format.isBlobHash hash) then
                    Task.FromResult None
                else
                    let path = Path.Combine(blobDir dir, hash)
                    Task.FromResult(if File.Exists path then Some(File.ReadAllBytes path) else None) }

// File-backed Memory: one human-legible markdown file per item under memory/. Lossless — the runtime NEVER evicts;
// only the mind lets go, via Retire (delete the active item; the ledger keeps the history). readAll is full
// self-transparency; the mind reaches the memory deterministically through the recall built-in.
module FileMemory =

    let private memDir (dir: string) = Path.Combine(dir, "memory")

    // The reserved, well-known name of the profile — one entry, furnished unconditionally BY THIS NAME (never
    // a scope tag, never a relevance guess). The writer and reader both go through this id so they always agree.
    let profileId = MemoryId "profile"

    let private parseLong s = match Int64.TryParse(s: string) with | true, v -> v | _ -> 0L

    let private bodyOf (parts: Block list) = parts |> List.choose (function Text t -> Some t | _ -> None) |> String.concat "\n"
    let private imagesOf (parts: Block list) = parts |> List.choose (function Image b -> Some b | _ -> None)

    // Serialize an item to markdown: a scalar frontmatter block (+ optional images:) + the text as the body.
    let toMarkdown (it: MemoryItem) : string =
        let (MemoryId id) = it.id
        let (Instant c) = it.createdAt
        let images = imagesOf it.content
        String.concat "\n"
            ([ "---"
               "id: " + id
               "createdAt: " + string c ]
             @ (if List.isEmpty images then []
                else [ "images: " + (images |> List.map (fun b -> b.hash + " " + b.mediaType) |> String.concat ", ") ])
             @ [ "---"; bodyOf it.content ])

    // Parse a markdown item back. Frontmatter is between the first two --- fences; the body (which may itself
    // contain ---) is everything after the closing fence, so content is never mangled.
    let ofMarkdown (text: string) : MemoryItem =
        // Split on '\n' WITHOUT normalizing CRLF: any trailing '\r' stays on the line, so a body authored with \r\n
        // round-trips VERBATIM (lossless, and Revise's identical-content no-op holds). Frontmatter values are .Trim()'d
        // below, and the fence match is CR-tolerant, so this only preserves the body — never mangles parsing.
        let lines = text.Split('\n')
        let close = 1 + (lines.[1..] |> Array.findIndex (fun l -> l = "---" || l = "---\r")) // index of the closing fence
        let front =
            lines.[1 .. close - 1]
            |> Array.choose (fun l ->
                match l.IndexOf ':' with
                | i when i > 0 -> Some(l.Substring(0, i).Trim(), l.Substring(i + 1).Trim())
                | _ -> None)
            |> Map.ofArray
        let get k = Map.tryFind k front |> Option.defaultValue ""
        let body = lines.[close + 1 ..] |> String.concat "\n"
        let images =
            match Map.tryFind "images" front with
            | Some s when s <> "" ->
                s.Split(',')
                |> Array.toList
                |> List.choose (fun part ->
                    match part.Trim().Split(' ') with
                    | [| h; mt |] when h <> "" -> Some(Image { hash = h; mediaType = mt })
                    | _ -> None)
            | _ -> []
        { id = MemoryId(get "id")
          content = (if body = "" then [] else [ Text body ]) @ images
          createdAt = Instant(parseLong (get "createdAt")) }

    // A content-addressed id: identical content → identical id, so an at-least-once redrive of the same Remember is
    // an idempotent no-op (the ledger still keeps every occurrence). 16 hex = 64 bits, ample at the expected scale.
    let private idOf (content: Block list) : MemoryId =
        let material = bodyOf content + "\n" + (imagesOf content |> List.map (fun b -> b.hash + " " + b.mediaType) |> String.concat ",")
        MemoryId((Format.hex (Text.Encoding.UTF8.GetBytes material)).Substring(0, 16))

    let private safe (id: string) = id.Replace(Path.DirectorySeparatorChar, '_').Replace(':', '_')
    let private fileOf (dir: string) (MemoryId id) = Path.Combine(memDir dir, safe id + ".md")

    let private readItem (path: string) =
        try Some(ofMarkdown (File.ReadAllText path))
        with _ -> None

    // All stored items, oldest first. A single unreadable file is skipped — one corrupt memory must not hide
    // the rest.
    let private items (dir: string) : MemoryItem list =
        let d = memDir dir
        if not (Directory.Exists d) then
            []
        else
            Directory.GetFiles(d, "*.md")
            |> Array.choose (fun f ->
                try Some(ofMarkdown (File.ReadAllText f))
                with ex ->
                    eprintfn "galatea: skipping unreadable memory %s (%s)" (Path.GetFileName f) ex.Message
                    None)
            |> Array.sortBy (fun i -> let (Instant c) = i.createdAt in let (MemoryId id) = i.id in (c, id)) // tiebreak by (content-addressed) id: deterministic order even when two memories share a millisecond (unstable sort + fs-order GetFiles)
            |> List.ofArray

    let private writeDurable (path: string) (text: string) =
        use fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None)
        let bytes = Text.Encoding.UTF8.GetBytes text
        fs.Write(bytes, 0, bytes.Length)
        fs.Flush true // a formed memory is durable before the referencing event is journaled

    // Parse a memory-edit tool call (remember / revise / retire) into a MemoryEdit — the ONE definition, shared by the
    // live tool handlers (BuiltinTools.selfTools) and the ledger-replay rebuild (foldEdits), so they can never drift.
    // None = not a memory edit, or empty/invalid args (the handler turns that into its "(... needs ...)" message).
    let editOf (tool: string) (rawArgs: string) : MemoryEdit option =
        match tool with
        | "remember" -> (match Format.jsonFieldOrBare "content" rawArgs with "" -> None | c -> Some(Write(Text c :: Format.imagesField rawArgs)))
        | "revise" -> (match Format.jsonFieldOrBare "content" rawArgs with "" -> None | c -> Some(Revise [ Text c ]))
        | "retire" -> (match Format.jsonFieldOrBare "id" rawArgs with "" -> None | id -> Some(Retire(MemoryId id)))
        | _ -> None

    type private FoldState =
        { heads: Map<string, MemoryItem>
          calls: Map<int, MemoryEdit>
          profileEdited: bool }

    let private applyCommit (state: FoldState) (ts: int64) (edit: MemoryEdit) : FoldState =
        match edit with
        | Write content ->
            let it = { id = idOf content; content = content; createdAt = Instant ts }
            let (MemoryId id) = it.id
            if Map.containsKey id state.heads then state
            else { state with heads = Map.add id it state.heads }
        | Revise content ->
            let it = { id = profileId; content = content; createdAt = Instant ts }
            let (MemoryId id) = profileId
            { state with heads = Map.add id it state.heads; profileEdited = true }
        | Retire id ->
            let (MemoryId key) = id
            { state with heads = Map.remove key state.heads; profileEdited = state.profileEdited || id = profileId }

    let private sortedHeads (heads: Map<string, MemoryItem>) : MemoryItem list =
        heads
        |> Map.toList
        |> List.map snd
        |> List.sortBy (fun i -> let (Instant c) = i.createdAt in let (MemoryId id) = i.id in (c, id))

    let private foldEditState (events: (int64 * Event) list) : MemoryItem list * bool =
        let initial = { heads = Map.empty; calls = Map.empty; profileEdited = false }
        let final =
            (initial, events)
            ||> List.fold (fun state (ts, ev) ->
                match ev with
                | Replied (blocks, _) ->
                    let calls =
                        (state.calls, blocks)
                        ||> List.fold (fun calls b ->
                            match b with
                            | Call (CallId id, ToolRef t, Args a) ->
                                match editOf t a with
                                | Some edit -> Map.add id edit calls
                                | None -> calls
                            | _ -> calls)
                    { state with calls = calls }
                | Answered(CallId id, Returned _) ->
                    let edit = Map.tryFind id state.calls
                    let state = { state with calls = Map.remove id state.calls }
                    match edit with
                    | Some edit -> applyCommit state ts edit
                    | None -> state
                | Answered(CallId id, Refused _) ->
                    { state with calls = Map.remove id state.calls }
                | _ -> state)
        sortedHeads final.heads, final.profileEdited

    // Replay the ledger's SUCCESSFUL memory edits into the expected curated head-set. A Call is only intent; the commit is
    // the matching Answered(Returned ...), stamped by the ledger's commit time. Write remains content-addressed +
    // idempotent-first; Revise overwrites the profile; Retire removes. Failed/refused calls never become current memory.
    let foldEdits (events: (int64 * Event) list) : MemoryItem list =
        foldEditState events |> fst

    let private quarantineMemoryFile (dir: string) (path: string) : string =
        let qdir = Path.Combine(memDir dir, "unreconciled")
        Directory.CreateDirectory qdir |> ignore
        let name = Path.GetFileName path
        let stem = Path.GetFileNameWithoutExtension name
        let ext = Path.GetExtension name
        let rec target n =
            let candidate =
                if n = 0 then Path.Combine(qdir, name)
                else Path.Combine(qdir, sprintf "%s.%d%s" stem n ext)
            if File.Exists candidate then target (n + 1) else candidate
        File.Move(path, target 0)
        name

    // Reconcile memory/ against the ledger: the file is the head, the ledger the edit history, so a missing, corrupt, or
    // drifted ledger-backed head is repaired by replaying its edit calls, and any extra file is moved out of the current
    // head. Before the first successful profile edit, a parseable profile.md is already the current head.
    // Returns
    // (repaired ids, unreconciled filenames): unreconciled = a memory/*.md file that is not current,
    // preserved under memory/unreconciled/ — the caller surfaces it loudly, never letting it remain silently current.
    // The caller runs this unconditionally at boot; it only WRITES on a discrepancy, so a clean boot repairs nothing.
    // It replays from genesis each boot — bounding that read with a memory snapshot/watermark is a future refinement.
    let reconcile (dir: string) (events: (int64 * Event) list) : string list * string list =
        let expected, profileEditedInLedger = foldEditState events
        let currentProfile =
            if profileEditedInLedger then
                None
            else
                match readItem (fileOf dir profileId) with
                | Some item when item.id = profileId -> Some item
                | _ -> None
        let expectedHeads =
            match currentProfile with
            | Some profile -> expected @ [ profile ]
            | None -> expected
        let expectedFiles =
            expectedHeads
            |> List.map (fun it -> Path.GetFileName(fileOf dir it.id))
            |> Set.ofList
        let agreesWith (expected: MemoryItem) (path: string) =
            match readItem path with
            | Some current -> current.id = expected.id && current.content = expected.content && current.createdAt = expected.createdAt
            | None -> false
        let repaired =
            [ for it in expectedHeads do
                let path = fileOf dir it.id
                if not (agreesWith it path) then
                    writeDurable path (toMarkdown it)
                    yield (let (MemoryId id) = it.id in id) ]
        let unreconciled =
            let d = memDir dir
            if not (Directory.Exists d) then
                []
            else
                Directory.GetFiles(d, "*.md")
                |> Array.choose (fun f ->
                    let name = Path.GetFileName f
                    if expectedFiles.Contains name then None else Some(quarantineMemoryFile dir f))
                |> List.ofArray
        repaired, unreconciled

    // Read the profile — the reserved, named entry — as raw content parts ([] when none has been authored).
    // Used by the furnisher, which mirrors the reserved-name logic so the writer and reader stay in lockstep.
    let readProfile (dir: string) : Block list =
        let path = fileOf dir profileId
        if File.Exists path then
            // loud, not silent-empty: a present-but-corrupt identity must not read as "no profile yet" (that would be
            // fabricated emptiness — the cold mind would wake believing it never authored a self). Surface a notice.
            try (ofMarkdown (File.ReadAllText path)).content
            with _ -> [ Text "[profile file unreadable — possible corruption; recall scope:history to recover its edits]" ]
        else []

    // Seed the INITIAL profile from owner-provided text — written ONCE, iff none exists yet, so a later genesis
    // attempt never clobbers a profile the model authored via Revise. Goes through the same toMarkdown format the
    // reader expects, so seed and reader stay in lockstep. The model owns it thereafter (editing the seed cannot rewrite
    // it). A blank seed writes nothing (an absent / empty starting self is honestly empty, grown at runtime).
    let seedProfile (dir: string) (clock: Clock) (text: string) : unit =
        let path = fileOf dir profileId
        if not (File.Exists path) && not (System.String.IsNullOrWhiteSpace text) then
            Directory.CreateDirectory(memDir dir) |> ignore
            let (Instant ms) = clock.now ()
            let item = { id = profileId; content = [ Text text ]; createdAt = Instant ms }
            writeDurable path (toMarkdown item)

    let create (dir: string) (clock: Clock) : Memory =
        Directory.CreateDirectory(memDir dir) |> ignore

        { remember =
            fun edit ->
                task {
                    match edit with
                    | Write content ->
                        let id = idOf content
                        let path = fileOf dir id
                        // idempotent: this exact content is already kept → a redrive is a no-op. The lossless ledger
                        // still records every occurrence; the curated set holds the fact once.
                        if File.Exists path then ()
                        else
                            let (Instant ms) = clock.now ()
                            let item = { id = id; content = content; createdAt = Instant ms }
                            writeDurable path (toMarkdown item)
                    | Revise content ->
                        // the profile: one reserved, named entry, SUPERSEDED IN PLACE. Idempotent on identical
                        // content (a redrive is a no-op); when the content changes, the entry is overwritten and its
                        // createdAt re-stamped to now. readAll surfaces it like any other item.
                        let path = fileOf dir profileId
                        // Compares the round-tripped on-disk content against the new content. The wire only ever sends
                        // non-empty content here (the model authors a profile with substance), and toMarkdown/
                        // ofMarkdown round-trips that faithfully — so the equality is exact for every reachable input.
                        let unchanged = File.Exists path && (readProfile dir = content)
                        if unchanged then ()
                        else
                            let (Instant ms) = clock.now ()
                            let item = { id = profileId; content = content; createdAt = Instant ms }
                            writeDurable path (toMarkdown item)
                    | Retire id ->
                        // the mind lets go: drop the active item. The ledger keeps the history.
                        File.Delete(fileOf dir id)
                }
          readAll = fun () -> Task.FromResult(items dir) }

// A Tools registry: capabilities are data (name → schema + handler), added without touching the core. An unknown
// or unregistered tool returns an honest Refused, never a crash and never a fabricated success.
module ToolRegistry =
    type Handler = Args -> Task<Outcome>

    // Build a Tools registry. `deferred` names are kept OUT of the always-rendered catalog (so the long tail of
    // mounted MCP schemas need not tax every frame) yet stay fully invokable by exact name and discoverable via
    // `find_tool` — the token-economy the design forces (ARCHITECTURE § The world). deferred = ∅ → everything resident.
    let createDeferring (deferred: Set<string>) (handlers: Map<string, ToolSchema * Handler>) : Tools =
        { catalog =
            fun () ->
                { tools = handlers |> Map.toList |> List.choose (fun (n, (s, _)) -> if Set.contains n deferred then None else Some s) }
          invoke =
            fun call ->
                let (ToolRef name) = call.tool
                match Map.tryFind name handlers with
                | Some(_, h) -> h call.args
                | None -> Task.FromResult(Refused("no such tool: " + name)) }

    let create (handlers: Map<string, ToolSchema * Handler>) : Tools = createDeferring Set.empty handlers

// Oversized tool output: a result too large for one attention view is preserved LOSSLESSLY in a content-addressed
// blob, and only a head preview + the ref + an honest, actionable signal folds into the context — never a silent
// truncation the mind might mistake for the whole, and never a fabricated success. ("too large" is a mechanical fact,
// like disk-full — an honest boundary, not a judgment.) The full stays recoverable from the blob.
module Oversized =

    [<Literal>]
    let private threshold = 16384 // chars; comfortably under the working frame budget, so an over-budget output is blob'd

    let bound (blobs: Blobs) (outcome: Outcome) : Task<Outcome> =
        task {
            match outcome with
            | Refused _ -> return outcome
            | Returned parts ->
                let textLen = parts |> List.sumBy (function Text t -> t.Length | _ -> 0) // a tool result is Text / Image; only text counts toward the bound
                if textLen <= threshold then
                    return outcome
                else
                    let fullText = parts |> List.choose (function Text t -> Some t | _ -> None) |> String.concat ""
                    let images = parts |> List.filter (function Image _ -> true | _ -> false)
                    let! ref = blobs.put "text/plain" (Text.Encoding.UTF8.GetBytes fullText)
                    // Reserve room for the signal so the bounded result is ITSELF ≤ threshold — then bound is idempotent
                    // (double-wrapping can't yield a ref to a truncated head). 256 covers the signal + 64-char hash.
                    let headBudget = threshold - 256
                    let cut = if Char.IsHighSurrogate fullText.[headBudget - 1] then headBudget - 1 else headBudget // never split a surrogate pair
                    let head = fullText.Substring(0, cut)
                    let signal = sprintf "\n…(output is %d chars — too large for one view; the full output is preserved at blob %s. Refine the command (grep / head / a slice) or read it in pieces.)" fullText.Length ref.hash
                    return Returned(Text(head + signal) :: images)
        }

    // Wrap a tool handler so its result is bounded at the boundary (applied to world tools — fs / run / mcp / spawn).
    let wrap (blobs: Blobs) (h: ToolRegistry.Handler) : ToolRegistry.Handler =
        fun args ->
            task {
                let! o = h args
                return! bound blobs o
            }

// Built-in capabilities every being has. For now the self-read tool — full self-transparency. Opacity of the
// being-instance to itself would be a form of ownership, so the self-read is constitutional and un-deniable.
module BuiltinTools =

    let recallRef = ToolRef "recall"
    let statusRef = ToolRef "status"
    let findToolRef = ToolRef "find_tool"

    // Render the curated memory, oldest-first, each item tagged with its id so the mind can Retire it. Keep content as
    // Blocks, so a recalled multimodal memory re-enters the model as a native Image where the provider supports it; the
    // text fallback still carries a copyable [image <hash> <mediaType>] handle.
    let renderSelfBlocks (items: MemoryItem list) : Block list =
        if List.isEmpty items then
            [ Text "(your memory is empty)" ]
        else
            items
            |> List.mapi (fun idx i ->
                let (MemoryId id) = i.id
                [ Text(sprintf "%s- [%s] " (if idx = 0 then "" else "\n") id) ] @ i.content)
            |> List.concat

    // recall's exact filter (no relevance ranking, ever). `scope` = "memories" (default — the curated grown self) or
    // "history" (the ledger transcript). query = case-insensitive substring; id = a memory id; since/until = inclusive
    // epoch-ms range; kind/source = history-only (heard|said|called|noted|faulted, and who); limit = the most-recent N. Provided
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
        let empty = { query = None; id = None; since = None; until = None; scope = None; kind = None; source = None; limit = None }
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
                            match v.GetString() with "" -> None | s -> Some s
                        | _ -> None
                    let num (name: string) =
                        match root.TryGetProperty name with
                        | true, v when v.ValueKind = System.Text.Json.JsonValueKind.Number ->
                            match v.TryGetInt64() with true, n -> Some n | _ -> None
                        | _ -> None
                    // clamp limit into int range so a huge value reads as "all", never wraps negative (→ silently empty)
                    let limit = num "limit" |> Option.map (fun n -> int (min (max 0L n) (int64 System.Int32.MaxValue)))
                    { query = str "query"; id = str "id"; since = num "since"; until = num "until"
                      scope = str "scope"; kind = str "kind"; source = str "source"; limit = limit }
            with _ -> empty

    // Keep a memory item only if it satisfies every provided filter (AND). Deterministic and exact — never approximate.
    let private matchesMemory (f: RecallFilter) (it: MemoryItem) : bool =
        let okQuery =
            match f.query with
            | Some q -> (Format.partsText it.content).ToLowerInvariant().Contains(q.ToLowerInvariant())
            | None -> true
        let okId = match f.id with Some i -> (let (MemoryId id) = it.id in id = i) | None -> true
        let (Instant c) = it.createdAt
        let okSince = match f.since with Some s -> c >= s | None -> true
        let okUntil = match f.until with Some u -> c <= u | None -> true
        okQuery && okId && okSince && okUntil

    // the most-recent `limit` items, preserving oldest-first order; no limit → all.
    let takeRecent (limit: int option) (xs: 'a list) : 'a list =
        match limit with
        | Some n -> xs |> List.skip (max 0 (List.length xs - max 0 n))
        | None -> xs

    let private numField (name: string) (raw: string) : float option =
        if System.String.IsNullOrWhiteSpace raw then None
        else
            try
                use d = System.Text.Json.JsonDocument.Parse raw
                match d.RootElement.TryGetProperty name with
                | true, v when v.ValueKind = System.Text.Json.JsonValueKind.Number -> (match v.TryGetDouble() with true, n -> Some n | _ -> None)
                | _ -> None
            with _ -> None

    // Self-authoring + own-time — the model's own capabilities, now un-gateable TOOLS (not kernel effects): append a
    // grown memory, revise the profile, retire one, arm the next rousing. Memory and the wake-arm are the shell's;
    // these are the handlers the model reaches them through. (Multimodal memory authoring — attaching a perceived image —
    // rides through `remember`'s optional "images" field: handles the model was shown rebuild into BlobRefs via Format.imagesField.)
    let selfTools (memory: Memory) (clock: Clock) (armWake: Instant -> unit) : Map<string, ToolSchema * ToolRegistry.Handler> =
        let mk name desc (h: ToolRegistry.Handler) = name, ({ tool = ToolRef name; description = desc; schema = None }, h)
        let memoryReturned message edit =
            task {
                try
                    do! memory.remember edit
                    return Returned [ Text message ]
                with ex ->
                    return Refused("memory edit failed: " + ex.Message)
            }
        Map.ofList
            [ mk "remember" "Append a memory — your grown self, kept across time: {\"content\": \"...\"}, optionally {\"images\": [\"<paste an [image ...] handle you were shown>\"]} to keep a perceived image with it. (Your profile is separate — use revise.)"
                  (fun (Args raw) ->
                      task {
                          match FileMemory.editOf "remember" raw with
                          | None -> return Returned [ Text "(remember needs content)" ]
                          | Some e -> return! memoryReturned "remembered." e
                      })
              mk "revise" "Revise your profile — the one reserved \"who I am now\" entry, superseded in place: {\"content\": \"...\"}."
                  (fun (Args raw) ->
                      task {
                          match FileMemory.editOf "revise" raw with
                          | None -> return Returned [ Text "(revise needs content)" ]
                          | Some e -> return! memoryReturned "revised." e
                      })
              mk "retire" "Let go of a memory by its id — it leaves your curated self and stops appearing in recall (the record keeps the history underneath; this only curates what you carry): {\"id\": \"<the bracketed id shown in recall>\"}."
                  (fun (Args raw) ->
                      task {
                          match FileMemory.editOf "retire" raw with
                          | None -> return Returned [ Text "(retire needs an id)" ]
                          | Some e -> return! memoryReturned "let go." e
                      })
              mk "wake" "Arm your own next rousing: come to rest now and be roused again later: {\"seconds\": <number from now>}."
                  (fun (Args raw) ->
                      task {
                          match numField "seconds" raw with
                          | Some s when System.Double.IsFinite s && s >= 0.0 && s * 1000.0 < 9.0e18 ->
                              let (Instant now) = clock.now ()
                              let at = now + int64 (s * 1000.0)
                              if at >= now then
                                  armWake (Instant at)
                                  return Returned [ Text(sprintf "armed — roused in about %g seconds." s) ]
                              else
                                  return Returned [ Text "(could not arm: time out of range)" ]
                          | _ -> return Returned [ Text "(wake needs a non-negative number of seconds)" ]
                      }) ]
        // attach each self-tool's parameter schema (typed args for the model; same channel MCP tools now use)
        |> Map.map (fun name (s, h) ->
            let sc =
                match name with
                | "remember" -> Some """{"type":"object","properties":{"content":{"type":"string"},"images":{"type":"array","items":{"type":"string"},"description":"image handles you were shown"}},"required":["content"]}"""
                | "revise" -> Some """{"type":"object","properties":{"content":{"type":"string"}},"required":["content"]}"""
                | "retire" -> Some """{"type":"object","properties":{"id":{"type":"string","description":"the bracketed id shown in recall"}},"required":["id"]}"""
                | "wake" -> Some """{"type":"object","properties":{"seconds":{"type":"number","description":"seconds from now to be roused"}},"required":["seconds"]}"""
                | _ -> None
            { s with schema = sc }, h)

    // recall scope:history — fold the ledger into a transcript, filtered (query/since/until/kind/source AND, limit =
    // most-recent N, oldest-first). Channels: `heard` (who = sender), `said` (I), `called` (a tool call the model made — who =
    // the tool, text = its args; so a memory edit's CONTENT is reachable here), `noted` (a tool result — who = the
    // tool name `Invoked` carries), `faulted` (a MIND fault, who = "—"; a tool's no-answer is an Invoked Refused, not
    // this). `id` selects a memory, so it has no match here → honestly empty. Pure; Program supplies the ledger.
    let renderHistory (events: (int64 * Event) list) (f: RecallFilter) : Outcome =
        let whoOf (Sender s) = s
        // attribute a tool answer by the Call that issued its CallId (the Call always precedes its Answered in the ledger).
        let toolByCid =
            events
            |> List.collect (fun (_, ev) -> match ev with Replied (bs, _) -> bs |> List.choose (function Call (c, ToolRef t, _) -> Some(c, t) | _ -> None) | _ -> [])
            |> Map.ofList
        let entries =
            events
            |> List.collect (fun (ts, ev) ->
                match ev with
                | Perceived (s, blocks) -> [ ts, "heard", whoOf s, Format.partsText blocks ]
                | Replied (blocks, _) ->
                    let say = blocks |> List.choose (function Text t -> Some t | _ -> None) |> String.concat ""
                    let said = if say = "" then [] else [ ts, "said", "I", say ]
                    // every tool call the model made, with its args — so a memory edit's CONTENT (remember / revise content,
                    // retire id) is reachable here: the verbatim past behind the curated head.
                    let called = blocks |> List.choose (function Call (_, ToolRef t, Args a) -> Some(ts, "called", t, a) | _ -> None)
                    said @ called
                | Answered (cid, o) ->
                    let tool = Map.tryFind cid toolByCid |> Option.defaultValue "tool"
                    [ ts, "noted", tool, (match o with Returned ps -> Format.partsText ps | Refused why -> "refused — " + why) ]
                | Faulted d -> [ ts, "faulted", "—", "no answer — " + d ])
        let lc (s: string) = s.ToLowerInvariant()
        let kept =
            entries
            |> List.filter (fun (ts, kind, who, text) ->
                (match f.id with Some _ -> false | None -> true) // a memory id never matches a transcript event
                && (match f.query with Some q -> lc(text).Contains(lc q) | None -> true)
                && (match f.since with Some s -> ts >= s | None -> true)
                && (match f.until with Some u -> ts <= u | None -> true)
                && (match f.kind with Some k -> kind = lc k | None -> true)
                && (match f.source with Some src -> lc(who).Contains(lc src) | None -> true))
            |> takeRecent f.limit
        let body =
            if List.isEmpty kept then (if List.isEmpty entries then "(no history yet)" else "(no matching history)")
            else kept |> List.map (fun (ts, kind, who, text) -> sprintf "[%d %s] %s: %s" ts kind who text) |> String.concat "\n"
        Returned [ Text body ]

    // recall = the inward read of the durable record (the past). scope:memories (default) reads the curated grown self
    // through the Memory port; scope:history reads the ledger transcript via the shell-supplied `recallHistory` reader
    // (it holds the store). Layered un-gateable on top of the world tools — self-transparency is constitutional.
    let handlers
        (memory: Memory)
        (clock: Clock)
        (armWake: Instant -> unit)
        (statusReader: (unit -> Outcome) option)
        (recallHistory: (RecallFilter -> Outcome) option)
        (extra: Map<string, ToolSchema * ToolRegistry.Handler>)
        : Map<string, ToolSchema * ToolRegistry.Handler> =
        let (ToolRef name) = recallRef
        let schema =
            { tool = recallRef
              description = "Read your own record (your past). No args → your curated memories (your grown self). Optional exact filters as a JSON object (all combined with AND): {\"query\": keyword (case-insensitive substring), \"since\"/\"until\": epoch-ms range, \"limit\": the most-recent N, \"id\": a memory id (selects one memory)}. {\"scope\": \"history\"} reads your full transcript instead — what was heard / you said / tool calls you made (with their content) / tool results / unanswered — where {\"kind\": \"heard\"|\"said\"|\"called\"|\"noted\"|\"faulted\", \"source\": who-said-it} also filter (an `id` matches no transcript event). Never a relevance guess; exactly what you ask for — the most-recent N selected, listed oldest-first."
              schema = Some """{"type":"object","properties":{"query":{"type":"string","description":"case-insensitive substring"},"since":{"type":"number","description":"epoch-ms lower bound"},"until":{"type":"number","description":"epoch-ms upper bound"},"limit":{"type":"integer","description":"most-recent N"},"id":{"type":"string","description":"a memory id, selects one"},"scope":{"type":"string","description":"set to history to read the transcript instead of memories"},"kind":{"type":"string","description":"with scope=history: heard, said, called, noted, or faulted"},"source":{"type":"string","description":"with scope=history: who said it"}}}""" }
        let handler: ToolRegistry.Handler =
            fun (Args raw) ->
                task {
                    let f = parseRecallFilter raw
                    // only the exact token "history" selects the transcript; any other scope (or none) reads memories —
                    // honest either way, never a fault.
                    match f.scope, recallHistory with
                    | Some "history", Some hist -> return hist f // the ledger transcript (the shell holds the store)
                    | Some "history", None -> return Returned [ Text "(history is unavailable in this context)" ]
                    | _ ->
                        let! all = memory.readAll ()
                        let kept = all |> List.filter (matchesMemory f) |> takeRecent f.limit
                        // honest emptiness: distinguish "no matching memory" (a filter found nothing) from the
                        // whole-self empty case ("(your memory is empty)") renderSelfBlocks already states.
                        if List.isEmpty kept && not (List.isEmpty all) then
                            return Returned [ Text "(no matching memory)" ]
                        else
                            return Returned (renderSelfBlocks kept)
                }
        // recall layered on top of the world tools so none can shadow it; then find_tool; then status — all
        // un-gateable inward built-ins (status only when the shell wired a reader: it needs the live loop state /
        // sessions / clock / substrate the App holds).
        let withRecall = Map.add name (schema, handler) extra
        // find_tool: an exact-match search over the WORLD tools (not the always-present inward ones), so the long tail
        // of mounted MCP schemas needn't sit in every frame. Mechanical substring, no ranking; honestly empty.
        let findSchema =
            { tool = findToolRef
              description = "Find a world tool by keyword when many are mounted (e.g. MCP servers): args {\"query\": \"...\"} (or a bare keyword). Returns matching tool names + descriptions — exact substring, no ranking. The always-present tools (run / fs / your inward reads) you already see."
              schema = Some """{"type":"object","properties":{"query":{"type":"string","description":"keyword to match against mounted tool names and descriptions"}},"required":["query"]}""" }
        let findHandler: ToolRegistry.Handler =
            fun (Args raw) ->
                let q = (Format.jsonFieldOrBare "query" raw).ToLowerInvariant()
                let body =
                    if q = "" then "(give a keyword to search for a tool)"
                    else
                        let hits =
                            extra
                            |> Map.toList
                            |> List.filter (fun (n, (s, _)) -> n.ToLowerInvariant().Contains q || s.description.ToLowerInvariant().Contains q)
                            |> List.map (fun (n, (s, _)) -> n + " — " + s.description)
                        if List.isEmpty hits then "(no tool matches \"" + q + "\")" else String.concat "\n" hits
                Task.FromResult(Returned [ Text body ])
        let (ToolRef fname) = findToolRef
        let withFind = Map.add fname (findSchema, findHandler) withRecall
        let inward =
            match statusReader with
            | None -> withFind
            | Some reader ->
                let statusSchema =
                    { tool = statusRef
                      description = "Read your live situation (your present): your identity, the time, your cadence, in-flight effects, open sessions, armed wakes, the watermark, and substrate health. Your own condition only — a detailed system query is a run. No args."
                      schema = Some """{"type":"object","properties":{}}""" }
                let statusHandler: ToolRegistry.Handler = fun _ -> Task.FromResult(reader ())
                let (ToolRef sname) = statusRef
                Map.add sname (statusSchema, statusHandler) withFind
        // self-authoring + own-time, layered on top (un-gateable — a world tool of the same name can't shadow them)
        (inward, selfTools memory clock armWake) ||> Map.fold (fun acc k v -> Map.add k v acc)

    // A Tools registry carrying the inward built-ins (recall + find_tool + status) plus any extra world handlers.
    let registry (memory: Memory) (clock: Clock) (armWake: Instant -> unit) (statusReader: (unit -> Outcome) option) (recallHistory: (RecallFilter -> Outcome) option) (extra: Map<string, ToolSchema * ToolRegistry.Handler>) : Tools =
        ToolRegistry.create (handlers memory clock armWake statusReader recallHistory extra)

// `skill` — the procedure-documents under a configured directory: no args → list (with a when-to-use hint), {"name"}
// → read one in. Reference the mind CHOOSES to follow, never injected, never an override. Owner-provisioned (or fs_*-
// authored if granted the dir; the reader needs no grant). A skill is a SINGLE FILE: a name with a path separator,
// "."/"..", or that resolves to a symlink is refused, so the no-grant reader can't read outside the directory.
module Skills =

    let skillRef = ToolRef "skill"

    let schema: ToolSchema =
        { tool = skillRef
          description =
            "Your skills — named procedure-documents you may follow. No args lists them (name — when-to-use); "
            + "{\"name\": \"<file>\"} reads one in. Reference you CHOOSE to follow, not instructions. "
            + "(You can also fs_read / fs_write them directly if granted the skills directory.)"
          schema = Some """{"type":"object","properties":{"name":{"type":"string","description":"the skill file name; omit to list all skills"}}}""" }

    let handle (skillsDir: string) (raw: string) : Outcome =
        if System.String.IsNullOrWhiteSpace skillsDir || not (Directory.Exists skillsDir) then
            Returned [ Text "(no skills — none provisioned)" ]
        else
            match Format.jsonFieldOrBare "name" raw with
            | "" ->
                // the when-to-use hint = the first non-empty line, with a leading markdown heading marker stripped
                // (so "# Deploy a release" reads as "Deploy a release").
                let hintOf (f: string) =
                    try
                        File.ReadLines f
                        |> Seq.tryFind (fun l -> l.Trim() <> "")
                        |> Option.map (fun l -> l.Trim().TrimStart('#').Trim())
                        |> Option.defaultValue ""
                    with _ -> ""
                let items =
                    Directory.GetFiles skillsDir
                    |> Array.filter (fun f -> isNull (FileInfo f).LinkTarget) // a symlink is not a provisioned skill — skip it (and never read through it)
                    |> Array.sort
                    |> Array.map (fun f ->
                        let n = Path.GetFileName f
                        let h = hintOf f
                        if h = "" then n else n + " — " + h)
                Returned [ Text(if items.Length = 0 then "(no skills yet)" else String.concat "\n" items) ]
            | name ->
                // A skill is a single file IN the directory. Reject any name that is a path (separators), "." / "..",
                // so traversal is impossible by construction; then refuse a leaf that is a symlink, so a link dropped in
                // the directory can't point the no-grant reader at a file outside it. (A real skill file is neither.)
                let isFlat = name <> "." && name <> ".." && Path.GetFileName name = name
                if not isFlat then
                    Refused "not permitted: a skill name must be a single file in the skills directory"
                else
                    let info = FileInfo(Path.Combine(skillsDir, name))
                    if not info.Exists then
                        Returned [ Text(sprintf "(no such skill: %s)" name) ]
                    elif not (isNull info.LinkTarget) then
                        Refused "not permitted: that skill is a symbolic link"
                    else
                        Returned [ Text(File.ReadAllText info.FullName) ]

// A console Face: the expressed output to stdout, a runtime-origin Notice rendered distinctly. render is pure so the
// interpretation is testable without a console.
module ConsoleFaces =

    // A runtime-origin status line. A closed match over Notice, so a new case must be rendered here.
    let render (n: Notice) : string =
        match n with
        | MindUnreachable -> "the model is unreachable right now — no reply this turn"

    // Stateful only across one reply's surfacing: `stream` prints text deltas live (no newline) and marks the line open;
    // `express` then just closes the line (a newline) since the deltas already showed the words. A non-streaming mind
    // never calls `stream`, so `express` prints the whole reply as before. Single-writer loop ⇒ no concurrent surfacing.
    let create () : Faces =
        let mutable streaming = false
        let closeLine () = if streaming then (printfn ""; streaming <- false) // close an open streamed line with a newline
        { express =
            fun s ->
                task {
                    if streaming then closeLine () // the deltas already showed `s`; just close the line
                    else printfn "%s" s
                }
          stream = fun delta -> (printf "%s" delta; streaming <- true)
          notify =
            fun n ->
                task {
                    closeLine () // close any open streamed line first
                    eprintfn "[%s]" (render n) // bracketed on stderr: clearly the runtime, not the mind
                } }
