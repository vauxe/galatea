namespace Galatea.App

open System
open System.IO
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Galatea.Core
open Galatea.Runtime

// Joined, bounded delegation stays an App-owned effect. The parent Runtime opens the effect attempt before this
// adapter creates a child. A child has its own semantic store and curated memory and receives only the authored brief.
module Spawn =

    let spawnRef = ToolName "spawn"

    [<Literal>]
    let private maxDepth = 3

    // AsyncLocal follows one joined spawn chain without imposing a process-global depth across unrelated calls.
    let private depth = AsyncLocal<int>()

    type Dependencies =
        { model: ModelClient
          blobs: BlobStore
          clock: Clock
          budget: unit -> FrameBudget
          modelTimeout: TimeSpan
          reconcileTimeout: TimeSpan
          providerAuthorityRevision: AuthorityRevision
          providerAuthorityPayload: string
          toolAuthorityRevision: AuthorityRevision
          toolAuthorityPayload: string
          childEntries: unit -> Map<string, ToolRegistry.Entry> }

    let schema =
        { tool = spawnRef
          description =
            "Delegate a bounded task to a fresh helper instance and join it. The child works on a separate scratch store, does not see parent memory, and returns its result before the call completes. args: {\"task\": \"what to do\"}, plus optional {\"context\": \"what it should know\"} (none by default — isolated). A helper can itself spawn."
          schema =
            Some
                """{"type":"object","properties":{"task":{"type":"string","pattern":"\\S","description":"what the helper should do"},"context":{"type":"string","description":"what it should know (none by default — isolated)"}},"required":["task"],"additionalProperties":false}""" }

    let private childGenesis (createdAt: Instant) (childDir: string) : GenesisRecord =
        { roleIdentity = "spawn"
          projectIdentity = childDir
          constitutionSource = "spawn"
          constitution = ""
          constitutionDigest = Digest(Format.hex [||])
          profileSource = None
          profile = None
          profileDigest = None
          createdAt = createdAt }

    let private childTools (dependencies: Dependencies) (childDir: string) (genesis: Genesis) (memory: CuratedMemory) =
        let catalog = ref None

        let guardedMemory =
            FrameFit.guardMemory
                dependencies.blobs
                dependencies.budget
                genesis
                Genesis.standing
                (fun () -> catalog.Value)
                memory

        let tools =
            BuiltinTools.handlers guardedMemory dependencies.clock None None (dependencies.childEntries ())
            |> ToolRegistry.createWithAuthority dependencies.toolAuthorityRevision

        catalog.Value <- Some tools.catalog

        let pinned = memory.readAll().GetAwaiter().GetResult() |> FileMemory.pinnedParts
        FrameFit.require (dependencies.budget ()) genesis (Genesis.standing pinned) tools.catalog
        Store.registerCatalogBindings childDir tools.activation tools.catalog (ToolRegistry.bindings tools)
        tools

    let private runChild (dependencies: Dependencies) (brief: string) : Task<string> =
        let childDir =
            Path.Combine(Path.GetTempPath(), "galatea-spawn-" + Guid.NewGuid().ToString "N")

        task {
            // Keep all child IO after the parent's durable effect-attempt boundary.
            do! Task.Yield()
            let captured = Collections.Generic.List<string>()
            let gate = obj ()

            try
                Store.init childDir
                let genesisRecord = childGenesis (dependencies.clock.now ()) childDir
                let genesis = Genesis.core genesisRecord
                Store.createGenesis childDir genesisRecord State.initial

                Store.registerAuthority
                    childDir
                    dependencies.providerAuthorityRevision
                    dependencies.providerAuthorityPayload

                Store.registerAuthority childDir dependencies.toolAuthorityRevision dependencies.toolAuthorityPayload

                let memory = FileMemory.createCurrent childDir dependencies.clock []
                let tools = childTools dependencies childDir genesis memory

                let output: OutputSink =
                    { deliver =
                        fun _ text ->
                            lock gate (fun () -> captured.Add text)
                            Task.FromResult()
                      stream = ignore
                      notify = fun _ -> Task.FromResult() }

                let projection =
                    { previewStanding = FileMemory.previewResolvedStanding memory Genesis.standing
                      apply =
                        fun committedAt invocation outcome ->
                            task {
                                do! FileMemory.projectResolved memory committedAt invocation outcome
                                do! FileWake.projectResolved childDir committedAt invocation outcome
                            } }

                let env: LoopEnv =
                    { storeDir = childDir
                      model = dependencies.model
                      tools = tools
                      output = output
                      clock = dependencies.clock
                      budget = dependencies.budget
                      genesis = genesis
                      standing =
                        fun () ->
                            memory.readAll().GetAwaiter().GetResult()
                            |> FileMemory.pinnedParts
                            |> Genesis.standing
                      providerAuthorityRevision = dependencies.providerAuthorityRevision
                      toolAuthorityRevision = dependencies.toolAuthorityRevision
                      modelTimeout = dependencies.modelTimeout
                      reconcileTimeout = dependencies.reconcileTimeout
                      admitContent = Oversized.admitParts dependencies.blobs
                      admitResponse = Oversized.admitResponse dependencies.blobs
                      admitOutcome = Oversized.admitOutcome dependencies.blobs
                      responseReservation = Oversized.reservedContent
                      outcomeReservation = Oversized.reservedOutcome
                      outcomeProjection = projection
                      report = ignore }

                let input =
                    { inputId = InputId "spawn:brief"
                      principal = Principal "spawn"
                      content = [ Text brief ] }

                let! final = Loop.drive env State.initial (SemanticSeq 0L) [ input ]

                match final.blockedOnEffect, final.modelPaused, final.semanticState.phase with
                | None, false, Rest -> ()
                | Some callId, _, _ ->
                    raise (InvalidOperationException(sprintf "spawned child is blocked on effect %A" callId))
                | None, true, _ -> raise (InvalidOperationException "spawned child paused before reaching rest")
                | None, false, _ -> raise (InvalidOperationException "spawned child stopped before reaching rest")

                let result = lock gate (fun () -> String.concat "\n" (List.ofSeq captured))

                return
                    if result = "" then
                        "(the spawned task produced no output)"
                    else
                        result
            finally
                // Returning from runChild proves both the child loop and local cleanup completed. Cleanup failure is
                // deliberately not hidden; the parent Runtime records the effect as uncertain and retains its barrier.
                if Directory.Exists childDir then
                    Directory.Delete(childDir, true)
        }

    type private SpawnRequest = { brief: string; depth: int }

    type private SpawnArgs =
        | Joined of task: string * context: string
        | BackgroundRequested

    let private parseArgs (ToolArgs raw) =
        let invalid = "expected exactly {task, context?}"

        try
            use document = JsonDocument.Parse(if isNull raw then "" else raw)
            let root = document.RootElement

            if root.ValueKind <> JsonValueKind.Object then
                Error invalid
            else
                let fields = root.EnumerateObject() |> Seq.toList
                let names = fields |> List.map _.Name

                if names.Length <> (names |> Set.ofList |> Set.count) then
                    Error invalid
                elif
                    names
                    |> List.exists (fun name -> name <> "task" && name <> "context" && name <> "background")
                then
                    Error invalid
                else
                    match root.TryGetProperty "task" with
                    | true, task when
                        task.ValueKind = JsonValueKind.String
                        && not (String.IsNullOrWhiteSpace(task.GetString()))
                        ->
                        match root.TryGetProperty "background" with
                        | true, background when background.ValueKind = JsonValueKind.True -> Ok BackgroundRequested
                        | true, _ -> Error invalid
                        | false, _ ->
                            match root.TryGetProperty "context" with
                            | false, _ -> Ok(Joined(task.GetString(), ""))
                            | true, context when context.ValueKind = JsonValueKind.String ->
                                Ok(Joined(task.GetString(), context.GetString()))
                            | true, _ -> Error invalid
                    | _ -> Error invalid
        with
        | :? JsonException
        | :? ArgumentNullException -> Error invalid

    let private invoke (dependencies: Dependencies) (request: SpawnRequest) (_: EffectAttempt) =
        task {
            depth.Value <- request.depth + 1

            try
                let! result = runChild dependencies request.brief

                return
                    { outcome = ToolOutcome.returned [ Text result ]
                      quiescence = ProvenStopped }
            finally
                depth.Value <- request.depth
        }

    let private preflight (dependencies: Dependencies) args =
        match parseArgs args with
        | Error detail ->
            Error
                { code = "invalid_args"
                  detail = detail }
        | Ok BackgroundRequested ->
            Error
                { code = "background_unavailable"
                  detail = "background spawn has no honest lifetime; use joined spawn" }
        | Ok(Joined(taskBrief, context)) ->
            let currentDepth = depth.Value

            if currentDepth >= maxDepth then
                Error
                    { code = "resource_limit"
                      detail = sprintf "spawn nested too deep (depth %d)" maxDepth }
            else
                let brief =
                    taskBrief
                    + if context = "" then
                          ""
                      else
                          "\n\nContext supplied:\n" + context

                Ok(invoke dependencies { brief = brief; depth = currentDepth })

    let private reconcile (_: EffectAttempt) =
        Task.FromResult(
            StillUnknown "spawn scratch children have no call-linked durable recovery evidence; refusing blind replay"
        )

    let entry dependencies =
        ToolRegistry.effectfulWith "builtin/spawn:v1" schema (preflight dependencies) reconcile
