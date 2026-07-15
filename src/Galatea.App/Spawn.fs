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
          budget: FrameBudget
          modelTimeout: TimeSpan
          reconcileTimeout: TimeSpan
          maxCadenceSteps: int
          providerAuthorityRevision: AuthorityRevision
          providerAuthorityPayload: string
          toolAuthorityRevision: AuthorityRevision
          toolAuthorityPayload: string
          // The child's complete tool surface for its genesis and curated memory. Wiring closes this over the same
          // assembly the parent surface uses, so a child's tool wiring cannot drift from the parent's.
          childTools: Genesis -> CuratedMemory -> ToolRuntime }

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
          profileSource = None
          profile = None
          createdAt = createdAt }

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
                let tools = dependencies.childTools genesis memory
                Store.registerCatalogBindings childDir tools.activation tools.catalog (ToolRegistry.bindings tools)

                let output: OutputSink =
                    { deliver =
                        fun _ text ->
                            lock gate (fun () -> captured.Add text)
                            Task.FromResult()
                      notify = fun _ -> Task.FromResult() }

                let projection =
                    { previewStanding = FileMemory.previewResolvedStanding memory
                      apply =
                        fun committedAt call outcome ->
                            task {
                                do! FileMemory.projectResolved memory committedAt call outcome
                                do! FileWake.projectResolved childDir committedAt call outcome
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
                            |> StandingMaterial
                      providerAuthorityRevision = dependencies.providerAuthorityRevision
                      toolAuthorityRevision = dependencies.toolAuthorityRevision
                      modelTimeout = dependencies.modelTimeout
                      reconcileTimeout = dependencies.reconcileTimeout
                      maxCadenceSteps = dependencies.maxCadenceSteps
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

                let! final = Loop.drive env [ input ]

                match final.block, final.semanticState.phase with
                | OperationalBlock.Ready, Rest -> ()
                | OperationalBlock.EffectBlocked callId, _ ->
                    raise (InvalidOperationException(sprintf "spawned child is blocked on effect %A" callId))
                | OperationalBlock.ModelPaused, _ ->
                    raise (InvalidOperationException "spawned child paused before reaching rest")
                | OperationalBlock.CadenceLimited limit, _ ->
                    raise (InvalidOperationException(sprintf "spawned child reached cadence limit %d" limit))
                | OperationalBlock.Ready, _ ->
                    raise (InvalidOperationException "spawned child stopped before reaching rest")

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

    let private parseArgs (ToolArgs raw) =
        let invalid = "expected exactly {task, context?}"

        match MachineJson.parseObject "spawn arguments" raw with
        | Error _ -> Error invalid
        | Ok root ->
            let names = root.EnumerateObject() |> Seq.map _.Name |> Seq.toList

            if names |> List.exists (fun name -> name <> "task" && name <> "context") then
                Error invalid
            else
                match root.TryGetProperty "task" with
                | true, task when
                    task.ValueKind = JsonValueKind.String
                    && not (String.IsNullOrWhiteSpace(task.GetString()))
                    ->
                    match root.TryGetProperty "context" with
                    | false, _ -> Ok(task.GetString(), "")
                    | true, context when context.ValueKind = JsonValueKind.String ->
                        Ok(task.GetString(), context.GetString())
                    | true, _ -> Error invalid
                | _ -> Error invalid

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
        | Ok(taskBrief, context) ->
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
