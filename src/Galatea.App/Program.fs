module Galatea.App.Program

open System
open System.IO
open System.Threading.Channels
open Galatea.Core
open Galatea.Runtime

/// Where this being lives on disk: the first arg, else `<cwd>/.galatea`. One directory holds her whole durable
/// self (ledger, snapshot, memory, outbox, blobs) — self-hosted, on hardware the person keeps.
let private storeDir (argv: string[]) =
    if argv.Length > 0 && not (String.IsNullOrWhiteSpace argv.[0]) then argv.[0]
    else Path.Combine(Directory.GetCurrentDirectory(), ".galatea")

/// The image media types this console face ingests (first cut: image only). `None` for anything else — the
/// producer then says so honestly rather than sending an unsupported blob.
let imageMediaType (path: string) =
    match (Path.GetExtension path).ToLowerInvariant() with
    | ".png" -> Some "image/png"
    | ".jpg"
    | ".jpeg" -> Some "image/jpeg"
    | ".gif" -> Some "image/gif"
    | ".webp" -> Some "image/webp"
    | _ -> None

/// Parse an `@image <path> [caption]` console line into (path, caption). Splits on the first space, so a path
/// with spaces isn't supported here (it then degrades honestly as a missing file). Pure.
let parseImageCommand (line: string) : string * string =
    let rest = line.Substring("@image ".Length).Trim()
    match rest.IndexOf ' ' with
    | i when i > 0 -> rest.Substring(0, i), rest.Substring(i + 1).Trim()
    | _ -> rest, ""

/// Build her mind from `galatea.config.json` if present, else the honest stub. The notice is truthful about
/// which she got — a configured provider with an unset key env falls back to the stub, and we say so.
let private buildMind (faces: Faces) (blobs: Blobs) =
    task {
        let cfgPath = Path.Combine(Directory.GetCurrentDirectory(), "galatea.config.json")
        if File.Exists cfgPath then
            let cfg = Config.load cfgPath
            match Config.activeProvider cfg |> Option.bind Config.resolveKey with
            | Some _ -> do! faces.notify { text = "mind: " + cfg.active }
            | None -> do! faces.notify { text = sprintf "mind: stub — provider '%s' is configured but its key env var is unset" cfg.active }
            return MindAdapter.fromConfig blobs cfg
        else
            do! faces.notify { text = "mind: stub — no galatea.config.json (copy galatea.config.example.json and set the key env var to let her think)" }
            return MindAdapter.stub
    }

[<EntryPoint>]
let main argv =
    let dir = storeDir argv
    let faces = ConsoleFaces.create ()
    let endingWords () =
        match Store.readSeal dir with
        | Some c when c.reason <> "" -> " Her last words: " + c.reason
        | _ -> ""

    // A sealed being is not reawakened: if she has ended, say so and exit, touching nothing of her store. First,
    // before anything.
    if Store.isSealed dir then
        (faces.notify { text = "she has ended — a sealed being is not reawakened." + endingWords () })
            .GetAwaiter()
            .GetResult()
        0
    else

    let clock = SystemClock.create ()
    // Build the embedder from the optional `embedder` config block; with none, recall degrades to recency +
    // importance. The key (if any) is read only at runtime.
    let cfgPath = Path.Combine(Directory.GetCurrentDirectory(), "galatea.config.json")
    let embedderCfg = if File.Exists cfgPath then Config.loadEmbedder cfgPath else None
    let blobs = FileBlobs.create dir // content-addressed store for perceived media
    let embedder = EmbedderAdapter.fromConfig blobs embedderCfg // multimodal: it resolves image refs via blobs
    let memory = FileMemory.createEmbedding embedder dir clock
    let tools = BuiltinTools.registry memory Map.empty // the self-read tool; more capabilities register here
    Store.init dir

    (task {
        let! mind = buildMind faces blobs
        match embedderCfg with
        | Some p ->
            do! faces.notify { text = "recall: relevance via " + p.model }
            // re-embed any memory whose embedding is missing (a prior embed failed, or a store predating the
            // embedder), so it can't stay invisible to relevance search. Idempotent, bounded.
            let! reembedded = FileMemory.backfillEmbeddings embedder dir
            if reembedded > 0 then do! faces.notify { text = sprintf "recall: re-embedded %d memories" reembedded }
        | None -> do! faces.notify { text = "recall: recency + importance (no embedder configured)" }
        let env: Env =
            { dir = dir
              mind = mind
              memory = memory
              tools = tools
              faces = faces
              clock = clock
              timeout = TimeSpan.FromSeconds 120.0
              // The standing heartbeat: a periodic Tick advances the clock; after a lull an idle Tick becomes an
              // open turn. Most Ticks are a cheap clock advance; the idle budget keeps her near-dormant.
              heartbeat = Some(TimeSpan.FromSeconds 60.0) }

        // Genesis (first wake only = no snapshot yet): seed her spine + starting self from the editable seed
        // files, self-healing a partial seed via the pure `Genesis.planSeed` (here we only do the IO). Then
        // anchor a genesis snapshot: later wakes hydrate from snapshot + Memory and the seed files are never
        // re-read, so editing them between wakes can't rewrite an existing being.
        let genesis () = State.initial (clock.now ()) (tools.catalog ())
        if Store.readSnapshot dir |> Option.isNone then
            let seedDir = Path.Combine(Directory.GetCurrentDirectory(), "seed")
            let seed, source = Genesis.loadSeed seedDir
            // empty on a genuine first wake; non-empty only when healing a genesis an earlier crash interrupted
            let! existing = memory.recall Introspect
            let present = existing.items |> List.map (fun i -> let (MemoryId id) = i.id in id) |> Set.ofList
            let toSeed, notice = Genesis.planSeed seed present
            for (id, memo) in toSeed do
                do! memory.remember id memo
            Store.writeSnapshot dir 0 (genesis ()) // the genesis watermark — the seed files are now sealed off
            do! faces.notify { text = source }
            match notice with
            | Some text -> do! faces.notify { text = text }
            | None -> ()

        // Recover the durable state, then refresh the shell-owned live inputs (tool catalog + wall clock).
        let! (wm, recovered) = Persistence.recover dir memory genesis
        let state = { recovered with catalog = tools.catalog (); now = clock.now () }
        do! faces.notify { text = sprintf "awake — %s (watermark %d). Talk to her; Ctrl-D to let her rest." dir wm }

        // stdin → inbox: each non-blank line is a Perceived stimulus. The pump only writes to the channel (the
        // loop is the single writer of State); EOF closes the inbox → clean stop.
        let inbox = Channel.CreateUnbounded<Input>()
        let who =
            let u = Environment.UserName
            PersonId(if String.IsNullOrWhiteSpace u then "you" else u)

        let pump =
            task {
                try
                    let mutable go = true
                    while go do
                        let! line = Console.In.ReadLineAsync()
                        match line with
                        | null -> go <- false // EOF (Ctrl-D / end of piped input)
                        | l when String.IsNullOrWhiteSpace l -> ()
                        | l when l.StartsWith "@image " ->
                            // share an image: the bytes hit the content-addressed store (durable) before the
                            // event, so a missing/unsupported file is reported honestly, nothing partial perceived.
                            let path, caption = parseImageCommand l
                            if not (File.Exists path) then
                                do! faces.notify { text = "no such image file: " + path }
                            else
                                match imageMediaType path with
                                | None -> do! faces.notify { text = "unsupported image type (png/jpg/gif/webp): " + path }
                                | Some mt ->
                                    let! blob = blobs.put mt (File.ReadAllBytes path)
                                    let parts = Image blob :: (if caption = "" then [] else [ Text caption ])
                                    do! inbox.Writer.WriteAsync(Perceived { source = Person who; content = parts })
                        | l -> do! inbox.Writer.WriteAsync(Perceived { source = Person who; content = [ Text l ] })
                finally
                    inbox.Writer.Complete() // EOF or a stdin fault always closes the inbox — never an orphaned loop
            }

        // The loop is the lifecycle owner; it ends on a closed inbox (EOF) or on her own `Cease`. `task{}`
        // hot-starts, so the loop runs concurrently with the pump.
        let loop = Loop.run env inbox.Reader state wm
        do! loop
        if Store.isSealed dir then
            // she ended this session: the pump is still blocked on a read; abandon it as the process exits
            // (awaiting it would hang).
            do! faces.notify { text = "she has ended." + endingWords () }
        else
            do! pump // EOF: the pump already closed the inbox; observe it, surfacing any stdin fault
            do! faces.notify { text = "she rests." }
    })
        .GetAwaiter()
        .GetResult()

    0
