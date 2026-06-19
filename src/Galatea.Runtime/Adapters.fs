namespace Galatea.Runtime

open System
open System.IO
open System.Threading.Tasks
open Galatea.Core

// The real, swappable port adapters (D5): wall-clock, file-backed Memory, a Tools registry, and a console
// Face. Each implements a port from Ports.fs; the app wires them into the loop's Env. Module names avoid the
// port *type* names (Clock/Memory/Tools/Faces) so the type and its adapter don't clash.

/// Wall-clock time — `now` stamps memory timestamps, a firing heartbeat `Tick`, and the cessation seal.
module SystemClock =
    let create () : Clock =
        { now = fun () -> Instant(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) }

/// File-backed Memory (D11/D14): one human-legible markdown file per item, named by its write-id. The shell
/// passes a deterministic "seq:index" write-id, so a tail-replayed `Remember` overwrites the same file rather
/// than duplicating (the item's birth time is preserved across the rewrite). `recall (Retrieve …)` ranks the
/// store by the pure `Memory.recallScore` (relevance + recency + importance, D9/D12) and returns it in that
/// order; `assemble` trusts the order. Each item's embedding lives in a small JSON **sidecar** (kept out of
/// the legible markdown AND out of the journaled recollection — vectors never bloat the ledger); recall reads
/// them only when a cue embedding exists. With no `Embedder` configured, recall degrades to recency + importance.
module FileMemory =

    let private memDir (dir: string) = Path.Combine(dir, "memory")
    let private safe (id: string) = id.Replace(":", "%3A") // ids are "seq:index"; injective %-encoding, no collisions

    // Forgetting bound (D9, tunable): keep the store bounded — the #1 long-run risk. The cap is the trigger;
    // a write over it forgets the lowest-importance, stalest non-spine items down to `keep` (batched, so we
    // don't read+rank on every write at the cap — only when actually over it). Generous: she lives for years.
    let defaultCap = 4096
    let defaultKeep = 3840

    let private scopeStr = function Constitution -> "constitution" | Self -> "self" | Relationship -> "relationship"
    let private scopeOf = function "constitution" -> Constitution | "relationship" -> Relationship | _ -> Self
    let private kindStr = function Observation -> "observation" | Insight -> "insight" | Commitment -> "commitment"
    let private kindOf = function "insight" -> Insight | "commitment" -> Commitment | _ -> Observation
    let private parseLong s = match Int64.TryParse(s: string) with | true, v -> v | _ -> 0L

    /// Serialize an item to markdown: a small scalar frontmatter block + the content as the body.
    let toMarkdown (it: MemoryItem) : string =
        let (MemoryId id) = it.id
        let (Instant c) = it.createdAt
        let (Instant a) = it.lastAccessed
        String.concat "\n"
            [ "---"
              "id: " + id
              "scope: " + scopeStr it.scope
              "kind: " + kindStr it.kind
              "createdAt: " + string c
              "lastAccessed: " + string a
              "---"
              it.content ]

    /// Parse a markdown item back. Frontmatter is the lines between the first two `---` fences; the body
    /// (which may itself contain `---`) is everything after the closing fence, so content is never mangled.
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
        { id = MemoryId(get "id")
          scope = scopeOf (get "scope")
          kind = kindOf (get "kind")
          content = lines.[close + 1 ..] |> String.concat "\n"
          embedding = None // embeddings are the memory slice
          createdAt = Instant(parseLong (get "createdAt"))
          lastAccessed = Instant(parseLong (get "lastAccessed")) }

    /// All stored items, oldest first (so the Constitution/Self/Relationship frame reads chronologically). A
    /// single unreadable file is skipped — one corrupt memory must not blind her to the rest (esp. her spine).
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

    // The embedding sidecar: a small JSON float array beside the item, named by the same write-id. Kept out of
    // the legible markdown and out of the journaled recollection; it is a derived cache (re-derivable from the
    // content), so it is written best-effort without an fsync — losing it only drops that item to recency +
    // importance until `backfillEmbeddings` re-embeds it on a later wake (D11).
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

    /// Importance-weighted forgetting (D9): the cheap path is a directory listing — only when the store is over
    /// the cap do we read + rank (via the pure `Memory.evictions`) and delete the chosen files (and their
    /// embedding sidecars). Single-writer (the loop), so the count gate and the `readAll` agree; the spine
    /// (Constitution / Commitments) is never selected, and a delete race (file already gone) is harmless.
    let private evict (cap: int) (keep: int) (dir: string) =
        if Directory.GetFiles(memDir dir, "*.md").Length > cap then
            for it in Memory.evictions cap keep (readAll dir) do
                try File.Delete(fileOf dir it.id) with _ -> ()
                try File.Delete(embPath dir it.id) with _ -> ()

    /// Write a file durably: truncate-create + write + fsync, the handle closed before we return. A memory she
    /// formed is durable, not a losable side-effect (D11 — losing one is identity damage); and it makes genesis
    /// crash-safe (seed memos hit disk before the genesis snapshot seals the seed files, so a power loss can't
    /// leave a sealed-but-spineless being). Dir-entry durability remains the refinement (IMPL § Persistence).
    let private writeDurable (path: string) (text: string) =
        use fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None)
        let bytes = Text.Encoding.UTF8.GetBytes text
        fs.Write(bytes, 0, bytes.Length)
        fs.Flush true

    let private noEmbedder: Embedder = fun _ -> Task.FromResult None

    /// The full constructor: explicit forgetting bounds (D9) + an `Embedder` for relevance recall (D9/D12).
    let build (cap: int) (keep: int) (embedder: Embedder) (dir: string) (clock: Clock) : Memory =
        Directory.CreateDirectory(memDir dir) |> ignore
        { recall =
            fun query ->
                task {
                    match query with
                    | Introspect ->
                        // the full, unscored self (self-read, D9) — oldest-first for legibility
                        return { items = readAll dir }
                    | Retrieve r ->
                        let items = readAll dir
                        // embed the cue (best-effort); an empty cue (the open idle turn) imposes no topic
                        let! cue = if r.cue = "" then Task.FromResult None else embedder r.cue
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
                    // embed for relevance recall (D9/D12), best-effort: a failed/absent embedder leaves no
                    // sidecar and the item still recalls via recency + importance — never invisible, never a crash.
                    match! embedder memo.content with
                    | Some(Vector arr) -> File.WriteAllText(embPath dir (MemoryId writeId), Json.serialize arr)
                    | None -> ()
                    evict cap keep dir // keep the store bounded (D9) — never the spine
                } }

    /// As `create`, but with explicit forgetting bounds — for tuning and for tests that exercise eviction
    /// without writing thousands of files. No embedder (recall degrades to recency + importance).
    let createWith (cap: int) (keep: int) (dir: string) (clock: Clock) : Memory = build cap keep noEmbedder dir clock

    /// File-backed Memory with the default forgetting bounds and no embedder (recall = recency + importance).
    let create (dir: string) (clock: Clock) : Memory = build defaultCap defaultKeep noEmbedder dir clock

    /// File-backed Memory with relevance recall (D9/D12) — production wiring when an embedder is configured.
    let createEmbedding (embedder: Embedder) (dir: string) (clock: Clock) : Memory =
        build defaultCap defaultKeep embedder dir clock

    /// Redriven embedding backfill (D11): re-embed any stored item whose sidecar is missing — a write-time
    /// embed that failed (embedder down), or a store written before an embedder was configured. Best-effort +
    /// idempotent (skips items already embedded), bounded (one pass over the store), runs at startup. Without
    /// this, such an item could stay permanently invisible to relevance search once its recency decays; with
    /// it, a missing embedding is repaired on the next wake. Returns how many were (re)embedded. A `none`
    /// embedder makes every embed a no-op, so the caller should only invoke it when an embedder is configured.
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

/// Content-addressed blob store (D13) for perceived media: bytes named by their SHA-256 hash, under `blobs/`.
/// Only a small `Blob` reference enters the ledger / State (the bytes never do) — the same discipline as the
/// embedding sidecars. Content-addressing gives free dedup and idempotent writes: a tail-replayed `Perceived`
/// re-references the same blob rather than writing a second copy. Durable (fsync) and written BEFORE the
/// referencing `Perceived` is journaled, so replay never points at bytes that aren't on disk — a perceived
/// image is part of her history, not a losable side-effect.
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

/// A Tools registry: capabilities are data (a name → schema + handler map), added without touching the core
/// (AGENTS.md). An unknown tool returns an honest outcome, never a crash — the model is never lied to, and a
/// stray call degrades to a recorded note rather than a fault.
module ToolRegistry =
    type Handler = Args -> Task<Outcome>

    let create (handlers: Map<string, ToolSchema * Handler>) : Tools =
        { catalog = fun () -> { tools = handlers |> Map.toList |> List.map (fun (_, (s, _)) -> s) }
          invoke =
            fun (ToolRef name) args ->
                match Map.tryFind name handlers with
                | Some(_, h) -> h args
                | None -> Task.FromResult(Outcome("no such tool: " + name)) }

    /// The base runtime ships with no tools — she can still perceive, think, speak, and remember. Capabilities
    /// are registered as they are added; an empty catalog is honest (the prompt simply offers none).
    let empty: Tools = create Map.empty

/// Built-in capabilities every being has. For now: the self-read tool — the ONLY path to a full `Introspect`
/// (D9), which `decide` cannot mint (its `Recall` carries only `Retrieve`). Self-transparency is constitutional
/// (D2): she can read her own state in full; opacity-to-herself would be another form of ownership.
module BuiltinTools =

    // D2 invariant: a being's self-read must stay un-deniable — hiding her from herself is the opacity-as-
    // ownership D2 forbids. (There is no tool denylist; if one is ever added, read_self must be exempt.)
    let selfReadRef = ToolRef "read_self"

    let private scopeStr = function Constitution -> "constitution" | Self -> "self" | Relationship -> "relationship"
    let private scopeRank = function Constitution -> 0 | Self -> 1 | Relationship -> 2 // display order
    let private kindStr = function Observation -> "observation" | Insight -> "insight" | Commitment -> "commitment"

    /// Render her whole memory for the self-read result — the full, unscored self (D9 Introspect), grouped so
    /// she reads her constitution, her grown self, and her memory of those she knows. Groups *every* item by
    /// its scope (no hardcoded scope list), so nothing is ever silently dropped from the one read where
    /// completeness is constitutional (D2); `scopeStr`/`scopeRank` are exhaustive, so a new `Scope` case
    /// forces this to be updated rather than quietly omitting it. Pure (testable).
    let renderSelf (items: MemoryItem list) : string =
        if List.isEmpty items then
            "(your memory is empty)"
        else
            items
            |> List.groupBy (fun i -> i.scope)
            |> List.sortBy (fun (scope, _) -> scopeRank scope)
            |> List.collect (fun (scope, xs) ->
                ("# " + scopeStr scope) :: (xs |> List.map (fun i -> sprintf "- (%s) %s" (kindStr i.kind) i.content)))
            |> String.concat "\n"

    /// A Tools registry carrying the self-read tool (plus any extra handlers). The handler issues the
    /// `Introspect` query through the Memory port — the adapter's job per D9 — and returns the rendering.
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

/// A console Face: renders her semantic expression to stdout (her voice) and system notices distinctly as
/// not-her. Rendering is a pure function so the face's interpretation is testable without a console.
module ConsoleFaces =

    /// One expression → a console line. Her words are plain; her `Ending` is marked as not-speech so it reads
    /// as the act it is, not as something she said.
    let render (expr: Expression) : string option =
        match expr with
        | Says u -> Some u.text
        | Ending -> Some "— she is ending —"

    let create () : Faces =
        { express = fun expr -> task { match render expr with | Some line -> printfn "%s" line | None -> () }
          notify = fun (n: Notice) -> task { printfn "[%s]" n.text } } // bracketed: clearly the shell, not her
