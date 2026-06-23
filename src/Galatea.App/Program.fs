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

    let clock = SystemClock.create ()
    let blobs = FileBlobs.create dir
    let memory = FileMemory.create dir clock
    let faces = ConsoleFaces.create ()
    let paceMs = if File.Exists cfgPath then Config.loadPaceMs cfgPath else 0L
    let budget: Budget = { chars = 24000 } // the working attention window assemble trims to (not a cap on her reach)
    Store.init dir

    // Single-writer store lock: one process per store. Held for the whole run; the OS releases it on exit/crash.
    let storeLock =
        match Store.acquireLock dir with
        | Some l -> l
        | None ->
            log (sprintf "another process already holds the store %s — refusing to run (one being per store)" dir)
            exit 1

    // Read the mind config ONCE and resolve the stub-vs-provider decision once: (cfg, is-a-recognized-provider,
    // has-a-resolvable-key). Both the mind adapter and the `status` model label derive from this — no second parse.
    let resolvedMind =
        if File.Exists cfgPath then
            let cfg = Config.load cfgPath
            Some(cfg, [ "openai"; "anthropic" ] |> List.contains cfg.active, Config.activeProvider cfg |> Option.bind Config.resolveKey |> Option.isSome)
        else
            None

    let mind =
        match resolvedMind with
        | Some(cfg, known, keyed) ->
            (if keyed && known then log ("mind — " + cfg.active)
             elif keyed then log (sprintf "mind — stub (provider '%s' is configured with a key but is not a recognized provider)" cfg.active)
             else log (sprintf "mind — stub (provider '%s' is configured but its key env var is unset)" cfg.active))
            MindAdapter.fromConfig blobs clock cfg
        | None ->
            log "mind — stub (no galatea.config.json; copy galatea.config.example.json and set the key env var to let her think)"
            MindAdapter.stub

    // The self-read tool (constitutional) + any world tools the owner provisioned in galatea.config.json's `tools`
    // (default none — she reaches nothing in the world until granted).
    let grants = if File.Exists cfgPath then Config.loadTools cfgPath else []
    let skillsDir = if File.Exists cfgPath then Config.loadSkillsDir cfgPath else "" // her procedure-documents live here ("" = none)
    let provisioned, toolWarnings = WorldTools.provision dir blobs (grants |> List.filter (fun g -> g.kind <> "mcp"))
    for w in toolWarnings do log w

    // shell tunables, shared by the loop Env and the spawn-child Env (a child runs under the same bounds). Defined
    // before the MCP mount so a mounted client's per-call eviction deadline can match the loop's per-port deadline.
    let recentBound, noSeize, thinkTimeout = 64, 6, TimeSpan.FromSeconds 120.0

    // Mount any MCP servers (blocking at startup: spawn + initialize + tools/list, under a deadline so a broken
    // server can't hang her wake; a failed mount kills its process and costs only that server). Their tools join
    // the catalog as data — covering the open universe of MCP tools (and other agents) with no core change.
    let mcpClients = ResizeArray<Mcp.Client>()
    let mcpEntries =
        grants
        |> List.filter (fun g -> g.kind = "mcp" && g.command <> "")
        |> List.collect (fun g ->
            let prefix = if g.prefix <> "" then g.prefix else "mcp"
            // `command` doubles as the endpoint: an http(s):// value mounts over the HTTP (Streamable) transport; any
            // other value is a stdio command to spawn. (Owner-configured and trusted either way.)
            let isHttp = g.command.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || g.command.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            let transport = if isHttp then Mcp.httpTransport g.command else Mcp.stdioTransport g.command g.commandArgs
            // mount owns its 30s handshake deadline + cleanup; per-CALL eviction uses the loop's per-port deadline so a
            // stuck tool call can't orphan a pending entry. None on timeout/failure (process already killed, nothing leaked).
            match (Mcp.mount blobs prefix (TimeSpan.FromSeconds 30.0) thinkTimeout transport).Result with
            | Some(es, c) ->
                mcpClients.Add c
                log (sprintf "mcp — mounted %d tools from '%s' (prefix %s)" (List.length es) g.command prefix)
                // Symmetric honesty with `run`: a mounted server is an external process with this process's full
                // privileges and can reach her store; its results are untrusted input. Mount only servers you trust.
                log (sprintf "mcp — '%s' runs UNCONFINED (full process privileges, can reach her store) and its results are untrusted input; mount only servers you trust" g.command)
                es
            | None ->
                log (sprintf "mcp — failed to mount '%s' (timed out or errored)" g.command)
                [])

    // Merge world tools, first-wins on a name collision (two MCP servers sharing a prefix can't silently shadow);
    // the self-read built-in is layered on top, so a world tool can never shadow it.
    let worldEntries =
        (provisioned, mcpEntries)
        ||> List.fold (fun m (k, v) ->
            if Map.containsKey k m then
                (log (sprintf "tool '%s' already provisioned — keeping the first" k)
                 m)
            else
                Map.add k v m)
    // spawn is always available — her delegation capability (a fresh child instance of her body). `spawnWorld` lets a
    // child be built with the same world tools (incl. spawn → recursion), broken out of the registry cycle via a ref;
    // wired to the final world map just below.
    let spawnWorld: Map<string, ToolSchema * ToolRegistry.Handler> ref = ref Map.empty
    let spawnDeps: Spawn.Deps =
        { mind = mind; clock = clock; budget = budget; recentBound = recentBound; noSeize = noSeize; timeout = thinkTimeout; world = spawnWorld }
    let worldEntries = Map.add "spawn" (Spawn.schema, Spawn.handler spawnDeps) worldEntries

    // `skill` — her procedure-documents under the configured skills directory (the logic lives in Skills.handle, pure
    // over the filesystem). Registered only when a skills dir is configured (else it would be honest noise in the
    // catalog). It needs no fs grant; she may also fs_read / fs_write the files directly if granted the directory.
    let skillHandler: ToolRegistry.Handler = fun (Args raw) -> task { return Skills.handle skillsDir raw }
    let worldEntries = if skillsDir <> "" then Map.add "skill" (Skills.schema, skillHandler) worldEntries else worldEntries

    // `worldEntries` stays UNWRAPPED here; output-bounding is applied exactly once per handler (the loop's tools below,
    // and `boundedWorld` for children) — wrapping twice would re-blob an already-bounded result and hand her a ref to
    // the truncated head instead of the full output, breaking the lossless-underneath guarantee.
    let boundedWorld = worldEntries |> Map.map (fun _ (s, h) -> s, Oversized.wrap blobs h) // children get every world tool's output bounded (oversized → blob + honest signal)
    spawnWorld.Value <- boundedWorld

    // The `status` inward built-in: the loop feeds a live snapshot into this ref each fold; the reader renders it
    // together with the sources the App holds (open sessions, armed wakes, the clock, her model, substrate disk).
    let statusSnapshot = ref RuntimeStatus.empty
    // Report the model she is ACTUALLY running on — mirror the mind's own fallback (stub unless a recognized provider
    // has a resolvable key), so status never claims a provider while she is in fact thinking through the stub.
    let modelDesc =
        match resolvedMind with
        | Some(cfg, known, keyed) when keyed && known -> Config.activeProvider cfg |> Option.map (fun p -> p.model) |> Option.defaultValue "stub"
        | Some _ -> "stub"
        | None -> "stub (no config)"
    let renderStatus () : Outcome =
        let rs = statusSnapshot.Value
        let (Instant nowMs) = clock.now ()
        let wakes = (try Store.readWakes dir |> List.map (fun (Instant w) -> string w) with _ -> [ "(unavailable)" ]) // never let status Fault on a transient substrate hiccup
        let sessions = Sessions.openSessions ()
        let disk =
            try
                let root = Path.GetPathRoot(Path.GetFullPath dir)
                let di = DriveInfo(if String.IsNullOrEmpty root then "/" else root)
                sprintf "%d MB free" (di.AvailableFreeSpace / 1_000_000L)
            with _ -> "unknown"
        let nearStall =
            if rs.stalled then "yes — resting on a fixed point (output not advancing)"
            elif rs.repeats > 0 then sprintf "approaching (the same thought %d× in a row)" rs.repeats
            else "no"
        Returned
            [ Text(
                String.concat "\n"
                    [ "store: " + dir
                      "model: " + modelDesc
                      sprintf "now: %d (epoch ms)" nowMs
                      "cadence: " + (if rs.atRest then "at rest" else "thinking")
                      sprintf "in-flight effects: %d (awaiting tool results: %d)" rs.inFlight rs.openInvokes
                      "open sessions: " + (if List.isEmpty sessions then "none" else sessions |> List.map (fun (id, alive) -> id + (if alive then "" else " (exited)")) |> String.concat ", ")
                      "armed wakes: " + (if List.isEmpty wakes then "none" else String.concat ", " wakes)
                      sprintf "watermark: %d" rs.watermark
                      "near-stall: " + nearStall
                      "substrate: disk " + disk ]) ]

    // recall scope:history — the ledger transcript (what was heard / she said / tool results), by recency + the exact
    // filter she directs. A linear ledger scan into the pure renderer (a derived SQLite FTS index is the at-scale layer).
    let recallHistory (f: BuiltinTools.RecallFilter) : Outcome =
        BuiltinTools.renderHistory (Store.readLedgerAfter dir 0 |> List.map (fun r -> r.ts, r.event)) f

    // Build the full handler map (inward built-ins layered on top of the UNWRAPPED world tools) and bound EVERY
    // handler's output through Oversized exactly once — including `recall`: a large scope:history dump is a tool output
    // like any other and must fold in as a lossless head + ref + "refine" signal (here: narrow with limit/since/until/
    // query), never flood the frame. Built from the unwrapped world map so nothing is wrapped twice (see boundedWorld).
    // The mounted MCP tools (and their resource/prompt duals) are the long tail: kept out of the always-rendered frame
    // catalog, but still invokable by name and discoverable through `find_tool` — so a server with dozens of tools
    // costs one `find_tool` round-trip, not every frame's budget. The resident set is run / fs / spawn / skill + her
    // inward built-ins. (No MCP mounted → the set is empty and the catalog is unchanged.)
    let mcpDeferred = mcpEntries |> List.map fst |> Set.ofList
    let tools =
        BuiltinTools.handlers memory (Some renderStatus) (Some recallHistory) worldEntries
        |> Map.map (fun _ (s, h) -> s, Oversized.wrap blobs h)
        |> ToolRegistry.createDeferring mcpDeferred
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
          recentBound = recentBound  // how many recent moments to carry as the volatile tail
          noSeize = noSeize          // rest only after this many byte-identical sustained thoughts (a fixed point)
          timeout = thinkTimeout
          pace = Pace.minInterval clock paceMs // compute pacing: slows her own-time cognition, never forbids it
          constitution = fun () -> Genesis.loadConstitution dir // her standing frame: read fresh from the IMMUTABLE store copy each think (the seed is read once, at genesis; editing it forks a new being)
          standingSelf = fun () -> FileMemory.readStanding dir // her self-authored who-I-am-now, furnished unconditionally by its reserved name, read fresh each think
          report = fun rs -> statusSnapshot.Value <- rs } // the loop's live snapshot for the status built-in

    let genesis () = State.initial

    (task {
        // Genesis (first wake only = no snapshot yet): copy her constitution from the editable seed file into her
        // store, exactly once (loadConstitution then reads it as her standing frame). Her memory/ starts empty —
        // her character is unwritten, hers to grow by living. Then anchor a genesis snapshot so later wakes hydrate
        // from snapshot + store and the seed file is never re-read.
        if Store.readSnapshot dir |> Option.isNone then
            let seedDir = Path.Combine(cwd, "seed")
            Genesis.copyConstitution seedDir dir // constitution required — fails loud if absent
            log "genesis — constitution copied into the store; memory starts empty"
            Store.writeSnapshot dir 0 (genesis ()) // the genesis watermark — the seed file is now sealed off

        // Recover the durable state. (Wall-clock is the shell's — stamped on each Woke for wake-disarm — never in State.)
        let wm, state = Persistence.recover dir genesis
        log (sprintf "awake — %s (watermark %d). Talk to her; Ctrl-D to let her rest." dir wm)

        // stdin → inbox on a DEDICATED background thread with SYNCHRONOUS reads. Console.In.ReadLineAsync buffers
        // until EOF (an interactive line wouldn't be seen until Ctrl-D); blocking Console.ReadLine returns per line.
        // The channel is unbounded (TryWrite always succeeds), and the loop stays the single writer of State.
        let inbox = Channel.CreateUnbounded<Message>()
        // a run session's output reaches her as a Perceived through the SAME inbox a person uses — no new core path.
        Sessions.setEmitter (fun id burst -> inbox.Writer.TryWrite { source = Sender("session " + id); content = [ Text burst ] } |> ignore)
        // a backgrounded spawn's result likewise returns as a Perceived through the same inbox.
        Spawn.setEmitter (fun id result -> inbox.Writer.TryWrite { source = Sender id; content = [ Text result ] } |> ignore)
        let who =
            let u = Environment.UserName
            Sender(if String.IsNullOrWhiteSpace u then "you" else u)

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
                            match Format.imageMediaTypeOf path with
                            | None -> log ("unsupported image type (png/jpg/gif/webp): " + path)
                            | Some mt ->
                                // guard the read/put per-line: a TOCTOU removal, an unreadable file, or a blobs I/O fault
                                // must skip THIS line, never escalate to the outer catch (which closes the inbox = EOF and
                                // would silently end her whole session while stdin is still open).
                                try
                                    let blob = (blobs.put mt (File.ReadAllBytes path)).GetAwaiter().GetResult() // durable before the event
                                    let parts = Image blob :: (if caption = "" then [] else [ Text caption ])
                                    inbox.Writer.TryWrite { source = who; content = parts } |> ignore
                                with ex -> log ("could not read image " + path + ": " + ex.Message)
                    | l -> inbox.Writer.TryWrite { source = who; content = [ Text l ] } |> ignore
            with ex -> log ("input fault: " + ex.Message) // a genuine stdin I/O error (clean EOF is the null path above)
            inbox.Writer.Complete() // EOF or a stdin fault always closes the inbox — never an orphaned loop

        // a background thread, so a blocking read can never keep the process alive after she rests.
        System.Threading.Thread(System.Threading.ThreadStart readLoop, IsBackground = true).Start()

        // The loop is the lifecycle owner; it ends on a closed inbox (EOF). She governs her cognition (rest / own
        // time); the process lifecycle is the runner's — there is no self-seal.
        let loop = Loop.run env inbox.Reader state wm
        do! loop
        for c in mcpClients do c.dispose () // kill the mounted MCP server processes — they don't outlive her
        Sessions.shutdownAll () // kill any surviving run session — a session never outlives her either
        log "she rests." // EOF closed the inbox (via the read thread), which ended the loop
    })
        .GetAwaiter()
        .GetResult()

    storeLock.Dispose() // release the store lock (the OS would also release it on exit)
    0
