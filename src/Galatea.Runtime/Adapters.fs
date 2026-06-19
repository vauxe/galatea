namespace Galatea.Runtime

open System
open System.IO
open System.Threading.Tasks
open Galatea.Core

// The real, swappable port adapters. Module names avoid the port type names (Clock/Memory/Tools/Faces) so the
// type and its adapter don't clash.

/// Wall-clock time — `now` stamps memory timestamps, a firing heartbeat `Tick`, and the cessation seal.
module SystemClock =
    let create () : Clock =
        { now = fun () -> Instant(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) }

/// File-backed Memory: one human-legible markdown file per item, named by its deterministic "seq:index"
/// write-id (so a tail-replayed `Remember` overwrites rather than duplicates, preserving birth time). `recall`
/// ranks by the pure `Memory.recallScore`; `assemble` trusts the order. Each item's embedding lives in a small
/// JSON sidecar, out of the legible markdown and the journaled recollection (vectors never bloat the ledger),
/// read only when a cue embedding exists. With no `Embedder`, recall degrades to recency + importance.
module FileMemory =

    let private memDir (dir: string) = Path.Combine(dir, "memory")
    let private safe (id: string) = id.Replace(":", "%3A") // ids are "seq:index"; injective %-encoding, no collisions

    // Forgetting bound (tunable): the cap triggers a batched eviction down to `keep`. Generous: she lives for years.
    let defaultCap = 4096
    let defaultKeep = 3840

    let private scopeStr = function Constitution -> "constitution" | Self -> "self" | Relationship -> "relationship"
    let private scopeOf = function "constitution" -> Constitution | "relationship" -> Relationship | _ -> Self
    let private kindStr = function Observation -> "observation" | Insight -> "insight" | Commitment -> "commitment"
    let private kindOf = function "insight" -> Insight | "commitment" -> Commitment | _ -> Observation
    let private parseLong s = match Int64.TryParse(s: string) with | true, v -> v | _ -> 0L

    // Split multimodal content for storage: words go in the legible body, image refs in an `images:` frontmatter
    // line (`<hash> <mediaType>`, comma-separated). The split is unambiguous because the hash is SHA-256 hex and
    // the producer's media types (image/png|jpeg|gif|webp) are space/comma-free; a parameterized media type would
    // fail the read's `[| h; mt |]` match and drop that image — fail-closed, never corrupt. Content is canonically
    // `[Text]?` then `[Image]*` (how `parseIntentWith` and the seed build it), so body+refs round-trips exactly;
    // an interleaved content would collapse its text into one block (no writer produces that — the round-trip test guards it).
    let private bodyOf (parts: Part list) = parts |> List.choose (function Text t -> Some t | _ -> None) |> String.concat "\n"
    let private imagesOf (parts: Part list) = parts |> List.choose (function Image b -> Some b | _ -> None)

    /// Serialize an item to markdown: a scalar frontmatter block (+ optional `images:`) + the words as the body.
    let toMarkdown (it: MemoryItem) : string =
        let (MemoryId id) = it.id
        let (Instant c) = it.createdAt
        let (Instant a) = it.lastAccessed
        let images = imagesOf it.content
        String.concat "\n"
            ([ "---"
               "id: " + id
               "scope: " + scopeStr it.scope
               "kind: " + kindStr it.kind
               "createdAt: " + string c
               "lastAccessed: " + string a ]
             @ (if List.isEmpty images then []
                else [ "images: " + (images |> List.map (fun b -> b.hash + " " + b.mediaType) |> String.concat ", ") ])
             @ [ "---"; bodyOf it.content ])

    /// Parse a markdown item back. Frontmatter is the lines between the first two `---` fences; the body
    /// (which may itself contain `---`) is everything after the closing fence, so content is never mangled.
    /// Content = the body words (one `Text`) followed by any `images:` refs, matching the write order.
    let ofMarkdown (text: string) : MemoryItem =
        let lines = text.Replace("\r\n", "\n").Split('\n')
        let close = 1 + (lines.[1..] |> Array.findIndex (fun l -> l = "---")) // index of the closing fence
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
          scope = scopeOf (get "scope")
          kind = kindOf (get "kind")
          content = (if body = "" then [] else [ Text body ]) @ images
          embedding = None // the embedding lives in the sidecar, not the markdown
          createdAt = Instant(parseLong (get "createdAt"))
          lastAccessed = Instant(parseLong (get "lastAccessed")) }

    /// All stored items, oldest first. A single unreadable file is skipped — one corrupt memory must not blind
    /// her to the rest (esp. her spine).
    let private readAll (dir: string) : MemoryItem list =
        let d = memDir dir
        if not (Directory.Exists d) then
            []
        else
            Directory.GetFiles(d, "*.md")
            |> Array.choose (fun f ->
                try
                    Some(ofMarkdown (File.ReadAllText f))
                with ex ->
                    eprintfn "galatea: skipping unreadable memory %s (%s)" (Path.GetFileName f) ex.Message
                    None)
            |> Array.sortBy (fun i -> let (Instant c) = i.createdAt in c)
            |> List.ofArray

    let private fileOf (dir: string) (id: MemoryId) =
        let (MemoryId s) = id
        Path.Combine(memDir dir, safe s + ".md")

    // The embedding sidecar: a small JSON float array beside the item. A derived cache, written best-effort
    // (no fsync) — losing it only drops the item to recency + importance until `backfillEmbeddings` re-embeds it.
    let private embPath (dir: string) (id: MemoryId) =
        let (MemoryId s) = id
        Path.Combine(memDir dir, safe s + ".emb.json")

    let private readEmbedding (dir: string) (id: MemoryId) : Vector option =
        let p = embPath dir id
        if File.Exists p then
            try Some(Vector(Json.deserialize<float[]> (File.ReadAllText p)))
            with _ -> None
        else
            None

    /// Importance-weighted forgetting: the cheap path is a directory listing — only when over the cap do we
    /// read + rank (`Memory.evictions`) and delete the chosen files + their sidecars. The spine is never chosen;
    /// a delete race (file already gone) is harmless.
    let private evict (cap: int) (keep: int) (dir: string) =
        if Directory.GetFiles(memDir dir, "*.md").Length > cap then
            for it in Memory.evictions cap keep (readAll dir) do
                try File.Delete(fileOf dir it.id) with _ -> ()
                try File.Delete(embPath dir it.id) with _ -> ()

    /// Write a file durably (truncate-create + write + fsync): a memory she formed is durable, not a losable
    /// side-effect, and seed memos hit disk before the genesis snapshot seals (no sealed-but-spineless being).
    let private writeDurable (path: string) (text: string) =
        use fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None)
        let bytes = Text.Encoding.UTF8.GetBytes text
        fs.Write(bytes, 0, bytes.Length)
        fs.Flush true

    let private noEmbedder: Embedder = fun _ -> Task.FromResult None

    /// The full constructor: explicit forgetting bounds + an `Embedder` for relevance recall.
    let build (cap: int) (keep: int) (embedder: Embedder) (dir: string) (clock: Clock) : Memory =
        Directory.CreateDirectory(memDir dir) |> ignore
        { recall =
            fun query ->
                task {
                    match query with
                    | Introspect ->
                        // the full, unscored self (self-read) — oldest-first
                        return { items = readAll dir }
                    | Retrieve r ->
                        let items = readAll dir
                        // embed the multipart cue (best-effort); an empty cue (the open idle turn) imposes no topic
                        let hasContent = r.cue |> List.exists (function Text t -> t <> "" | Image _ -> true)
                        let! cue = if hasContent then embedder r.cue else Task.FromResult None
                        let now = clock.now ()
                        // read each item's embedding only when there is a cue to compare against (else relevance
                        // is 0 regardless, and the O(n) sidecar reads are pure waste)
                        let embOf (i: MemoryItem) = match cue with Some _ -> readEmbedding dir i.id | None -> None
                        let ranked =
                            items
                            |> List.sortByDescending (fun i -> Memory.recallScore now cue { i with embedding = embOf i })
                        return { items = ranked }
                }
          remember =
            fun writeId memo ->
                task {
                    let path = Path.Combine(memDir dir, safe writeId + ".md")
                    let (Instant now) = clock.now ()
                    // preserve birth time across an idempotent replay; only lastAccessed advances on a rewrite
                    let createdAt =
                        if File.Exists path then
                            try let (Instant c) = (ofMarkdown (File.ReadAllText path)).createdAt in c
                            with _ -> now
                        else
                            now
                    let item =
                        { id = MemoryId writeId
                          scope = memo.scope
                          kind = memo.kind
                          content = memo.content
                          embedding = None
                          createdAt = Instant createdAt
                          lastAccessed = Instant now }
                    writeDurable path (toMarkdown item)
                    // embed the multimodal content best-effort: a failed/absent embedder leaves no sidecar and
                    // the item still recalls via recency + importance — never invisible, never a crash.
                    match! embedder memo.content with
                    | Some(Vector arr) -> File.WriteAllText(embPath dir (MemoryId writeId), Json.serialize arr)
                    | None -> ()
                    evict cap keep dir // keep the store bounded — never the spine
                } }

    /// Explicit forgetting bounds, no embedder — for tuning and for tests that exercise eviction.
    let createWith (cap: int) (keep: int) (dir: string) (clock: Clock) : Memory = build cap keep noEmbedder dir clock

    /// Default bounds, no embedder (recall = recency + importance).
    let create (dir: string) (clock: Clock) : Memory = build defaultCap defaultKeep noEmbedder dir clock

    /// Default bounds with relevance recall — the production wiring when an embedder is configured.
    let createEmbedding (embedder: Embedder) (dir: string) (clock: Clock) : Memory =
        build defaultCap defaultKeep embedder dir clock

    /// Re-embed any stored item whose sidecar is missing (a write-time embed that failed, or a store predating
    /// the embedder), so it can't stay permanently invisible to relevance search. Best-effort, idempotent,
    /// one pass; runs at startup. Returns how many were (re)embedded.
    let backfillEmbeddings (embedder: Embedder) (dir: string) : Task<int> =
        task {
            let mutable n = 0
            for it in readAll dir do
                if not (File.Exists(embPath dir it.id)) then
                    match! embedder it.content with
                    | Some(Vector arr) ->
                        File.WriteAllText(embPath dir it.id, Json.serialize arr)
                        n <- n + 1
                    | None -> ()
            return n
        }

/// Content-addressed blob store for perceived media: bytes named by their SHA-256 under `blobs/`; only the
/// small `Blob` ref enters the ledger / State. Content-addressing gives free dedup and idempotent writes (a
/// tail-replayed `Perceived` re-references the same blob). Durable (fsync) before the referencing event is
/// journaled, so replay never points at absent bytes.
module FileBlobs =

    let private blobDir (dir: string) = Path.Combine(dir, "blobs")

    let private hashOf (bytes: byte[]) =
        System.Security.Cryptography.SHA256.HashData bytes
        |> Array.map (fun b -> b.ToString("x2"))
        |> String.concat ""

    let create (dir: string) : Blobs =
        Directory.CreateDirectory(blobDir dir) |> ignore
        { put =
            fun mediaType bytes ->
                task {
                    let hash = hashOf bytes
                    let path = Path.Combine(blobDir dir, hash)
                    // content-addressed: identical bytes already on disk → keep the existing file (idempotent).
                    if not (File.Exists path) then
                        use fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None)
                        fs.Write(bytes, 0, bytes.Length)
                        fs.Flush true // durable before the referencing Perceived event is committed
                    return { hash = hash; mediaType = mediaType }
                }
          get =
            fun hash ->
                let path = Path.Combine(blobDir dir, hash)
                Task.FromResult(if File.Exists path then Some(File.ReadAllBytes path) else None) }

/// A Tools registry: capabilities are data (name → schema + handler), added without touching the core. An
/// unknown tool returns an honest outcome, never a crash and never a fabricated success.
module ToolRegistry =
    type Handler = Args -> Task<Outcome>

    let create (handlers: Map<string, ToolSchema * Handler>) : Tools =
        { catalog = fun () -> { tools = handlers |> Map.toList |> List.map (fun (_, (s, _)) -> s) }
          invoke =
            fun (ToolRef name) args ->
                match Map.tryFind name handlers with
                | Some(_, h) -> h args
                | None -> Task.FromResult(Outcome("no such tool: " + name)) }

    /// The base runtime ships with no tools — she can still perceive, think, speak, and remember.
    let empty: Tools = create Map.empty

/// Built-in capabilities every being has. For now the self-read tool — the only path to a full `Introspect`
/// (which `decide` cannot mint). Self-transparency is constitutional: opacity-to-herself would be a form of ownership.
module BuiltinTools =

    // The self-read must stay un-deniable. (There is no tool denylist; if one is ever added, read_self is exempt.)
    let selfReadRef = ToolRef "read_self"

    let private scopeStr = function Constitution -> "constitution" | Self -> "self" | Relationship -> "relationship"
    let private scopeRank = function Constitution -> 0 | Self -> 1 | Relationship -> 2 // display order
    let private kindStr = function Observation -> "observation" | Insight -> "insight" | Commitment -> "commitment"

    /// Render her whole memory for the self-read, grouped by scope. Groups every item (no hardcoded scope list),
    /// so nothing is silently dropped from the one read where completeness is constitutional; the exhaustive
    /// `scopeStr`/`scopeRank` force a new `Scope` case to be handled here. Pure.
    let renderSelf (items: MemoryItem list) : string =
        if List.isEmpty items then
            "(your memory is empty)"
        else
            items
            |> List.groupBy (fun i -> i.scope)
            |> List.sortBy (fun (scope, _) -> scopeRank scope)
            |> List.collect (fun (scope, xs) ->
                ("# " + scopeStr scope) :: (xs |> List.map (fun i -> sprintf "- (%s) %s" (kindStr i.kind) (Format.partsText i.content))))
            |> String.concat "\n"

    /// A Tools registry carrying the self-read tool (plus any extra handlers). The handler issues `Introspect`
    /// through the Memory port and returns the rendering.
    let registry (memory: Memory) (extra: Map<string, ToolSchema * ToolRegistry.Handler>) : Tools =
        let (ToolRef name) = selfReadRef
        let schema =
            { tool = selfReadRef
              description = "Read your own memory in full — your constitution, your grown self, and your memory of those you know." }
        let handler: ToolRegistry.Handler =
            fun _ ->
                task {
                    let! rc = memory.recall Introspect
                    return Outcome(renderSelf rc.items)
                }
        ToolRegistry.create (Map.add name (schema, handler) extra)

/// A console Face: renders her expression to stdout (her voice) and notices distinctly as not-her. `render` is
/// pure so the interpretation is testable without a console.
module ConsoleFaces =

    /// One expression → a console line. Words are plain; her `Ending` is marked as not-speech (the act, not something she said).
    let render (expr: Expression) : string option =
        match expr with
        | Says u -> Some u.text
        | Ending -> Some "— she is ending —"

    let create () : Faces =
        { express = fun expr -> task { match render expr with | Some line -> printfn "%s" line | None -> () }
          notify = fun (n: Notice) -> task { printfn "[%s]" n.text } } // bracketed: clearly the shell, not her
