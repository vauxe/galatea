module Galatea.App.Program

open System
open System.Globalization
open System.IO
open System.Threading.Tasks
open Galatea.Core
open Galatea.Runtime

// One directory holds the durable instance store, rebuildable projections, blobs, and its writer lock. main resolves
// it from --store or the (role, project) convention; see docs/layout-and-config.md.
type CliOptions =
    { role: string option
      project: string option
      store: string option
      config: string option }

// The command line has one interpretation: four optional, unique `--key value` pairs. Reject the complete invocation
// when any token is unknown, positional, duplicated, or missing its value; partial parsing could silently retain a
// different role, store, or authority configuration than the owner requested.
let parseArgs (argv: string[]) : CliOptions =
    let known = Set.ofList [ "role"; "project"; "store"; "config" ]

    let rec parse index values =
        if index >= argv.Length then
            values
        else
            let token = argv.[index]

            if not (token.StartsWith("--", StringComparison.Ordinal)) then
                raise (FormatException(sprintf "Unexpected positional argument '%s'." token))

            let name = token.Substring 2

            if not (Set.contains name known) then
                raise (FormatException(sprintf "Unknown option '%s'." token))

            if Map.containsKey name values then
                raise (FormatException(sprintf "Option '--%s' was specified more than once." name))

            if
                index + 1 >= argv.Length
                || argv.[index + 1].StartsWith("--", StringComparison.Ordinal)
            then
                raise (FormatException(sprintf "Option '--%s' requires a value." name))

            let value = argv.[index + 1]

            if String.IsNullOrWhiteSpace value then
                raise (FormatException(sprintf "Option '--%s' requires a non-empty value." name))

            parse (index + 2) (Map.add name value values)

    let values = parse 0 Map.empty

    { role = Map.tryFind "role" values
      project = Map.tryFind "project" values
      store = Map.tryFind "store" values
      config = Map.tryFind "config" values }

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

// Blank option values were already rejected by parseArgs; these resolvers trust that boundary.
let resolveRole (explicitRole: string option) : (string * string) option =
    match explicitRole with
    | Some r -> Some(Layout.roleNameAndDir r)
    | None ->
        let rolesDir = Layout.rolesDir ()
        let defaultRole = Path.Combine(rolesDir, "default")

        if isRoleDir defaultRole then
            Some("default", defaultRole)
        else
            None

let resolveStore (explicitStore: string option) (roleIdentity: string) (project: string) : string =
    match explicitStore with
    | Some s -> Path.GetFullPath s
    | None -> Layout.derivedStore roleIdentity project

type InstanceSelection =
    { roleName: string
      roleDir: string
      roleIdentity: string
      project: string }

let private requireRecordedAbsolutePath (field: string) (path: string) =
    if String.IsNullOrWhiteSpace path || not (Path.IsPathFullyQualified path) then
        raise (FormatException(sprintf "Recorded genesis %s must be an absolute path." field))

    let normalized = Path.GetFullPath path

    if not (String.Equals(normalized, path, StringComparison.Ordinal)) then
        raise (FormatException(sprintf "Recorded genesis %s must be a normalized absolute path." field))

    normalized

let private recordedRoleDirectory (genesis: GenesisRecord) =
    let source =
        requireRecordedAbsolutePath "constitutionSource" genesis.constitutionSource

    let roleDir =
        match Path.GetDirectoryName source with
        | null
        | "" -> raise (FormatException "Recorded genesis constitutionSource has no parent directory.")
        | directory -> directory

    match genesis.profileSource with
    | Some profileSource ->
        let profileSource = requireRecordedAbsolutePath "profileSource" profileSource

        if not (String.Equals(Path.GetDirectoryName profileSource, roleDir, StringComparison.Ordinal)) then
            raise (FormatException "Recorded genesis seed sources do not belong to one role directory.")
    | None -> ()

    if Layout.looksLikePath genesis.roleIdentity then
        let recordedIdentity =
            requireRecordedAbsolutePath "roleIdentity" genesis.roleIdentity

        let identityDir = Path.TrimEndingDirectorySeparator recordedIdentity
        let sourceDir = Path.TrimEndingDirectorySeparator roleDir

        if not (String.Equals(identityDir, sourceDir, StringComparison.Ordinal)) then
            raise (FormatException "Recorded genesis roleIdentity conflicts with constitutionSource.")

    roleDir

let resolveNewInstance
    (cwd: string)
    (explicitRole: string option)
    (explicitProject: string option)
    : InstanceSelection =
    let project = explicitProject |> Option.defaultValue cwd |> Path.GetFullPath

    let roleName, roleDir =
        match resolveRole explicitRole with
        | Some role -> role
        | None ->
            raise (
                FormatException(
                    sprintf
                        "No role configured; pass --role <name-or-path> or create %s."
                        (Path.Combine(Layout.rolesDir (), "default", "constitution.md"))
                )
            )

    let roleIdentity =
        explicitRole |> Option.map Layout.roleIdentity |> Option.defaultValue "default"

    { roleName = roleName
      roleDir = roleDir
      roleIdentity = roleIdentity
      project = project }

let resolveExistingExplicitInstance
    (assertedRole: string option)
    (assertedProject: string option)
    (genesis: GenesisRecord)
    : InstanceSelection =
    if String.IsNullOrWhiteSpace genesis.roleIdentity then
        raise (FormatException "Recorded genesis roleIdentity must not be empty.")

    let roleDir = recordedRoleDirectory genesis
    let project = requireRecordedAbsolutePath "projectIdentity" genesis.projectIdentity

    assertedRole
    |> Option.iter (fun role ->
        let asserted = Layout.roleIdentity role

        if not (String.Equals(asserted, genesis.roleIdentity, StringComparison.Ordinal)) then
            raise (
                FormatException(
                    sprintf "--role asserts '%s', but the existing store records '%s'." asserted genesis.roleIdentity
                )
            ))

    assertedProject
    |> Option.iter (fun selectedProject ->
        let asserted = Layout.projectIdentity selectedProject

        if not (String.Equals(asserted, genesis.projectIdentity, StringComparison.Ordinal)) then
            raise (
                FormatException(
                    sprintf
                        "--project asserts '%s', but the existing store records '%s'."
                        asserted
                        genesis.projectIdentity
                )
            ))

    let roleName =
        if Layout.looksLikePath genesis.roleIdentity then
            let leaf = Path.GetFileName(roleDir.TrimEnd(Path.DirectorySeparatorChar, '/'))
            if leaf = "" then "role" else leaf
        else
            genesis.roleIdentity

    { roleName = roleName
      roleDir = roleDir
      roleIdentity = genesis.roleIdentity
      project = project }

let resolveSkillsDirectory (roleDir: string) (config: SkillConfig) : string option =
    match config with
    | SkillConfig.RoleDirectory ->
        let directory = Path.Combine(roleDir, "skills")
        if Directory.Exists directory then Some directory else None
    | SkillConfig.Disabled -> None
    | SkillConfig.OwnerDirectory directory -> Some directory

// Owner authority comes only from the user's config root or a file selected explicitly for this invocation. Project
// selection chooses instance identity and an already-authorized run baseline; it never grants provider or tool reach.
let ownerConfigFiles (explicitConfig: string option) : string list * string option =
    [ Layout.configFile (); Layout.configLocalFile () ], explicitConfig |> Option.map Path.GetFullPath

// Operational logging is the shell's, not the model's: stderr, so the expressed output (stdout) stays clean.
let private log (msg: string) = eprintfn "galatea: %s" msg

[<EntryPoint>]
let main argv =
    let cwd = Directory.GetCurrentDirectory()

    let options =
        try
            parseArgs argv
        with :? FormatException as ex ->
            log ("arguments rejected — " + ex.Message)
            exit 1

    let resolveLayout action =
        try
            action ()
        with :? FormatException as ex ->
            log ("layout rejected — " + ex.Message)
            exit 1

    // Without --store, role and project select a convention-derived store. With --store, an existing genesis selects
    // them instead; CLI role/project values become assertions. Defer that branch until the store is locked and read.
    let explicitStore = options.store

    let newDerivedInstance, storeDir =
        resolveLayout (fun () ->
            match explicitStore with
            | Some store -> None, Path.GetFullPath store
            | None ->
                let selected = resolveNewInstance cwd options.role options.project
                Some selected, resolveStore None selected.roleIdentity selected.project)

    // Merge user config, its local override, then explicit --config; later top-level domains replace earlier ones.
    let loadedConfig =
        try
            let optionalConfigFiles, requiredConfigFile = ownerConfigFiles options.config
            Config.loadOwnerFiles optionalConfigFiles requiredConfigFile
        with :? FormatException as ex ->
            log ("configuration rejected — " + ex.Message)
            exit 1

    let ownerConfig = loadedConfig |> Option.defaultValue Config.defaults

    let clock = SystemClock.create ()
    let output = ConsoleUi.create ()
    let lastUsage: ModelUsage option ref = ref None
    let limits = ownerConfig.limits

    // Resolve only owner-provided configuration before committing genesis. Provider IO starts only inside a recorded
    // model attempt; startup never performs an unrecorded metadata request.
    let resolvedModel =
        try
            loadedConfig |> Option.map (fun config -> ModelRegistry.resolve config.model)
        with :? FormatException as ex ->
            log ("configuration rejected — " + ex.Message)
            exit 1

    match resolvedModel with
    | Some resolved when ownerConfig.model.active.IsSome && not resolved.canUseProvider ->
        log (
            "configuration rejected — "
            + (resolved.readinessError |> Option.defaultValue "active provider is unavailable")
        )

        exit 1
    | _ -> ()

    let modelConfig = ownerConfig.model

    let contextTarget = resolvedModel |> Option.bind _.contextTarget

    // The hard capacity is finite from the first call. Provider usage later calibrates only a smaller preferred history
    // projection; it never expands this admission boundary or claims to reproduce a provider tokenizer.
    let effectiveUnits =
        match contextTarget with
        | Some target -> int (min (int64 target * 3L) (int64 Int32.MaxValue))
        | None -> 24000

    let admissionCapacity: FrameBudget = { units = effectiveUnits }
    let frameSizing = FrameSizing.create admissionCapacity contextTarget

    // Single-writer store lock: one process per store. Held for the whole run; the OS releases it on exit/crash.
    use storeLock =
        match Store.acquireLock storeDir with
        | Ok handle -> handle
        | Error error ->
            log (sprintf "cannot acquire the store lock %s — %s" storeDir error.Message)
            exit 1

    // An explicit state database can be inspected only after the writer lock is held. Avoid creating a new database
    // until the role required for its genesis has been resolved.
    let stateExists = File.Exists(Store.statePath storeDir)

    if stateExists then
        Store.init storeDir

    let existingGenesis =
        match explicitStore with
        | Some _ when stateExists -> Store.readGenesis storeDir
        | _ -> None

    let instance =
        resolveLayout (fun () ->
            match newDerivedInstance, existingGenesis with
            | Some selected, _ -> selected
            | None, Some genesis -> resolveExistingExplicitInstance options.role options.project genesis
            | None, None -> resolveNewInstance cwd options.role options.project)

    // Environment-sensitive tool defaults use the selected instance project. For an existing explicit store this is
    // the recorded project, never the current process directory.
    let toolResolution = ExternalTools.resolve instance.project ownerConfig.tools

    log (sprintf "role — %s (%s); project %s" instance.roleName instance.roleDir instance.project)

    if not stateExists then
        Store.init storeDir

    let genesisRecord =
        Genesis.openOrCreate
            instance.roleIdentity
            instance.project
            instance.roleDir
            storeDir
            (clock.now ())
            (fun candidate ->
                let initialPinned =
                    candidate.profile
                    |> Option.map (Text >> List.singleton)
                    |> Option.defaultValue []

                FrameFit.require
                    admissionCapacity
                    (Genesis.core candidate)
                    (StandingMaterial initialPinned)
                    (ToolCatalog.create []))

    let coreGenesis = Genesis.core genesisRecord

    // Every existing store keeps the role-local source fixed by genesis; malformed recorded paths fail closed.
    let genesisRoleDir = resolveLayout (fun () -> recordedRoleDirectory genesisRecord)

    let startupRecovery = Persistence.recover storeDir
    let startupWatermark = startupRecovery.state.head

    let blockingEffectAtStartup =
        match startupRecovery.block with
        | Persistence.RecoveredBlock.EffectBlocked attempt -> Some attempt
        | Persistence.RecoveredBlock.Ready
        | Persistence.RecoveredBlock.ModelPaused -> None

    Genesis.project storeDir genesisRecord
    let blobs = FileBlobStore.create storeDir

    // Semantic history plus genesis is authoritative. Repair derived projections before provider/tool activation so a
    // crash after semantic commit cannot lose a memory edit or scheduled wake.
    if FileWake.reconcileStore storeDir then
        log "wakes — rebuilt the scheduled-wake projection from semantic history"

    let memoryReconciliation = FileMemory.reconcileStore storeDir genesisRecord

    if not (List.isEmpty memoryReconciliation.repaired) then
        log (
            sprintf
                "memory — repaired %d missing/unreadable/drifted file(s) from the ledger: %s"
                (List.length memoryReconciliation.repaired)
                (String.concat ", " memoryReconciliation.repaired)
        )

    if not (List.isEmpty memoryReconciliation.unreconciled) then
        eprintfn
            "galatea: %d memory file(s) not current: %s — moved under memory/unreconciled; recall scope:history holds the edit ledger"
            (List.length memoryReconciliation.unreconciled)
            (String.concat ", " memoryReconciliation.unreconciled)

    // The live view is derived from the authority ledger once, then advanced only by committed tool execution.
    // memory/*.md remains a repaired human-readable projection and is never read as runtime authority.
    let memory = FileMemory.createCurrent storeDir clock memoryReconciliation.current

    // Provider readiness is decided once before the store opens. An explicit provider selection either resolves or
    // rejects startup; only an absent selection uses the local stub.
    let activeKindName = resolvedModel |> Option.bind (fun r -> r.activeKindName)

    let providerLabel () =
        ModelRegistry.providerLabel modelConfig.active activeKindName

    let canUseProvider =
        match resolvedModel with
        | Some r -> r.canUseProvider
        | None -> false

    let modelCallHardCap = TimeSpan.FromSeconds limits.modelTimeoutSec

    let modelSessionFactory =
        match resolvedModel with
        | Some r when r.canUseProvider ->
            log ("model — " + providerLabel ())

            ModelRegistry.sessionFactoryFromResolvedConfig limits.maxResponseBytes modelCallHardCap blobs modelConfig
        | Some _ ->
            log "model — stub (no active provider selected)"
            fun () -> new ModelRegistry.ModelSession(ModelRegistry.stub, ignore)
        | None ->
            log
                "model — stub (no owner provider config; copy galatea.config.example.json to the user config root or pass --config)"

            fun () -> new ModelRegistry.ModelSession(ModelRegistry.stub, ignore)

    use unboundModelSession = modelSessionFactory ()
    let unboundModel = unboundModelSession.Model

    let skillsDir = resolveSkillsDirectory genesisRoleDir ownerConfig.skills

    let initialBinding = unboundModel.binding

    let authorities =
        Authority.derive modelConfig.active (Config.activeProvider modelConfig) initialBinding skillsDir toolResolution

    Store.registerAuthority storeDir authorities.providerRevision authorities.providerPayload
    Store.registerAuthority storeDir authorities.toolRevision authorities.toolPayload
    let model = ModelRegistry.authorize authorities.providerRevision unboundModel

    let spawnModelSession () =
        modelSessionFactory ()
        |> ModelRegistry.authorizeSession authorities.providerRevision

    use processHost = new ProcessSessions.Host()
    let onProcessExit = EventHandler(fun _ _ -> processHost.Dispose())
    AppDomain.CurrentDomain.ProcessExit.AddHandler onProcessExit

    use processExitRegistration =
        { new IDisposable with
            member _.Dispose() =
                AppDomain.CurrentDomain.ProcessExit.RemoveHandler onProcessExit }

    let provisioned, toolWarnings = ExternalTools.provision processHost toolResolution

    for w in toolWarnings do
        log w

    let mcpCallTimeout = TimeSpan.FromSeconds limits.mcpTimeoutSec
    // Reconciliation queries are bounded independently of live invocation. Adapters own their execution deadlines; the
    // loop never fabricates quiescence by timing out an invocation task.
    let reconcileTimeout = TimeSpan.FromSeconds(limits.mcpTimeoutSec + 60.0)

    // Mount any MCP servers (blocking at startup: start + initialize + tools/list, under a deadline so a broken
    // server can't hang startup; a failed mount kills its process and costs only that server). Their tools join
    // the catalog as data — covering the open universe of MCP tools (and other agents) with no core change.
    let mcpClients = ResizeArray<Mcp.Client>()

    let disposeMcpClients () =
        for client in mcpClients do
            try
                client.dispose ()
            with error ->
                log (sprintf "mcp — client cleanup failed (%s)" error.Message)

        mcpClients.Clear()

    use mcpCleanup =
        { new IDisposable with
            member _.Dispose() = disposeMcpClients () }

    let mountMcp (grant: ResolvedMcpTool) =
        // Guard transport construction + mount: spawning a stdio server (Process.Start) throws if the command is
        // missing / not executable, and that happens BEFORE mount's own try. Parsing already proved that exactly one
        // transport exists. mount applies its 30s handshake deadline + cleanup; per-CALL eviction uses the generous MCP
        // deadline (NOT the model-call timeout) so a long-running sub-agent tool is not evicted mid-work.
        let label, isHttp =
            match grant.transport with
            | McpStdio(command, _) -> command, false
            | McpStreamableHttp url -> url, true

        try
            let mounted =
                match grant.transport with
                | McpStdio(command, args) ->
                    Mcp.mount
                        blobs
                        grant.prefix
                        (TimeSpan.FromSeconds 30.0)
                        mcpCallTimeout
                        (Mcp.stdioTransport limits.maxResponseBytes command args)
                | McpStreamableHttp url ->
                    Mcp.mountHttp
                        blobs
                        grant.prefix
                        (TimeSpan.FromSeconds 30.0)
                        mcpCallTimeout
                        limits.maxResponseBytes
                        url

            let entries, client = mounted.GetAwaiter().GetResult()

            mcpClients.Add client

            log (
                sprintf
                    "mcp — initialized %d candidate tools from '%s' (prefix %s)"
                    (List.length entries)
                    label
                    grant.prefix
            )

            if isHttp then
                log (
                    sprintf
                        "mcp — endpoint '%s' is owner-trusted and its results are untrusted input; mount only endpoints you trust"
                        label
                )
            else
                // Symmetric honesty with `run`: a mounted stdio server is an external process with this
                // process's full privileges and can reach the store; its results are untrusted input.
                log (
                    sprintf
                        "mcp — command '%s' runs UNCONFINED (full process privileges, can reach the store) and its results are untrusted input; mount only servers you trust"
                        label
                )

            entries
        with ex ->
            log (sprintf "mcp — failed to mount '%s' (%s); skipping it" label ex.Message)
            []

    let mcpEntries =
        if Option.isSome blockingEffectAtStartup then
            log "mcp — activation skipped while a durable effect still requires reconciliation"
            []
        else
            toolResolution
            |> List.choose (function
                | McpCapability grant -> Some grant
                | UnconfinedRun _ -> None)
            |> List.collect mountMcp

    // One ambiguous discovered name invalidates the MCP catalog candidate. Dispose every mounted MCP client and publish
    // none of their bindings; the independently configured run capability remains available.
    let externalEntries =
        match ExternalTools.mergeUnique provisioned mcpEntries with
        | Ok entries -> entries
        | Error name ->
            log (sprintf "mcp — catalog rejected because tool name '%s' is ambiguous; no MCP tools published" name)
            disposeMcpClients ()
            provisioned
    // Wiring.buildTools is shared with tests and spawned children; externalEntries remains the unwrapped merged map.

    // The `status` inward built-in: the loop feeds a live snapshot into this ref each fold; the reader renders it
    // together with the sources the App holds (armed wakes, the clock, the model, and substrate disk).
    let statusSnapshot = ref RuntimeStatus.empty
    // Report the model the runtime is actually running. A configured provider was already proven ready; only an absent
    // provider selection reaches the stub branch.
    let modelDesc =
        match resolvedModel with
        | None -> "stub (no config)"
        | Some _ ->
            if canUseProvider then
                Config.activeProvider modelConfig
                |> Option.map (fun p -> p.model)
                |> Option.defaultValue "stub"
            else
                "stub"

    let renderStatus () : ToolOutcome =
        let rs = statusSnapshot.Value
        let (Instant nowMs) = clock.now ()

        let cadence =
            match rs.cadence with
            | RuntimeCadence.AtRest -> "at rest"
            | RuntimeCadence.ModelActive -> "model active"
            | RuntimeCadence.ToolsActive pending -> sprintf "tools active (%d pending)" pending
            | RuntimeCadence.ModelPaused -> "model paused"
            | RuntimeCadence.EffectBlocked(ToolCallId(SemanticSeq reply, index)) ->
                sprintf "effect %d:%d blocked" reply index
            | RuntimeCadence.CadenceLimited limit -> sprintf "cadence limited (%d actions)" limit

        let wakes =
            try
                Store.readWakes storeDir
                |> List.map (fun (Instant w) -> w.ToString CultureInfo.InvariantCulture)
            with _ ->
                [ "(unavailable)" ] // never let status Fault on a transient substrate hiccup

        let disk =
            try
                let root = Path.GetPathRoot(Path.GetFullPath storeDir)
                let di = DriveInfo(if String.IsNullOrEmpty root then "/" else root)
                sprintf "%d MB free" (di.AvailableFreeSpace / 1_000_000L)
            with _ ->
                "unknown"

        ToolOutcome.returned
            [ Text(
                  String.concat
                      "\n"
                      [ "store: " + storeDir
                        "model: " + modelDesc
                        sprintf "now: %d (epoch ms)" nowMs
                        "cadence: " + cadence
                        "armed wakes: "
                        + if List.isEmpty wakes then
                              "none"
                          else
                              String.concat ", " wakes
                        (let (SemanticSeq watermark) = rs.watermark in sprintf "watermark: %d" watermark)
                        "tokens (last model call): "
                        + match lastUsage.Value with
                          | None -> "n/a"
                          | Some usage -> ModelCommon.formatUsage usage
                        "substrate: disk " + disk ]
              ) ]

    // The full tool surface. The loop admits every result against its actual candidate frame; tools do not guess a size.
    let tools =
        Wiring.buildTools
            { blobs = blobs
              memory = memory
              spawnModel = spawnModelSession
              clock = clock
              admissionCapacity = admissionCapacity
              contextTarget = contextTarget
              genesis = coreGenesis
              modelTimeout = modelCallHardCap
              maxCadenceSteps = limits.maxCadenceSteps
              reconcileTimeout = reconcileTimeout
              providerAuthorityRevision = authorities.providerRevision
              providerAuthorityPayload = authorities.providerPayload
              toolAuthorityRevision = authorities.toolRevision
              toolAuthorityPayload = authorities.toolPayload
              externalTools = externalEntries
              skillsDir = skillsDir
              status = Some renderStatus
              recall = Some(BuiltinTools.recallStored storeDir blobs) }

    let catalog = tools.catalog

    if Option.isNone blockingEffectAtStartup then
        Store.registerCatalogBindings storeDir tools.activation catalog (ToolRegistry.bindings tools)

    let externalToolCount = Map.count externalEntries

    if externalToolCount > 0 then
        log (sprintf "tools — %d external tools available" externalToolCount)

    let env: LoopEnv =
        { storeDir = storeDir
          model = model
          tools = tools
          output = output
          clock = clock
          admissionCapacity = admissionCapacity
          preferredCapacity = frameSizing.preferred
          observeUsage =
            fun frame usage ->
                lastUsage.Value <- usage
                usage |> Option.iter (frameSizing.observe frame)
          genesis = coreGenesis
          standing = FileMemory.standing memory
          providerAuthorityRevision = authorities.providerRevision
          toolAuthorityRevision = authorities.toolRevision
          modelTimeout = modelCallHardCap
          reconcileTimeout = reconcileTimeout
          maxCadenceSteps = limits.maxCadenceSteps
          admitContent = Oversized.admitParts blobs
          admitResponse = Oversized.admitResponse blobs
          admitOutcome = Oversized.admitOutcome blobs
          responseReservation = Oversized.reservedContent
          outcomeReservation = Oversized.reservedOutcome
          outcomeProjection = InstanceProjection.outcome memory storeDir
          report = fun rs -> statusSnapshot.Value <- rs }

    let exitCode =
        (task {
            let (SemanticSeq watermarkValue) = startupWatermark
            log (sprintf "awake — %s (watermark %d). Type to talk; Ctrl-D to let it rest." storeDir watermarkValue)

            // stdin → inbox on a dedicated background thread, isolating an indefinitely blocked synchronous console read.
            // The reader thread waits when the finite ingress queue is full. Queued input remains adapter-owned until
            // the loop admits it to semantic history.
            let inbox = ConsoleUi.createInbox limits.ingressCapacity
            use stdin = Console.OpenStandardInput()

            let readInput =
                BoundedIO.utf8LineReader limits.maxIngressBytes "console input" stdin

            let ingress id principal content =
                { inputId = InputId id
                  principal = principal
                  content = content }

            let reportUnadmitted input =
                let (InputId inputId) = input.inputId
                log (sprintf "input not admitted — runtime stopped before %s entered semantic history" inputId)

            let enqueue input =
                ConsoleUi.enqueue inbox reportUnadmitted input |> _.GetAwaiter().GetResult()

            let who =
                let u = Environment.UserName
                let principal = Principal(if String.IsNullOrWhiteSpace u then "you" else u)

                if Principal.isValid principal then
                    principal
                else
                    invalidOp (sprintf "console principal must be 1..%d UTF-8 bytes" Principal.maxUtf8Bytes)

            let readLoop () =
                try
                    let mutable go = true

                    while go do
                        let line = readInput().GetAwaiter().GetResult()

                        match line |> Option.map classifyInput |> Option.defaultValue Eof with
                        | Eof -> go <- false // EOF (Ctrl-D / end of piped input)
                        | Blank -> ()
                        | Say l ->
                            let input = ingress ("console:" + Guid.NewGuid().ToString "N") who [ Text l ]

                            if not (enqueue input) then
                                go <- false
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
                                        let bytes = BoundedIO.readFile limits.maxIngressBytes "image input" path
                                        let blob = (blobs.put mt bytes).GetAwaiter().GetResult() // durable before the event
                                        let parts = Image blob :: if caption = "" then [] else [ Text caption ]
                                        let input = ingress ("console:" + Guid.NewGuid().ToString "N") who parts

                                        if not (enqueue input) then
                                            go <- false
                                    with ex ->
                                        log ("could not read image " + path + ": " + ex.Message)
                with ex ->
                    log ("input error: " + ex.Message) // a genuine stdin I/O error (clean EOF is the Eof path above)

                ConsoleUi.complete inbox // EOF or a stdin error always closes the inbox.

            // a background thread, so a blocking read can never keep the process alive after the loop rests.
            Threading.Thread(Threading.ThreadStart readLoop, IsBackground = true).Start()

            // The loop is the lifecycle owner; it ends on a closed inbox (EOF) or a durable effect barrier that requires
            // reconciliation. The model governs cadence (rest / scheduled wake); the process lifecycle is the runner's.
            let! final =
                ConsoleUi.runAndDrain inbox reportUnadmitted (fun () ->
                    Loop.runRecovered env startupRecovery (ConsoleUi.reader inbox))

            match final.block, final.semanticState.phase with
            | OperationalBlock.EffectBlocked(ToolCallId(SemanticSeq replySequence, index)), _ ->
                log (sprintf "blocked — effect %d:%d still requires reconciliation; not at rest." replySequence index)
                return 2
            | OperationalBlock.ModelPaused, _ ->
                log "paused — a model step is still due; not at rest."
                return 2
            | OperationalBlock.CadenceLimited limit, _ ->
                log (sprintf "limited — %d cadence actions completed; semantic work is still due." limit)
                return 2
            | OperationalBlock.Ready, Rest ->
                log "at rest." // EOF closed the inbox (via the read thread), which ended the loop
                return 0
            | OperationalBlock.Ready, _ ->
                log "stopped — semantic work is still due; not at rest."
                return 2
        })
            .GetAwaiter()
            .GetResult()

    exitCode
