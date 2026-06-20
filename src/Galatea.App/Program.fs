module Galatea.App.Program

open System
open System.IO
open System.Threading.Channels
open Galatea.Core
open Galatea.Runtime

// Where this being lives on disk: the first arg, else <cwd>/.galatea. One directory holds her whole durable self
// (ledger, snapshot, memory, outbox, blobs) — self-hosted, on hardware the person keeps.
let private storeDir (argv: string[]) =
    if argv.Length > 0 && not (String.IsNullOrWhiteSpace argv.[0]) then argv.[0]
    else Path.Combine(Directory.GetCurrentDirectory(), ".galatea")

// The image media types this console face ingests. None for anything else — the producer then says so honestly.
let imageMediaType (path: string) =
    match (Path.GetExtension path).ToLowerInvariant() with
    | ".png" -> Some "image/png"
    | ".jpg" | ".jpeg" -> Some "image/jpeg"
    | ".gif" -> Some "image/gif"
    | ".webp" -> Some "image/webp"
    | _ -> None

// Parse an `@image <path> [caption]` console line into (path, caption). Splits on the first space. Pure.
let parseImageCommand (line: string) : string * string =
    let rest = line.Substring("@image ".Length).Trim()
    match rest.IndexOf ' ' with
    | i when i > 0 -> rest.Substring(0, i), rest.Substring(i + 1).Trim()
    | _ -> rest, ""

// Operational logging is the shell's, not hers: stderr, so her voice (stdout) stays clean.
let private log (msg: string) = eprintfn "galatea: %s" msg

[<EntryPoint>]
let main argv =
    let dir = storeDir argv
    let cwd = Directory.GetCurrentDirectory()
    let cfgPath = Path.Combine(cwd, "galatea.config.json")
    let endingWords () =
        match Store.readSeal dir with
        | Some c when c.reason <> "" -> " Her last words: " + c.reason
        | _ -> ""

    // A sealed being is not reawakened: if she has ended, say so and exit, touching nothing of her store.
    if Store.isSealed dir then
        log ("she has ended — a sealed being is not reawakened." + endingWords ())
        0
    else

    let clock = SystemClock.create ()
    let blobs = FileBlobs.create dir
    let embedderCfg = if File.Exists cfgPath then Config.loadEmbedder cfgPath else None
    let embedder = EmbedderAdapter.fromConfig blobs embedderCfg
    let memory = FileMemory.createEmbedding embedder dir clock
    let faces = ConsoleFaces.create ()
    let paceMs = if File.Exists cfgPath then Config.loadPaceMs cfgPath else 0L
    let budget: Budget = { chars = 24000 } // the working attention window assemble trims to (not a cap on her reach)
    Store.init dir

    // Her mind (built before tools so `explore` can give each parallel strand her model).
    let mind =
        if File.Exists cfgPath then
            let cfg = Config.load cfgPath
            let known = [ "openai"; "anthropic" ] |> List.contains cfg.active
            match Config.activeProvider cfg |> Option.bind Config.resolveKey with
            | Some _ when known -> log ("mind — " + cfg.active)
            | Some _ -> log (sprintf "mind — stub (provider '%s' is configured with a key but is not a recognized provider)" cfg.active)
            | None -> log (sprintf "mind — stub (provider '%s' is configured but its key env var is unset)" cfg.active)
            MindAdapter.fromConfig blobs cfg
        else
            log "mind — stub (no galatea.config.json; copy galatea.config.example.json and set the key env var to let her think)"
            MindAdapter.stub

    // The self-read tool (constitutional) + any world tools the owner provisioned in galatea.config.json's `tools`
    // (default none — she reaches nothing in the world until granted) + `explore` (parallel strands of herself).
    // explore is given the BASE tool set (without explore), so a strand can't spawn strands without bound.
    let grants = if File.Exists cfgPath then Config.loadTools cfgPath else []
    let provisioned, toolWarnings = WorldTools.provision dir blobs (grants |> List.filter (fun g -> g.kind <> "mcp"))
    for w in toolWarnings do log w

    // Mount any MCP servers (blocking at startup: spawn + initialize + tools/list, under a deadline so a broken
    // server can't hang her wake; a failed mount kills its process and costs only that server). Their tools join
    // the catalog as data — covering the open universe of MCP tools (and other agents) with no core change.
    let mcpClients = ResizeArray<Mcp.Client>()
    let mcpEntries =
        grants
        |> List.filter (fun g -> g.kind = "mcp" && g.command <> "")
        |> List.collect (fun g ->
            let prefix = if g.prefix <> "" then g.prefix else "mcp"
            // mount owns its 30s deadline + cleanup; None on timeout/failure (process already killed, nothing leaked).
            match (Mcp.mount blobs prefix (TimeSpan.FromSeconds 30.0) (Mcp.stdioTransport g.command g.commandArgs)).Result with
            | Some(es, c) ->
                mcpClients.Add c
                log (sprintf "mcp — mounted %d tools from '%s' (prefix %s)" (List.length es) g.command prefix)
                es
            | None ->
                log (sprintf "mcp — failed to mount '%s' (timed out or errored)" g.command)
                [])

    // Merge world tools, first-wins on a name collision (two MCP servers sharing a prefix can't silently shadow);
    // built-ins (self-read) and `explore` are layered on top, so a world tool can never shadow them.
    let worldEntries =
        (provisioned, mcpEntries)
        ||> List.fold (fun m (k, v) ->
            if Map.containsKey k m then
                (log (sprintf "tool '%s' already provisioned — keeping the first" k)
                 m)
            else
                Map.add k v m)
    let baseMap = BuiltinTools.handlers memory worldEntries
    let baseTools = ToolRegistry.create baseMap
    let exploreHandler = WorldTools.explore mind memory baseTools budget 6 // ≤6 think-steps per strand bounds the cost
    let tools = ToolRegistry.create (Map.add "explore" (WorldTools.exploreSchema, exploreHandler) baseMap)
    let worldCount = Map.count provisioned + List.length mcpEntries
    if worldCount > 0 then
        log (sprintf "tools — %d world tools available" worldCount)

    let env: Env =
        { dir = dir
          mind = mind
          memory = memory
          tools = tools
          faces = faces
          clock = clock
          budget = budget
          recentBound = 64           // how many recent moments to carry as the volatile tail
          noSeize = 6                // rest only after this many byte-identical sustained thoughts (a fixed point)
          timeout = TimeSpan.FromSeconds 120.0
          pace = Pace.minInterval clock paceMs // compute pacing: slows her own-time cognition, never forbids it
          heartbeat = Some(TimeSpan.FromSeconds 60.0) } // her own time: an idle Tick becomes an open occasion

    let genesis () = State.initial (clock.now ())

    (task {
        match embedderCfg with
        | Some p ->
            log ("recall — relevance via " + p.model)
            let! reembedded = FileMemory.backfillEmbeddings embedder dir
            if reembedded > 0 then log (sprintf "recall — re-embedded %d memories" reembedded)
        | None -> log "recall — recency + importance (no embedder configured)"

        // Genesis (first wake only = no snapshot yet): if Memory is empty, seed her spine + starting self from the
        // editable seed files (constitution required — loadSeed fails loud if absent), then anchor a genesis
        // snapshot so later wakes hydrate from snapshot + Memory and the seed files are never re-read.
        if Store.readSnapshot dir |> Option.isNone then
            let seedDir = Path.Combine(cwd, "seed")
            let! existing = memory.readAll ()
            if List.isEmpty existing then
                let seed, source = Genesis.loadSeed seedDir
                for (scope, kind, content) in seed do
                    do! memory.remember (Write(scope, kind, content))
                log (sprintf "%s — seeded %d entries" source (List.length seed))
            Store.writeSnapshot dir 0 (genesis ()) // the genesis watermark — the seed files are now sealed off

        // Recover the durable state, refreshing the shell-owned clock.
        let wm, recovered = Persistence.recover dir genesis
        let state = { recovered with now = clock.now () }
        log (sprintf "awake — %s (watermark %d). Talk to her; Ctrl-D to let her rest." dir wm)

        // stdin → inbox on a DEDICATED background thread with SYNCHRONOUS reads. Console.In.ReadLineAsync buffers
        // until EOF (an interactive line wouldn't be seen until Ctrl-D); blocking Console.ReadLine returns per line.
        // The channel is unbounded (TryWrite always succeeds), and the loop stays the single writer of State.
        let inbox = Channel.CreateUnbounded<Message>()
        let who =
            let u = Environment.UserName
            PersonId(if String.IsNullOrWhiteSpace u then "you" else u)

        let readLoop () =
            try
                let mutable go = true
                while go do
                    match Console.ReadLine() with
                    | null -> go <- false // EOF (Ctrl-D / end of piped input)
                    | l when String.IsNullOrWhiteSpace l -> ()
                    | l when l.StartsWith "@image " ->
                        let path, caption = parseImageCommand l
                        if not (File.Exists path) then
                            log ("no such image file: " + path)
                        else
                            match imageMediaType path with
                            | None -> log ("unsupported image type (png/jpg/gif/webp): " + path)
                            | Some mt ->
                                let blob = (blobs.put mt (File.ReadAllBytes path)).GetAwaiter().GetResult() // durable before the event
                                let parts = Image blob :: (if caption = "" then [] else [ Text caption ])
                                inbox.Writer.TryWrite { source = Person who; content = parts } |> ignore
                    | l -> inbox.Writer.TryWrite { source = Person who; content = [ Text l ] } |> ignore
            with ex -> log ("input fault: " + ex.Message) // a genuine stdin I/O error (clean EOF is the null path above)
            inbox.Writer.Complete() // EOF or a stdin fault always closes the inbox — never an orphaned loop

        // a background thread, so a blocking read can never keep the process alive after she ceases.
        System.Threading.Thread(System.Threading.ThreadStart readLoop, IsBackground = true).Start()

        // The loop is the lifecycle owner; it ends on a closed inbox (EOF) or on her own Cease.
        let loop = Loop.run env inbox.Reader state wm
        do! loop
        for c in mcpClients do c.dispose () // kill the mounted MCP server processes — they don't outlive her
        if Store.isSealed dir then log ("she has ended." + endingWords ())
        else log "she rests." // EOF closed the inbox (via the read thread), which ended the loop
    })
        .GetAwaiter()
        .GetResult()

    0
