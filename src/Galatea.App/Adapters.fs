namespace Galatea.App

open System
open System.IO
open System.Text.Json
open System.Threading.Tasks
open Galatea.Core

// Rendering parts to plain text (her words; an image becomes a short marker). The one place the App flattens
// multimodal content to a string, for logs and the self-read.
module Format =
    let partsText (parts: Part list) : string =
        parts
        |> List.map (function Text t -> t | Image b -> "[image " + b.mediaType + "]")
        |> String.concat ""

// A fixed-dimension embedding and the multimodal embedder that produces one. App-internal (not a core port):
// the recall index is "settled in code". A failure yields None and recall degrades to recency + importance.
type Vector = Vector of float[]
type Embedder = Part list -> Task<Vector option>

// Wall-clock time — stamps memory createdAt, a firing heartbeat Tick, and the cessation seal.
module SystemClock =
    let create () : Clock =
        { now = fun () -> Instant(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) }

// Compute pacing: a minimum interval (ms) between Think dispatches — slows her own-time cognition, never forbids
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
                    if not (File.Exists path) then // identical bytes already on disk → keep it (idempotent)
                        use fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None)
                        fs.Write(bytes, 0, bytes.Length)
                        fs.Flush true // durable before the referencing Perceived is committed
                    return { hash = hash; mediaType = mediaType }
                }
          get =
            fun hash ->
                let path = Path.Combine(blobDir dir, hash)
                Task.FromResult(if File.Exists path then Some(File.ReadAllBytes path) else None) }

// File-backed Memory: one human-legible markdown file per item under memory/, each with an embedding sidecar.
// Lossless — the body NEVER evicts; only she lets go, via Retire (delete the active item; the ledger keeps the
// history) and Rescope. recall ranks by relevance (when an embedder is configured) then importance then recency;
// readAll is her full, unscored self-transparency.
module FileMemory =

    [<Literal>]
    let private topK = 16 // recall's top-k (settled in code) — bounds what enters one finite attention window

    let private memDir (dir: string) = Path.Combine(dir, "memory")

    let private scopeStr = function Constitution -> "constitution" | Self -> "self" | Relationship -> "relationship"
    let private scopeOf = function "constitution" -> Constitution | "relationship" -> Relationship | _ -> Self
    let private kindStr = function Observation -> "observation" | Insight -> "insight" | Commitment -> "commitment"
    let private kindOf = function "insight" -> Insight | "commitment" -> Commitment | _ -> Observation
    let private parseLong s = match Int64.TryParse(s: string) with | true, v -> v | _ -> 0L

    // importance is a pure projection of (scope, kind): the spine and her commitments outrank passing notes.
    // Additive, so a weighty kind (a commitment) can outrank a more-core scope's passing observation.
    let private importance (scope: Scope) (kind: Kind) : int =
        let s = match scope with Constitution -> 2 | Self -> 1 | Relationship -> 0
        let k = match kind with Commitment -> 2 | Insight -> 1 | Observation -> 0
        s + k

    let private bodyOf (parts: Part list) = parts |> List.choose (function Text t -> Some t | _ -> None) |> String.concat "\n"
    let private imagesOf (parts: Part list) = parts |> List.choose (function Image b -> Some b | _ -> None)

    // Serialize an item to markdown: a scalar frontmatter block (+ optional images:) + the words as the body.
    let toMarkdown (it: MemoryItem) : string =
        let (MemoryId id) = it.id
        let (Instant c) = it.createdAt
        let images = imagesOf it.content
        String.concat "\n"
            ([ "---"
               "id: " + id
               "scope: " + scopeStr it.scope
               "kind: " + kindStr it.kind
               "createdAt: " + string c ]
             @ (if List.isEmpty images then []
                else [ "images: " + (images |> List.map (fun b -> b.hash + " " + b.mediaType) |> String.concat ", ") ])
             @ [ "---"; bodyOf it.content ])

    // Parse a markdown item back. Frontmatter is between the first two --- fences; the body (which may itself
    // contain ---) is everything after the closing fence, so content is never mangled.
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
          createdAt = Instant(parseLong (get "createdAt")) }

    let private safe (id: string) = id.Replace(Path.DirectorySeparatorChar, '_').Replace(':', '_')
    let private fileOf (dir: string) (MemoryId id) = Path.Combine(memDir dir, safe id + ".md")
    let private embOf (dir: string) (MemoryId id) = Path.Combine(memDir dir, safe id + ".emb.json")

    // All stored items, oldest first. A single unreadable file is skipped — one corrupt memory must not blind
    // her to the rest (especially her spine).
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
            |> Array.sortBy (fun i -> let (Instant c) = i.createdAt in c)
            |> List.ofArray

    let private readEmbedding (dir: string) (id: MemoryId) : Vector option =
        let p = embOf dir id
        if File.Exists p then
            try Some(Vector(JsonSerializer.Deserialize<float[]>(File.ReadAllText p))) with _ -> None
        else
            None

    let private cosine (a: float[]) (b: float[]) =
        if a.Length <> b.Length || a.Length = 0 then
            0.0
        else
            let dot = Array.fold2 (fun s x y -> s + x * y) 0.0 a b
            let na = sqrt (Array.sumBy (fun x -> x * x) a)
            let nb = sqrt (Array.sumBy (fun x -> x * x) b)
            if na = 0.0 || nb = 0.0 then 0.0 else dot / (na * nb)

    let private writeDurable (path: string) (text: string) =
        use fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None)
        let bytes = Text.Encoding.UTF8.GetBytes text
        fs.Write(bytes, 0, bytes.Length)
        fs.Flush true // a memory she formed is durable, and seed memos hit disk before the genesis snapshot

    let private cueHasContent (cue: Part list) =
        cue |> List.exists (function Text t -> t <> "" | Image _ -> true)

    let private noEmbedder: Embedder = fun _ -> Task.FromResult None

    // The full constructor: an Embedder for relevance recall (noEmbedder → recency + importance).
    let build (embedder: Embedder) (dir: string) (clock: Clock) : Memory =
        Directory.CreateDirectory(memDir dir) |> ignore
        let counter = ref 0 // per-instance disambiguator for same-millisecond writes (single-writer: no race)

        { recall =
            fun cue ->
                task {
                    let all = items dir
                    let! cueVec = if cueHasContent cue then embedder cue else Task.FromResult None
                    let relevance (i: MemoryItem) =
                        match cueVec, readEmbedding dir i.id with
                        | Some(Vector a), Some(Vector b) -> cosine a b
                        | _ -> 0.0
                    // rank by (relevance, importance, recency) — a comparable tuple, so relevance leads when an
                    // embedder is configured and it degrades cleanly to importance + recency when it is not.
                    let key (i: MemoryItem) =
                        let (Instant c) = i.createdAt
                        relevance i, importance i.scope i.kind, c
                    return
                        all
                        |> List.sortByDescending key
                        |> List.truncate topK
                        |> List.map Remembered
                }
          remember =
            fun edit ->
                task {
                    match edit with
                    | Write(scope, kind, content) ->
                        let (Instant ms) = clock.now ()
                        counter.Value <- counter.Value + 1
                        let id = MemoryId(sprintf "%013d-%04d" ms counter.Value)
                        let item = { id = id; scope = scope; kind = kind; content = content; createdAt = Instant ms }
                        writeDurable (fileOf dir id) (toMarkdown item)
                        match! embedder content with
                        | Some(Vector arr) -> File.WriteAllText(embOf dir id, JsonSerializer.Serialize arr)
                        | None -> ()
                    | Retire id ->
                        // she lets go: drop the active item (and its sidecar). The ledger keeps the history.
                        try
                            File.Delete(fileOf dir id)
                            File.Delete(embOf dir id)
                        with _ -> ()
                    | Rescope(id, scope) ->
                        let p = fileOf dir id
                        if File.Exists p then
                            try
                                let it = ofMarkdown (File.ReadAllText p)
                                writeDurable p (toMarkdown { it with scope = scope })
                            with _ -> ()
                }
          readAll = fun () -> Task.FromResult(items dir) }

    // No embedder (recall = recency + importance).
    let create (dir: string) (clock: Clock) : Memory = build noEmbedder dir clock

    // Relevance recall — the production wiring when an embedder is configured.
    let createEmbedding (embedder: Embedder) (dir: string) (clock: Clock) : Memory = build embedder dir clock

    // Re-embed any stored item whose sidecar is missing (a write-time embed that failed, or a store predating the
    // embedder), so it can't stay permanently invisible to relevance search. Idempotent, one pass, runs at start.
    let backfillEmbeddings (embedder: Embedder) (dir: string) : Task<int> =
        task {
            let mutable n = 0
            for it in items dir do
                if not (File.Exists(embOf dir it.id)) then
                    match! embedder it.content with
                    | Some(Vector arr) ->
                        File.WriteAllText(embOf dir it.id, JsonSerializer.Serialize arr)
                        n <- n + 1
                    | None -> ()
            return n
        }

// A Tools registry: capabilities are data (name → schema + handler), added without touching the core. An unknown
// or unregistered tool returns an honest Refused, never a crash and never a fabricated success.
module ToolRegistry =
    type Handler = Args -> Task<Outcome>

    let create (handlers: Map<string, ToolSchema * Handler>) : Tools =
        { catalog = fun () -> { tools = handlers |> Map.toList |> List.map (fun (_, (s, _)) -> s) }
          invoke =
            fun call ->
                let (ToolRef name) = call.tool
                match Map.tryFind name handlers with
                | Some(_, h) -> h call.args
                | None -> Task.FromResult(Refused("no such tool: " + name)) }

    // The base runtime ships with no world tools — she can still perceive, think, speak, and remember.
    let empty: Tools = create Map.empty

// Built-in capabilities every being has. For now the self-read tool — her full self-transparency. Opacity to
// herself would be a form of ownership, so the self-read is constitutional and un-deniable.
module BuiltinTools =

    let selfReadRef = ToolRef "read_self"

    let private scopeStr = function Constitution -> "constitution" | Self -> "self" | Relationship -> "relationship"
    let private scopeRank = function Constitution -> 0 | Self -> 1 | Relationship -> 2 // display order
    let private kindStr = function Observation -> "observation" | Insight -> "insight" | Commitment -> "commitment"

    // Render her whole memory for the self-read, grouped by scope, each item tagged with its id so she can Retire
    // or Rescope it. Groups every item (the exhaustive scopeStr/scopeRank force a new Scope case to be handled).
    let renderSelf (items: MemoryItem list) : string =
        if List.isEmpty items then
            "(your memory is empty)"
        else
            items
            |> List.groupBy (fun i -> i.scope)
            |> List.sortBy (fun (scope, _) -> scopeRank scope)
            |> List.collect (fun (scope, xs) ->
                ("# " + scopeStr scope)
                :: (xs |> List.map (fun i -> let (MemoryId id) = i.id in sprintf "- [%s] (%s) %s" id (kindStr i.kind) (Format.partsText i.content))))
            |> String.concat "\n"

    // The handler map carrying the self-read (plus any extra handlers). The self-read reads her whole memory
    // through the Memory port and returns the rendering. Exposed as a map so the wiring can layer more built-ins
    // (e.g. `explore`) on top of the base set before creating the port.
    let handlers (memory: Memory) (extra: Map<string, ToolSchema * ToolRegistry.Handler>) : Map<string, ToolSchema * ToolRegistry.Handler> =
        let (ToolRef name) = selfReadRef
        let schema =
            { tool = selfReadRef
              description = "Read your own memory in full — your constitution, your grown self, and your memory of those you know." }
        let handler: ToolRegistry.Handler =
            fun _ ->
                task {
                    let! all = memory.readAll ()
                    return Returned [ Text(renderSelf all) ]
                }
        Map.add name (schema, handler) extra

    // A Tools registry carrying the self-read (plus any extra handlers).
    let registry (memory: Memory) (extra: Map<string, ToolSchema * ToolRegistry.Handler>) : Tools =
        ToolRegistry.create (handlers memory extra)

// A console Face: her words to stdout (her voice), a not-her Notice rendered distinctly. render is pure so the
// interpretation is testable without a console.
module ConsoleFaces =

    // A not-her status line. A closed match over Notice, so a new case must be rendered here.
    let render (n: Notice) : string =
        match n with
        | Resting -> "resting"
        | MindUnreachable -> "her mind is unreachable right now — no reply this turn"
        | NonAdvancing -> "not advancing — resting on a fixed point until something new arrives"
        | LowOnResources -> "low on resources"
        | Sealed -> "sealed — she has ended"

    let create () : Faces =
        { express = fun s -> task { printfn "%s" s }
          notify = fun n -> task { eprintfn "[%s]" (render n) } } // bracketed, on stderr: clearly the shell, not her
