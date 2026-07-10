module Galatea.App.Program

open System
open System.Globalization
open System.IO
open System.Threading.Channels
open System.Threading.Tasks
open Galatea.Core
open Galatea.Runtime

// One directory holds the whole durable instance (`state.sqlite`, memory projections, status, logs, blobs, seed) — self-hosted, on hardware
// the person keeps. main resolves where it lives from --store or the (role, project) convention; see the resolution
// block in main.
//
// Split argv into (flags, positionals): a `--key value` pair becomes flags.[key]; anything else is positional. A
// trailing `--key` with no value is ignored (no boolean flags today). Pure — the resolution it feeds (role / store /
// project / config layer) is unit-tested through this.
let parseArgs (argv: string[]) : Map<string, string> * string list =
    let rec go i flags pos =
        if i >= argv.Length then
            flags, List.rev pos
        elif argv.[i].StartsWith("--", StringComparison.Ordinal) && i + 1 < argv.Length then
            go (i + 2) (Map.add (argv.[i].Substring 2) argv.[i + 1] flags) pos
        elif argv.[i].StartsWith("--", StringComparison.Ordinal) then
            go (i + 1) flags pos // a valueless trailing flag — ignored
        else
            go (i + 1) flags (argv.[i] :: pos)

    go 0 Map.empty []

// Parse an `@image <path> [caption]` console line into (path, caption). A quoted path may contain spaces. Pure.
let parseImageCommand (line: string) : string * string =
    let rest = line.Substring("@image ".Length).Trim()

    if rest.StartsWith("\"", StringComparison.Ordinal) then
        match rest.IndexOf('"', 1) with
        | i when i > 0 -> rest.Substring(1, i - 1), rest.Substring(i + 1).Trim()
        | _ -> rest.Substring 1, ""
    else
        match rest.IndexOf ' ' with
        | i when i > 0 -> rest.Substring(0, i), rest.Substring(i + 1).Trim()
        | _ -> rest, ""

// A console input line, classified. Pure — extracted from the read loop so the branching (EOF / blank / image /
// speech) is testable without a console; the loop does the per-line IO for an ImageCmd.
type InputLine =
    | Eof // null = Ctrl-D / end of piped input
    | Blank // whitespace-only → ignored
    | ImageCmd of string * string // @image <path> [caption]
    | Say of string // a spoken line

let classifyInput (line: string) : InputLine =
    if isNull line then
        Eof
    elif String.IsNullOrWhiteSpace line then
        Blank
    elif line.StartsWith("@image ", StringComparison.Ordinal) then
        ImageCmd(parseImageCommand line)
    else
        Say line

let private isRoleDir (dir: string) =
    File.Exists(Path.Combine(dir, "constitution.md"))

let resolveRole (explicitRole: string option) : (string * string) option =
    match explicitRole with
    | Some r when r <> "" -> Some(Layout.roleNameAndDir r)
    | _ ->
        let rolesDir = Layout.rolesDir ()
        let defaultRole = Path.Combine(rolesDir, "default")

        if isRoleDir defaultRole then
            Some("default", defaultRole)
        else
            None

let resolveStore (explicitStore: string option) (roleIdentity: string) (project: string) : string =
    match explicitStore with
    | Some s when s <> "" -> Path.GetFullPath s
    | _ -> Layout.derivedStore roleIdentity project

// Operational logging is the shell's, not the model's: stderr, so the expressed output (stdout) stays clean.
let private log (msg: string) = eprintfn "galatea: %s" msg

[<EntryPoint>]
let main argv =
    let cwd = Directory.GetCurrentDirectory()
    let flags, positionals = parseArgs argv
    let flag k = Map.tryFind k flags

    match positionals |> List.filter (fun p -> not (String.IsNullOrWhiteSpace p)) with
    | [] -> ()
    | p :: _ ->
        log (sprintf "unexpected positional argument '%s' — use --store <dir> for an explicit store path" p)
        Environment.Exit 1

    // The PROJECT this instance works for: --project, else the cwd. It locates the per-project config layer and, by
    // convention, keys the store — so two projects under one role stay distinct instances.
    let project =
        match flag "project" with
        | Some p when p <> "" -> Path.GetFullPath p
        | _ -> cwd

    // The ROLE (the model-agnostic seed: constitution + optional profile/skills): --role names one (a bare name under
    // <configHome>/roles/, a path used verbatim). Absent: use <configHome>/roles/default. A run without a role has no
    // seed contract. The role name keys the derived store. (The role/project convention adds no external reach; reach
    // stays default-none, enabled only by the `tools` config; automatic tool access is ruled out by that floor — see
    // docs/layout-and-config.md.)
    let roleName, roleDir =
        match resolveRole (flag "role") with
        | Some role -> role
        | None ->
            log
                "no role configured — pass --role <name-or-path> or create ~/.config/galatea/roles/default/constitution.md"

            Environment.Exit 1
            "", ""

    let roleIdentity =
        match flag "role" with
        | Some role when role <> "" -> Layout.roleIdentity role
        | _ -> "default"

    let projectIdentity = Layout.projectIdentity project

    // The STORE (this instance's whole durable state): --store, else the convention-derived per-(role, project) path
    // under <stateHome>.
    let explicitStore = flag "store" |> Option.filter (String.IsNullOrWhiteSpace >> not)
    let dir = resolveStore explicitStore roleIdentity project

    // The config STACK (docs/layout-and-config.md § Merge Stack; later overrides earlier): the shared user config, the per-project
    // override, the gitignored .local variant of each, then an explicit --config. Merged into one JSON the parsers
    // consume (deep-merge objects; later arrays/scalars replace earlier values). Existing files only; a missing layer is skipped.
    let configLayers =
        [ Layout.configFile ()
          Path.Combine(project, "galatea.config.json")
          Layout.configLocalFile ()
          Path.Combine(project, "galatea.config.local.json") ]
        @ match flag "config" with
          | Some c when c <> "" -> [ Path.GetFullPath c ]
          | _ -> []

    let anyConfig = configLayers |> List.exists File.Exists // any layer present → a real config (else the no-config stub)
    let mergedCfg = Config.mergeFiles configLayers // the merged JSON text every Config.parse* below reads

    let clock = SystemClock.create ()
    let output = ConsoleUi.create ()
    let lastUsage = ref "" // the server's own token usage of the last model call (in=/out=) — shown by the `status` tool; display-only, never a budget
    let mcpTimeoutSec = Config.parseMcpTimeoutSec mergedCfg
    // A conservative character envelope derived from the configured input-token limit. This is framing policy, not a
    // tokenizer claim; the provider remains authoritative and can reject a frame its own accounting cannot accept.
    let effectiveChars = ref 24000
    let budget: unit -> FrameBudget = fun () -> { chars = effectiveChars.Value }

    // Resolve only owner-provided configuration before committing genesis. Provider IO starts only inside a recorded
    // model attempt; startup never performs an unrecorded metadata request.
    let resolvedModel =
        if anyConfig then
            Some(ModelAdapter.resolve (Config.parse mergedCfg))
        else
            None

    let effectiveCfg, contextTarget =
        match resolvedModel with
        | Some resolved -> resolved.effectiveCfg, resolved.contextTarget
        | None -> { active = ""; providers = Map.empty }, None

    effectiveChars.Value <-
        match contextTarget with
        | Some target -> int (min (int64 target * 3L) (int64 Int32.MaxValue))
        | None -> 24000

    // The resolved layout (helps when running several instances): which role seeds this store and which project it
    // serves.
    log (sprintf "role — %s (%s); project %s" roleName roleDir project)

    // Single-writer store lock: one process per store. Held for the whole run; the OS releases it on exit/crash.
    let storeLock =
        match Store.acquireLock dir with
        | Some l -> l
        | None ->
            log (sprintf "another process already holds the store %s — refusing to run (one process per store)" dir)
            exit 1

    Store.init dir

    let genesisRecord =
        Genesis.openOrCreate
            explicitStore.IsNone
            roleIdentity
            projectIdentity
            roleDir
            dir
            (clock.now ())
            (fun candidate ->
                let initialPinned =
                    candidate.profile
                    |> Option.map (Text >> List.singleton)
                    |> Option.defaultValue []

                FrameFit.require (budget ()) (Genesis.frame candidate initialPinned) (ToolCatalog.create []))

    Genesis.project dir genesisRecord

    let genesisRoleDir =
        match Path.GetDirectoryName genesisRecord.constitutionSource with
        | null
        | "" -> roleDir
        | sourceDir -> sourceDir

    let blobs = FileBlobStore.create dir

    let watermark, recoveredState = Persistence.recover dir (fun () -> State.initial)

    let memoryEvents =
        Store.readSemanticAfter dir (SemanticSeq 0L)
        |> List.map (fun record -> record.timestamp, record.event)

    // Semantic history plus genesis is authoritative. Repair the memory projection before provider/tool activation so
    // a missing or corrupt pinned file cannot make an unschedulable standing frame look empty.
    let repaired, unreconciled = FileMemory.reconcile dir genesisRecord memoryEvents

    if not (List.isEmpty repaired) then
        log (
            sprintf
                "memory — repaired %d missing/unreadable/drifted file(s) from the ledger: %s"
                (List.length repaired)
                (String.concat ", " repaired)
        )

    if not (List.isEmpty unreconciled) then
        eprintfn
            "galatea: %d memory file(s) not current: %s — moved under memory/unreconciled; recall scope:history holds the edit ledger"
            (List.length unreconciled)
            (String.concat ", " unreconciled)

    // The live view is derived from the authority ledger once, then advanced only by committed tool execution.
    // memory/*.md remains a repaired human-readable projection and is never read as runtime authority.
    let memory =
        FileMemory.createCurrent dir clock (FileMemory.current genesisRecord memoryEvents)

    // The stub-vs-provider decision and its reason are made ONCE in ModelAdapter.resolve (r.canUseProvider / r.stubReason).
    // The log line, the `status` model label, and the adapter selection all read that one result, so they can never
    // disagree (no "model — anthropic" while resolve in fact chose the stub).
    let activeKindName = resolvedModel |> Option.bind (fun r -> r.activeKindName)

    let providerLabel () =
        ModelAdapter.providerLabel effectiveCfg.active activeKindName

    let canUseProvider =
        match resolvedModel with
        | Some r -> r.canUseProvider
        | None -> false

    let rawModel =
        match resolvedModel with
        | Some r ->
            match r.stubReason with
            | Some why ->
                log (sprintf "model — stub (%s)" why)
                ModelAdapter.stub
            | None ->
                log ("model — " + providerLabel ())

                ModelAdapter.fromResolvedConfig
                    blobs
                    output.stream
                    (fun u ->
                        lastUsage.Value <- u
                        ())
                    effectiveCfg
        | None ->
            log
                "model — stub (no galatea.config.json; copy galatea.config.example.json and set the key env var to use a real provider)"

            ModelAdapter.stub

    let initialBinding = rawModel.binding ()

    let authorityPayload =
        String.concat
            "\n"
            [ mergedCfg
              sprintf "provider=%s" initialBinding.provider
              sprintf "endpoint=%s" initialBinding.endpoint
              sprintf "model=%A" initialBinding.identity
              sprintf "credential=%s" initialBinding.credentialPrincipal ]

    let authorityRevision =
        Security.Cryptography.SHA256.HashData(Text.Encoding.UTF8.GetBytes authorityPayload)
        |> Format.hex
        |> AuthorityRevision

    Store.registerAuthority dir authorityRevision authorityPayload
    let model = ModelAdapter.authorize authorityRevision rawModel

    // Inward recall/status tools + any external tools the owner provisioned in galatea.config.json's `tools`
    // (default none — the model reaches no external system until configured).
    let toolAccess = Config.parseTools mergedCfg
    // Procedure-documents: the config `skills` key wins; absent, the role's own `skills/` dir if it has one; else none.
    let skillsDir =
        match Config.parseSkillsDir mergedCfg with
        | "" -> let rs = Path.Combine(genesisRoleDir, "skills") in if Directory.Exists rs then rs else ""
        | s -> s

    let provisioned, toolWarnings =
        ExternalTools.provision (toolAccess |> List.filter (fun g -> g.kind <> "mcp"))

    for w in toolWarnings do
        log w

    // Shell tunables shared by the parent loop and spawned children. modelCallHardCap is
    // the OPTIONAL hard wall-clock cap on a single model call — none by default (ARCHITECTURE: no ceiling; the loop
    // may continue until the model rests). The always-on never-freezes backstop is the adapter's stream-idle timeout (a stalled SSE
    // stream errors), which never cuts a long-but-active model call; a deployment that wants a hard cap for cost/latency sets a
    // finite value here. The MCP per-call deadline is SEPARATE and generous (mcpCallTimeout), because a mounted tool may be
    // a sub-agent (claude / codex) that legitimately runs for minutes.
    let modelCallHardCap = Threading.Timeout.InfiniteTimeSpan
    let mcpCallTimeout = TimeSpan.FromSeconds mcpTimeoutSec
    // The per-tool-call backstop (LoopEnv.toolTimeout): generous enough that a tool with its own bounds (run via its configured
    // timeout, mcp via mcpTimeoutSec) is never preempted — it only catches a genuinely HUNG tool. Scaled to the largest
    // configured tool timeout (independent of the model call cap, which is unbounded by default).
    let toolTimeout =
        let maxRunSec =
            toolAccess
            |> List.filter (fun g -> g.kind = "run")
            |> List.map (fun g -> g.timeoutSec)
            |> function
                | [] -> 0.0
                | xs -> List.max xs

        TimeSpan.FromSeconds(max mcpTimeoutSec maxRunSec + 60.0)

    // Best-effort: reap stale ephemeral spawn stores left by a prior crash (a normal spawn deletes its own on rest, so
    // this only bounds crash-leftovers). Age-gated (> 24h) so a concurrently-running instance's ACTIVE spawn store is never
    // swept out from under it.
    try
        let cutoff = DateTime.UtcNow.AddHours -24.0

        for d in Directory.GetDirectories(Path.GetTempPath(), "galatea-spawn-*") do
            try
                if Directory.GetLastWriteTimeUtc d < cutoff then
                    Directory.Delete(d, true)
                    log (sprintf "swept a stale spawn store: %s" d)
            with _ ->
                ()
    with _ ->
        ()

    // Mount any MCP servers (blocking at startup: spawn + initialize + tools/list, under a deadline so a broken
    // server can't hang startup; a failed mount kills its process and costs only that server). Their tools join
    // the catalog as data — covering the open universe of MCP tools (and other agents) with no core change.
    let mcpClients = ResizeArray<Mcp.Client>()

    let mcpEntries =
        toolAccess
        |> List.filter (fun g -> g.kind = "mcp" && (g.command <> "" || g.url <> ""))
        |> List.collect (fun g ->
            let prefix = if g.prefix <> "" then g.prefix else "mcp"
            let hasCommand = g.command <> ""
            let hasUrl = g.url <> ""

            if hasCommand && hasUrl then
                log (sprintf "mcp — skipped ambiguous tool access entry with both command and url (prefix %s)" prefix)
                []
            else
                // Guard transport construction + mount: spawning a stdio server (Process.Start) throws if the command is
                // missing / not executable, and that happens BEFORE mount's own try — without this guard one bad `mcp`
                // entry would crash the whole startup instead of logging and skipping it. mount applies its 30s
                // handshake deadline + cleanup; per-CALL eviction uses the generous MCP deadline (NOT the model-call timeout) so
                // a long-running sub-agent tool isn't evicted mid-work, while a truly stuck call can't orphan a pending entry.
                try
                    let label = if hasUrl then g.url else g.command

                    let transport =
                        if hasUrl then
                            Mcp.httpTransport g.url
                        else
                            Mcp.stdioTransport g.command g.commandArgs

                    match (Mcp.mount blobs prefix (TimeSpan.FromSeconds 30.0) mcpCallTimeout transport).Result with
                    | Some(es, c) ->
                        mcpClients.Add c
                        log (sprintf "mcp — mounted %d tools from '%s' (prefix %s)" (List.length es) label prefix)

                        if hasUrl then
                            log (
                                sprintf
                                    "mcp — endpoint '%s' is owner-trusted and its results are untrusted input; mount only endpoints you trust"
                                    g.url
                            )
                        else
                            // Symmetric honesty with `run`: a mounted stdio server is an external process with this
                            // process's full privileges and can reach the store; its results are untrusted input.
                            log (
                                sprintf
                                    "mcp — command '%s' runs UNCONFINED (full process privileges, can reach the store) and its results are untrusted input; mount only servers you trust"
                                    g.command
                            )

                        es
                    | None ->
                        log (sprintf "mcp — failed to mount '%s' (timed out or errored)" label)
                        []
                with ex ->
                    let label = if hasUrl then g.url else g.command
                    log (sprintf "mcp — failed to mount '%s' (%s); skipping it" label ex.Message)
                    [])

    // Merge external tools, first-wins on a name collision (two MCP servers sharing a prefix can't silently shadow);
    // inward built-ins are layered on top, so an external tool can never shadow them.
    let externalEntries =
        (provisioned, mcpEntries)
        ||> List.fold (fun m (k, v) ->
            if Map.containsKey k m then
                log (sprintf "tool '%s' already provisioned — keeping the first" k)
                m
            else
                Map.add k v m)
    // spawn / skill, the bounded child tool set, and the inward built-ins are assembled by Wiring.buildTools below — the
    // ONE wiring shared with the test harness, so they can't drift. `externalEntries` stays the unwrapped merged map.

    // The `status` inward built-in: the loop feeds a live snapshot into this ref each fold; the reader renders it
    // together with the sources the App holds (open sessions, armed wakes, the clock, the model, substrate disk).
    let statusSnapshot = ref RuntimeStatus.empty
    // Report the model the runtime is ACTUALLY running on — mirror the model's own fallback (stub unless a recognized
    // provider has a resolvable key), so status never claims a provider while the runtime is in fact using the stub.
    let modelDesc =
        match resolvedModel with
        | None -> "stub (no config)"
        | Some _ ->
            if canUseProvider then
                Config.activeProvider effectiveCfg
                |> Option.map (fun p -> p.model)
                |> Option.defaultValue "stub"
            else
                "stub"

    let renderStatus () : ToolOutcome =
        let rs = statusSnapshot.Value
        let (Instant nowMs) = clock.now ()

        let wakes =
            try
                Store.readWakes dir
                |> List.map (fun (Instant w) -> w.ToString CultureInfo.InvariantCulture)
            with _ ->
                [ "(unavailable)" ] // never let status Fault on a transient substrate hiccup

        let sessions = Sessions.openSessions ()

        let disk =
            try
                let root = Path.GetPathRoot(Path.GetFullPath dir)
                let di = DriveInfo(if String.IsNullOrEmpty root then "/" else root)
                sprintf "%d MB free" (di.AvailableFreeSpace / 1_000_000L)
            with _ ->
                "unknown"

        Returned
            [ Text(
                  String.concat
                      "\n"
                      [ "store: " + dir
                        "model: " + modelDesc
                        sprintf "now: %d (epoch ms)" nowMs
                        "cadence: " + if rs.idle then "at rest" else "active"
                        sprintf
                            "in-flight commands: %d (awaiting tool results: %d)"
                            rs.inFlightCommands
                            rs.openToolCalls
                        "open sessions: "
                        + if List.isEmpty sessions then
                              "none"
                          else
                              sessions
                              |> List.map (fun (id, alive) -> id + if alive then "" else " (exited)")
                              |> String.concat ", "
                        "armed wakes: "
                        + if List.isEmpty wakes then
                              "none"
                          else
                              String.concat ", " wakes
                        (let (SemanticSeq watermark) = rs.watermark in sprintf "watermark: %d" watermark)
                        "tokens (last model call): "
                        + match lastUsage.Value with
                          | "" -> "n/a"
                          | u -> u // the provider's own count, observability only
                        "substrate: disk " + disk ]
              ) ]

    let recallStored (f: BuiltinTools.RecallFilter) : Threading.Tasks.Task<ToolOutcome> =
        match f.scope with
        | Some "history" -> Task.FromResult(BuiltinTools.renderHistory (Store.readSemanticAfter dir (SemanticSeq 0L)) f)
        | Some "artifacts" -> Task.FromResult(BuiltinTools.renderArtifacts (Store.readProviderArtifacts dir) f)
        | Some "blob" -> BuiltinTools.readBlob blobs f
        | Some scope -> Task.FromResult(ToolOutcome.refused "invalid_recall_scope" ("unknown recall scope: " + scope))
        | None -> Task.FromResult(ToolOutcome.refused "invalid_recall_scope" "stored recall requires an explicit scope")

    // The full tool surface. The loop admits every result against its actual candidate frame; tools do not guess a size.
    let tools =
        Wiring.buildTools
            { blobs = blobs
              memory = memory
              spawnModel = model
              clock = clock
              armWake = Store.armWake dir
              budget = budget
              frameForPinned = Genesis.frame genesisRecord
              modelTimeout = modelCallHardCap
              toolTimeout = toolTimeout
              authorityRevision = authorityRevision
              authorityPayload = authorityPayload
              externalTools = externalEntries
              toolAccess = toolAccess |> List.filter (fun g -> g.kind <> "mcp")
              skillsDir = skillsDir
              status = Some renderStatus
              recall = Some recallStored }

    let catalog = tools.catalog ()

    Store.registerCatalogBindings dir catalog (ToolRegistry.bindings tools)

    let externalToolCount = Map.count externalEntries

    if externalToolCount > 0 then
        log (sprintf "tools — %d external tools available" externalToolCount)

    let outcomeProjection =
        { previewGenesis = FileMemory.previewResolvedGenesis memory (Genesis.frame genesisRecord)
          apply = FileMemory.projectResolved memory }

    let env: LoopEnv =
        { storeDir = dir
          model = model
          tools = tools
          output = output
          clock = clock
          budget = budget
          genesis =
            fun () ->
                memory.readAll().GetAwaiter().GetResult()
                |> FileMemory.pinnedParts
                |> Genesis.frame genesisRecord
          authorityRevision = authorityRevision
          modelTimeout = modelCallHardCap
          toolTimeout = toolTimeout
          admitContent = Oversized.admitParts blobs
          admitResponse = Oversized.admitResponse blobs
          admitOutcome = Oversized.admitOutcome blobs
          outcomeReservation = Oversized.reservedOutcome
          outcomeProjection = outcomeProjection
          report = fun rs -> statusSnapshot.Value <- rs }

    (task {
        let (SemanticSeq watermarkValue) = watermark
        log (sprintf "awake — %s (watermark %d). Type to talk; Ctrl-D to let it rest." dir watermarkValue)

        // stdin → inbox on a DEDICATED background thread with SYNCHRONOUS reads. Console.In.ReadLineAsync buffers
        // until EOF (an interactive line wouldn't be seen until Ctrl-D); blocking Console.ReadLine returns per line.
        // The channel is unbounded (TryWrite always succeeds), and the loop stays the single writer of State.
        let inbox = Channel.CreateUnbounded<AuthenticatedInput>()

        let ingress id principal content =
            { inputId = InputId id
              principal = Principal principal
              content = content }

        // a run session's output reaches the loop as an Input through the SAME inbox a person uses — no new core path.
        Sessions.setEmitter (fun id burst ->
            inbox.Writer.TryWrite(ingress ("session:" + Guid.NewGuid().ToString "N") ("session " + id) [ Text burst ])
            |> ignore)

        let who =
            let u = Environment.UserName
            if String.IsNullOrWhiteSpace u then "you" else u

        let readLoop () =
            try
                let mutable go = true

                while go do
                    match classifyInput (Console.ReadLine()) with
                    | Eof -> go <- false // EOF (Ctrl-D / end of piped input)
                    | Blank -> ()
                    | Say l ->
                        inbox.Writer.TryWrite(ingress ("console:" + Guid.NewGuid().ToString "N") who [ Text l ])
                        |> ignore
                    | ImageCmd(path, caption) ->
                        if not (File.Exists path) then
                            log ("no such image file: " + path)
                        else
                            match Format.imageMediaTypeOf path with
                            | None -> log ("unsupported image type (png/jpg/gif/webp): " + path)
                            | Some mt ->
                                // guard the read/put per-line so a bad image (TOCTOU, unreadable, I/O error) skips THIS
                                // line, never escalating to the outer catch that closes the inbox (= EOF, ends the session).
                                try
                                    let blob = (blobs.put mt (File.ReadAllBytes path)).GetAwaiter().GetResult() // durable before the event
                                    let parts = Image blob :: if caption = "" then [] else [ Text caption ]

                                    inbox.Writer.TryWrite(ingress ("console:" + Guid.NewGuid().ToString "N") who parts)
                                    |> ignore
                                with ex ->
                                    log ("could not read image " + path + ": " + ex.Message)
            with ex ->
                log ("input error: " + ex.Message) // a genuine stdin I/O error (clean EOF is the Eof path above)

            inbox.Writer.Complete() // EOF or a stdin error always closes the inbox — never an orphaned loop

        // a background thread, so a blocking read can never keep the process alive after the loop rests.
        Threading.Thread(Threading.ThreadStart readLoop, IsBackground = true).Start()

        // The loop is the lifecycle owner; it ends on a closed inbox (EOF). The model governs cadence (rest /
        // scheduled wake); the process lifecycle is the runner's.
        let loop = Loop.run env inbox.Reader recoveredState watermark
        do! loop

        for c in mcpClients do
            c.dispose () // kill the mounted MCP server processes — they don't outlive the loop

        Sessions.shutdownAll () // kill any surviving run session — a session never outlives the loop either
        log "at rest." // EOF closed the inbox (via the read thread), which ended the loop
    })
        .GetAwaiter()
        .GetResult()

    storeLock.Dispose() // release the store lock (the OS would also release it on exit)
    0
