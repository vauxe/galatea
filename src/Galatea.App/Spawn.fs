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

    type Dependencies =
        { modelSession: unit -> ModelRegistry.ModelSession
          blobs: BlobStore
          clock: Clock
          admissionCapacity: FrameBudget
          contextTarget: int option
          modelTimeout: TimeSpan
          reconcileTimeout: TimeSpan
          maxCadenceSteps: int
          providerAuthorityRevision: AuthorityRevision
          providerAuthorityPayload: string
          toolAuthorityRevision: AuthorityRevision
          toolAuthorityPayload: string
          // This entry's position in the joined spawn chain. Depth is a construction fact, not ambient state:
          // the caller builds each child's tool surface one level deeper, so the bound needs no runtime context.
          depth: int
          // The child's complete tool surface for its genesis and curated memory. Wiring closes this over the same
          // assembly the parent surface uses, so a child's tool wiring cannot drift from the parent's.
          childTools: string -> Genesis -> CuratedMemory -> ToolRuntime }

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
            use modelSession = dependencies.modelSession ()
            let model = modelSession.Model

            try
                Store.init childDir
                let genesisRecord = childGenesis (dependencies.clock.now ()) childDir
                let genesis = Genesis.core genesisRecord
                Store.createGenesis childDir genesisRecord

                Store.registerAuthority
                    childDir
                    dependencies.providerAuthorityRevision
                    dependencies.providerAuthorityPayload

                Store.registerAuthority childDir dependencies.toolAuthorityRevision dependencies.toolAuthorityPayload

                let memory = FileMemory.createCurrent childDir dependencies.clock []
                let tools = dependencies.childTools childDir genesis memory
                Store.registerCatalogBindings childDir tools.activation tools.catalog (ToolRegistry.bindings tools)

                let output: OutputSink =
                    { deliver =
                        fun _ text ->
                            lock gate (fun () -> captured.Add text)
                            Task.FromResult()
                      notify = fun _ -> Task.FromResult() }

                let frameSizing =
                    FrameSizing.create dependencies.admissionCapacity dependencies.contextTarget

                let env: LoopEnv =
                    { storeDir = childDir
                      model = model
                      tools = tools
                      output = output
                      clock = dependencies.clock
                      admissionCapacity = dependencies.admissionCapacity
                      preferredCapacity = frameSizing.preferred
                      observeUsage = fun frame usage -> usage |> Option.iter (frameSizing.observe frame)
                      genesis = genesis
                      standing = FileMemory.standing memory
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
                      outcomeProjection = InstanceProjection.outcome memory childDir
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
                // Returning from runChild proves the child loop and owned filesystem cleanup completed. A timed-out model
                // call retains its transport lease until it observes cancellation; session disposal never races that lease
                // or makes the parent effect wait for uncooperative provider work.
                if Directory.Exists childDir then
                    Directory.Delete(childDir, true)
        }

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

    let private invoke (dependencies: Dependencies) (brief: string) (_: EffectAttempt) =
        task {
            let! result = runChild dependencies brief

            return ProvenStopped(ToolOutcome.returned [ Text result ])
        }

    let private preflight (dependencies: Dependencies) args =
        match parseArgs args with
        | Error detail ->
            Error
                { code = "invalid_args"
                  detail = detail }
        | Ok(taskBrief, context) ->
            if dependencies.depth >= maxDepth then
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

                Ok(invoke dependencies brief)

    let private reconcile (_: EffectAttempt) =
        Task.FromResult(
            StillUnknown "spawn scratch children have no call-linked durable recovery evidence; refusing blind replay"
        )

    let entry dependencies =
        ToolRegistry.effectfulWith "builtin/spawn:v1" schema (preflight dependencies) reconcile
