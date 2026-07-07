module Galatea.App.Program

open System
open System.IO
open System.Threading.Channels
open Galatea.Core
open Galatea.Runtime

// One directory holds the whole durable instance (`state.sqlite`, memory projections, status, logs, blobs, seed) — self-hosted, on hardware
// the person keeps. main resolves where it lives from --store / a positional arg / the (role, project)
// convention / the cwd default; see the resolution block in main.
//
// Split argv into (flags, positionals): a `--key value` pair becomes flags.[key]; anything else is positional. A
// trailing `--key` with no value is ignored (no boolean flags today). Pure — the resolution it feeds (store / role
// / project / config layer) is unit-tested through this.
let parseArgs (argv: string[]) : Map<string, string> * string list =
    let rec go i flags pos =
        if i >= argv.Length then
            (flags, List.rev pos)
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

// Operational logging is the shell's, not the model's: stderr, so the expressed output (stdout) stays clean.
let private log (msg: string) = eprintfn "galatea: %s" msg

[<EntryPoint>]
let main argv =
    let cwd = Directory.GetCurrentDirectory()
    let flags, positionals = parseArgs argv
    let flag k = Map.tryFind k flags

    // The PROJECT this instance works for: --project, else the cwd. It locates the per-project config layer and, by
    // convention, keys the store — so two projects under one role stay distinct instances.
    let project =
        match flag "project" with
        | Some p when p <> "" -> Path.GetFullPath p
        | _ -> cwd

    // The ROLE (the model-agnostic seed: constitution + optional profile/skills): --role names one (a bare name under
    // <configHome>/roles/, a path used verbatim). Absent: auto-pick a LONE role under <configHome>/roles/, else
    // 'default' there, else fall back to <cwd>/seed — today's single-instance layout. roleName (when there is one)
    // keys the store. (The role/project convention adds no external reach; reach stays default-none,
    // enabled only by the `tools` config; automatic tool access is ruled out by that floor — see docs/layout-and-config.md.)
    let roleNameOpt, roleDir =
        match flag "role" with
        | Some r when r <> "" -> let (n, d) = Layout.roleNameAndDir r in (Some n, d)
        | _ ->
            let rolesDir = Layout.rolesDir ()
            // a real role is a dir holding constitution.md — so a stray dir (.git, an editor backup, a tmp) under
            // roles/ can't hijack the lone-pick and make a no-role run crash at genesis on a missing constitution.
            let isRole d =
                File.Exists(Path.Combine(d, "constitution.md"))

            let entries =
                try
                    (if Directory.Exists rolesDir then
                         Directory.GetDirectories rolesDir |> Array.filter isRole
                     else
                         [||])
                with _ ->
                    [||]

            let defaultRole = Path.Combine(rolesDir, "default")

            if entries.Length = 1 then
                (Some(Path.GetFileName(entries.[0].TrimEnd(Path.DirectorySeparatorChar, '/'))), entries.[0])
            elif isRole defaultRole then
                (Some "default", defaultRole)
            else
                (None, Path.Combine(cwd, "seed")) // the degenerate single-instance case: seed beside the cwd

    // The STORE (this instance's whole durable state): --store, else a positional arg, else the
    // convention-derived per-(role, project) path under <stateHome>, else today's <cwd>/.galatea.
    let dir =
        match flag "store", List.tryHead positionals with
        | Some s, _ when s <> "" -> Path.GetFullPath s
        | _, Some p when not (String.IsNullOrWhiteSpace p) -> p // a bare positional arg is the store
        | _ ->
            match roleNameOpt with
            | Some roleName -> Layout.derivedStore roleName project
            | None -> Path.Combine(cwd, ".galatea")

    // The config STACK (docs/layout-and-config.md § Merge Stack; later overrides earlier): the shared user config, the per-project
    // override, the gitignored .local variant of each, then an explicit --config. Merged into one JSON the parsers
    // consume (deep-merge / scalar-override / array concat+dedup). Existing files only; a missing layer is skipped.
    let configLayers =
        [ Layout.configFile ()
          Path.Combine(project, "galatea.config.json")
          Layout.configLocalFile ()
          Path.Combine(project, "galatea.config.local.json") ]
        @ (match flag "config" with
           | Some c when c <> "" -> [ Path.GetFullPath c ]
           | _ -> [])

    let anyConfig = configLayers |> List.exists File.Exists // any layer present → a real config (else the no-config stub)
    let mergedCfg = Config.mergeFiles configLayers // the merged JSON text every Config.parse* below reads

    let clock = SystemClock.create ()
    let ui = ConsoleUi.create ()
    let lastUsage = ref "" // the server's own token usage of the last model call (in=/out=) — shown by the `status` tool; display-only, never a budget
    let paceMs = Config.parsePaceMs mergedCfg
    let mcpTimeoutSec = Config.parseMcpTimeoutSec mergedCfg
    // The attention window's char budget. When the active provider has a contextWindow (an input-token target), this is
    // CALIBRATED toward it from the provider's RETURNED usage (see the reportUsage callback) — cc-style, no local tokenizer;
    // otherwise it stays the static default. Read fresh each model call via the `budget` thunk (Loop.Env.budget).
    let effectiveChars = ref 24000
    let lastPromptChars = ref 0 // char size of the last assembled input (set via Loop.Env.notePromptChars); paired with the returned token count to estimate the budget
    let budget: unit -> Budget = fun () -> { chars = effectiveChars.Value }
    // The resolved layout (helps when running several instances): which role seeds this store and which project it
    // serves. Only when a role is in play — the degenerate single-instance case (no role, store = <cwd>/.galatea) logs nothing.
    (match roleNameOpt with
     | Some rn -> log (sprintf "role — %s (%s); project %s" rn roleDir project)
     | None -> ())

    // Single-writer store lock: one process per store. Held for the whole run; the OS releases it on exit/crash.
    let storeLock =
        match Store.acquireLock dir with
        | Some l -> l
        | None ->
            log (sprintf "another process already holds the store %s — refusing to run (one process per store)" dir)
            exit 1

    Store.init dir

    let blobs = FileBlobStore.create dir
    let memory = FileMemory.create dir clock

    // Read the model config ONCE and resolve provider config, discovery, and stub-vs-provider gating once. The live
    // provider tests use the same resolver, so they cannot drift from the production startup path.
    let resolvedModel =
        if anyConfig then
            Some(ModelAdapter.resolve (Config.parse mergedCfg))
        else
            None

    let effectiveCfg, contextTarget =
        match resolvedModel with
        | Some r -> (r.effectiveCfg, r.contextTarget)
        | None -> ({ active = ""; providers = Map.empty }, None)

    // Initialize the attention char budget from the token target (a conservative chars/token estimate; adaptChars then
    // refines it from the provider's RETURNED usage each model call, and the reactive recovery catches any first-call overshoot).
    // No target (the stub) -> a small default, since the stub does not consume a provider context window.
    // int64 then clamp, so a huge (hostile-gateway) window cannot overflow int32 into a negative budget.
    effectiveChars.Value <-
        match contextTarget with
        | Some t -> int (min (int64 t * 3L) (int64 System.Int32.MaxValue))
        | None -> 24000

    // The SINGLE stub-vs-provider decision, mirroring fromConfig's own (recognized + keyed + a known window, and — for
    // Anthropic, whose API requires it — an output cap). The log line, the `status` model label, and the adapter all
    // derive from this, so they can never disagree (no "model — anthropic" while fromConfig in fact ran the stub).
    let effMaxTokens = resolvedModel |> Option.bind (fun r -> r.effMaxTokens)
    let activeKindName = resolvedModel |> Option.bind (fun r -> r.activeKindName)

    let providerLabel () =
        match activeKindName with
        | Some kind when kind <> effectiveCfg.active -> sprintf "%s (%s)" effectiveCfg.active kind
        | Some kind -> kind
        | None -> effectiveCfg.active

    let canUseProvider =
        match resolvedModel with
        | Some r -> r.canUseProvider
        | None -> false

    // The active model identity for the boot provenance mark: provider label + model name, or the stub.
    let modelIdentity =
        if canUseProvider then
            sprintf
                "%s %s"
                (providerLabel ())
                (Config.activeProvider effectiveCfg
                 |> Option.map (fun p -> p.model)
                 |> Option.defaultValue "?")
        else
            "stub"

    let model =
        match resolvedModel with
        | Some r ->
            let model () =
                Config.activeProvider effectiveCfg
                |> Option.map (fun p -> p.model)
                |> Option.defaultValue "?"

            if not r.keyed then
                // the subscription kind has no key env var — its credential is the codex login session, so point there
                let why =
                    if activeKindName = Some "openai-chatgpt" then
                        "no ChatGPT session found — run `codex login` (or set authFile)"
                    else
                        "its key env var is unset"

                log (sprintf "model — stub (provider '%s' is configured but %s)" (providerLabel ()) why)
                ModelAdapter.stub
            elif not r.known then
                (log (
                    sprintf
                        "model — stub (provider '%s' is configured with a key but is not a recognized provider)"
                        effectiveCfg.active
                 )

                 ModelAdapter.stub)
            elif Option.isNone contextTarget then
                log (
                    sprintf
                        "model — stub (could not determine the context window for model '%s' on provider '%s' — its models endpoint did not report one; set contextWindow in your config to use the provider)"
                        (model ())
                        (providerLabel ())
                )

                ModelAdapter.stub
            elif activeKindName = Some "anthropic" && Option.isNone effMaxTokens then
                log (
                    sprintf
                        "model — stub (could not determine the output cap (maxTokens) for model '%s' on provider 'anthropic' — the models endpoint did not report one; set maxTokens in your config to use the provider)"
                        (model ())
                )

                ModelAdapter.stub
            else
                log ("model — " + providerLabel ())

                ModelAdapter.fromResolvedConfig
                    blobs
                    ui.stream
                    (fun u ->
                        lastUsage.Value <- u
                        // cc-style context management: parse the RETURNED input-token count ("in=N", our own usage format)
                        // and calibrate the char budget toward the token target — the provider's count drives compaction,
                        // never a local tokenizer.
                        match contextTarget with
                        | Some target ->
                            let inTokens =
                                match System.Text.RegularExpressions.Regex.Match(u, "in=(\\d+)") with
                                | m when m.Success -> int m.Groups.[1].Value
                                | _ -> 0

                            effectiveChars.Value <-
                                Assemble.adaptChars effectiveChars.Value target lastPromptChars.Value inTokens
                        | None -> ())
                    effectiveCfg
        | None ->
            log
                "model — stub (no galatea.config.json; copy galatea.config.example.json and set the key env var to use a real provider)"

            ModelAdapter.stub

    // Inward recall/status tools + any external tools the owner provisioned in galatea.config.json's `tools`
    // (default none — the model reaches no external system until configured).
    let toolAccess = Config.parseTools mergedCfg
    // Procedure-documents: the config `skills` key wins; absent, the role's own `skills/` dir if it has one; else none.
    let skillsDir =
        match Config.parseSkillsDir mergedCfg with
        | "" -> let rs = Path.Combine(roleDir, "skills") in if Directory.Exists rs then rs else ""
        | s -> s

    let provisioned, toolWarnings =
        ExternalTools.provision dir blobs (toolAccess |> List.filter (fun g -> g.kind <> "mcp"))

    for w in toolWarnings do
        log w

    // shell tunables, shared by the loop Env and the spawn-child Env (a child runs under the same bounds). modelCallHardCap is
    // the OPTIONAL hard wall-clock cap on a single Model (LLM) call — none by default (ARCHITECTURE: no ceiling; the loop
    // may continue until the model rests). The always-on never-freezes backstop is the adapter's stream-idle timeout (a stalled SSE
    // stream errors), which never cuts a long-but-active model call; a deployment that wants a hard cap for cost/latency sets a
    // finite value here. The MCP per-call deadline is SEPARATE and generous (mcpCallTimeout), because a mounted tool may be
    // a sub-agent (claude / codex) that legitimately runs for minutes.
    let eventWindow = 64 // near-overflow signal spacing + ToolCallId-resume scan window (NOT the tail size — the tail is char-bounded to the budget)
    let modelCallHardCap = System.Threading.Timeout.InfiniteTimeSpan
    let mcpCallTimeout = TimeSpan.FromSeconds mcpTimeoutSec
    // The per-tool-call backstop (Loop.Env.toolTimeout): generous enough that a tool with its own bounds (run via its configured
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
    (try
        let cutoff = DateTime.UtcNow.AddHours(-24.0)

        for d in Directory.GetDirectories(Path.GetTempPath(), "galatea-spawn-*") do
            try
                if Directory.GetLastWriteTimeUtc d < cutoff then
                    Directory.Delete(d, true)
                    log (sprintf "swept a stale spawn store: %s" d)
            with _ ->
                ()
     with _ ->
         ())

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
                (log (sprintf "tool '%s' already provisioned — keeping the first" k)
                 m)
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
            (try
                Store.readWakes dir |> List.map (fun (Instant w) -> string w)
             with _ ->
                 [ "(unavailable)" ]) // never let status Fault on a transient substrate hiccup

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
                        "cadence: " + (if rs.idle then "at rest" else "active")
                        sprintf "in-flight commands: %d (awaiting tool results: %d)" rs.inFlight rs.openToolCalls
                        "open sessions: "
                        + (if List.isEmpty sessions then
                               "none"
                           else
                               sessions
                               |> List.map (fun (id, alive) -> id + (if alive then "" else " (exited)"))
                               |> String.concat ", ")
                        "armed wakes: "
                        + (if List.isEmpty wakes then
                               "none"
                           else
                               String.concat ", " wakes)
                        sprintf "watermark: %d" rs.watermark
                        "tokens (last model call): "
                        + (match lastUsage.Value with
                           | "" -> "n/a"
                           | u -> u) // the provider's own count, observability only
                        "substrate: disk " + disk ]
              ) ]

    // recall scope:history — the event transcript (what was heard / the model said / tool results), by recency + the exact
    // filter the model directs. A linear event scan into the pure renderer (a derived SQLite FTS index is the at-scale layer).
    let recallHistory (f: BuiltinTools.RecallFilter) : ToolOutcome =
        BuiltinTools.renderHistory (Store.readLedgerAfter dir 0 |> List.map (fun r -> r.ts, r.event)) f

    // The full tool surface: spawn / skill on the merged external tool set, every output bounded by Oversized ONCE, the inward
    // built-ins (recall / status / find_tool) on top — including `recall`, whose large scope:history dump folds in as
    // a preview + ref like any tool. Mounted MCP tools are the long tail: deferred from the always-rendered catalog,
    // still callable + found via `find_tool` (dozens of tools cost one round-trip, not every frame). Resident set:
    // run / fs / spawn / skill + inward. Wiring.buildTools is the one assembly the test harness shares, so it can't drift.
    let mcpDeferred = mcpEntries |> List.map fst |> Set.ofList

    let tools =
        Wiring.buildTools
            { blobs = blobs
              memory = memory
              spawnModel = model
              clock = clock
              armWake = Store.armWake dir
              budget = budget
              eventWindow = eventWindow
              timeout = modelCallHardCap
              toolTimeout = toolTimeout
              externalTools = externalEntries
              toolAccess = (toolAccess |> List.filter (fun g -> g.kind <> "mcp"))
              parentStore = dir
              deferred = mcpDeferred
              skillsDir = skillsDir
              status = Some renderStatus
              recall = Some recallHistory }

    let externalToolCount = Map.count provisioned + List.length mcpEntries

    if externalToolCount > 0 then
        log (sprintf "tools — %d external tools available" externalToolCount)

    // The external tool names (provisioned + MCP): recovery resolves a crash-suspect external call to an explicit
    // unknown-outcome refusal instead of re-running it; inward tools and model calls redrive at-least-once.
    let externalToolNames =
        Set.union (provisioned |> Map.toSeq |> Seq.map fst |> Set.ofSeq) (mcpEntries |> List.map fst |> Set.ofList)
        |> Set.add "spawn" // a re-run child would repeat its external work — crash-suspect spawn resolves unknown-outcome too

    let env: Env =
        { dir = dir
          model = model
          tools = tools
          ui = ui
          clock = clock
          budget = budget
          eventWindow = eventWindow // signal spacing + ToolCallId-scan window (the tail itself is char-bounded to the budget)
          timeout = modelCallHardCap
          toolTimeout = toolTimeout
          externalTool = (fun (ToolName n) -> Set.contains n externalToolNames)
          pace = Pace.minInterval clock paceMs // compute pacing: slows scheduled wake model calls, never forbids them
          constitution = fun () -> Genesis.loadConstitution dir // the standing frame: read fresh from the IMMUTABLE store copy each model call (the seed is read once, at genesis; editing it starts a new instance)
          pinned = fun () -> FileMemory.readPinned dir // the model-authored pinned entries (the reserved profile among them), furnished unconditionally, read fresh each model call
          report = (fun rs -> statusSnapshot.Value <- rs) // the loop's live snapshot for the status built-in
          notePromptChars = fun n -> lastPromptChars.Value <- n } // pair with returned usage to calibrate the budget toward contextWindow

    let genesis () = State.initial

    (task {
        // Genesis (first startup only = no snapshot yet): copy the constitution from the editable seed file into the
        // store, exactly once (loadConstitution then reads it as the standing frame). The profile is OPTIONALLY
        // seeded once from seed/profile.md (the owner's starting profile entry); the model updates it through remember
        // thereafter, and editing the seed later cannot rewrite it. Absent → the profile starts empty, grown at
        // runtime. Then anchor a genesis snapshot so later runs hydrate from snapshot + store and the seed is never re-read.
        if Store.readSnapshot dir |> Option.isNone then
            Genesis.copyConstitution roleDir dir // constitution required (from the resolved role dir) — fails loud if absent
            let standingSeed = Path.Combine(roleDir, "profile.md")
            let seeded = File.Exists standingSeed

            if seeded then
                FileMemory.seedProfile dir clock (File.ReadAllText standingSeed)

            log (
                sprintf
                    "genesis — constitution copied from %s; profile %s"
                    roleDir
                    (if seeded then
                         "seeded from the role's profile.md"
                     else
                         "starts empty")
            )

            Store.writeSnapshot dir 0 (genesis ()) // the genesis watermark — the seed files are now read once and never again

        // Recover the durable state. (Wall-clock is the shell's — stamped on each Woke for wake-disarm — never in State.)
        let wm, state = Persistence.recover dir genesis

        // Journal the boot as a ledger fact carrying the active model identity: a reply's producer is the identity in
        // the latest preceding boot mark, and a model swap is evident where consecutive marks differ (S2 provenance).
        // The mark folds inertly — it never triggers a model call.
        Store.appendEvent
            dir
            (wm + 1)
            (let (Instant ms) = clock.now () in ms)
            (Mark(sprintf "(process started — model: %s)" modelIdentity))

        let wm = wm + 1
        log (sprintf "awake — %s (watermark %d). Type to talk; Ctrl-D to let it rest." dir wm)

        // Memory integrity (files = current memory set, event history = source): replay memory edit calls, repair any curated file
        // that is MISSING, unreadable, or drifted, and move extra files out of the current set. Anything the event history can't
        // prove current is surfaced LOUDLY, never silently current. Runs every boot and only WRITES on a discrepancy; it replays from
        // genesis — bounding that with a memory snapshot/watermark is the deferred optimization.
        let repaired, unreconciled =
            FileMemory.reconcile dir (Store.readLedgerAfter dir 0 |> List.map (fun r -> r.ts, r.event))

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

        // stdin → inbox on a DEDICATED background thread with SYNCHRONOUS reads. Console.In.ReadLineAsync buffers
        // until EOF (an interactive line wouldn't be seen until Ctrl-D); blocking Console.ReadLine returns per line.
        // The channel is unbounded (TryWrite always succeeds), and the loop stays the single writer of State.
        let inbox = Channel.CreateUnbounded<Sender * Part list>()
        // a run session's output reaches the loop as an Input through the SAME inbox a person uses — no new core path.
        Sessions.setEmitter (fun id burst -> inbox.Writer.TryWrite(Sender("session " + id), [ Text burst ]) |> ignore)
        // a backgrounded spawn's result likewise returns as an Input through the same inbox.
        Spawn.setEmitter (fun id result -> inbox.Writer.TryWrite(Sender id, [ Text result ]) |> ignore)

        let who =
            let u = Environment.UserName
            Sender(if String.IsNullOrWhiteSpace u then "you" else u)

        let readLoop () =
            try
                let mutable go = true

                while go do
                    match classifyInput (Console.ReadLine()) with
                    | Eof -> go <- false // EOF (Ctrl-D / end of piped input)
                    | Blank -> ()
                    | Say l -> inbox.Writer.TryWrite(who, [ Text l ]) |> ignore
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
                                    let parts = Image blob :: (if caption = "" then [] else [ Text caption ])
                                    inbox.Writer.TryWrite(who, parts) |> ignore
                                with ex ->
                                    log ("could not read image " + path + ": " + ex.Message)
            with ex ->
                log ("input error: " + ex.Message) // a genuine stdin I/O error (clean EOF is the Eof path above)

            inbox.Writer.Complete() // EOF or a stdin error always closes the inbox — never an orphaned loop

        // a background thread, so a blocking read can never keep the process alive after the loop rests.
        System.Threading.Thread(System.Threading.ThreadStart readLoop, IsBackground = true).Start()

        // The loop is the lifecycle owner; it ends on a closed inbox (EOF). The model governs cadence (rest /
        // scheduled wake); the process lifecycle is the runner's.
        let loop = Loop.run env inbox.Reader state wm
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
