namespace Galatea.App

open System
open Galatea.Core
open Galatea.Runtime

// Shared tool-surface assembly for Program, tests, and spawned children. Callers supply external entries and inward
// readers; this module layers built-ins, binds authority, and checks the standing frame against the live catalog.
module Wiring =

    type ToolDependencies =
        { blobs: BlobStore
          memory: CuratedMemory
          spawnModel: unit -> ModelRegistry.ModelSession
          clock: Clock
          admissionCapacity: FrameBudget
          contextTarget: int option
          genesis: Genesis
          modelTimeout: TimeSpan
          reconcileTimeout: TimeSpan
          maxCadenceSteps: int
          providerAuthorityRevision: AuthorityRevision
          providerAuthorityPayload: string
          toolAuthorityRevision: AuthorityRevision
          toolAuthorityPayload: string
          externalTools: Map<string, ToolRegistry.Entry> // provisioned run (+ mcp), merged by the caller
          skillsDir: string option
          status: (unit -> ToolOutcome) option // the live-situation reader (the status built-in)
          recall: (BuiltinTools.StoredRecallRequest -> Threading.Tasks.Task<ToolOutcome>) option }

    // Guard memory against the live catalog before activating the complete tool surface.
    let private assemble
        (blobs: BlobStore)
        (admissionCapacity: FrameBudget)
        (authority: AuthorityRevision)
        (status: (unit -> ToolOutcome) option)
        (recall: (BuiltinTools.StoredRecallRequest -> Threading.Tasks.Task<ToolOutcome>) option)
        (entries: Map<string, ToolRegistry.Entry>)
        (genesis: Genesis)
        (memory: CuratedMemory)
        : ToolRuntime =
        let catalog = ref None

        let guardedMemory =
            FrameFit.guardMemory blobs admissionCapacity genesis (fun () -> catalog.Value) memory

        let tools =
            BuiltinTools.handlers guardedMemory status recall entries
            |> ToolRegistry.createWithAuthority authority

        catalog.Value <- Some tools.catalog

        let pinned = memory.readAll().GetAwaiter().GetResult() |> FileMemory.pinnedParts
        FrameFit.require admissionCapacity genesis (StandingMaterial pinned) tools.catalog
        tools

    // A child has no live shell status, but its semantic store and shared durable blobs remain exactly recallable.
    let childTools blobs admissionCapacity authority (entries: unit -> Map<string, ToolRegistry.Entry>) =
        fun childDir (genesis: Genesis) (memory: CuratedMemory) ->
            let recall = BuiltinTools.recallStored childDir blobs
            assemble blobs admissionCapacity authority None (Some recall) (entries ()) genesis memory

    let buildTools (t: ToolDependencies) : ToolRuntime =
        let withSkill =
            Map.add
                "skill"
                (ToolRegistry.immediate "builtin/skill:v1" Skills.schema (fun (ToolArgs raw) ->
                    task { return Skills.handle t.skillsDir raw }))
                t.externalTools

        // The thunk closes the recursive registry without making tool resolution dynamic: every parent and child gets
        // its own immutable ToolRuntime snapshot, while the rebuilt spawn entry retains the same contract/implementation.
        // Each child surface is constructed one spawn level deeper, so the depth bound is a construction fact.
        let rec spawnEntry depth =
            Spawn.entry
                { modelSession = t.spawnModel
                  blobs = t.blobs
                  clock = t.clock
                  admissionCapacity = t.admissionCapacity
                  contextTarget = t.contextTarget
                  modelTimeout = t.modelTimeout
                  reconcileTimeout = t.reconcileTimeout
                  maxCadenceSteps = t.maxCadenceSteps
                  providerAuthorityRevision = t.providerAuthorityRevision
                  providerAuthorityPayload = t.providerAuthorityPayload
                  toolAuthorityRevision = t.toolAuthorityRevision
                  toolAuthorityPayload = t.toolAuthorityPayload
                  depth = depth
                  childTools =
                    childTools t.blobs t.admissionCapacity t.toolAuthorityRevision (fun () ->
                        Map.add "spawn" (spawnEntry (depth + 1)) withSkill) }

        let withSpawn = Map.add "spawn" (spawnEntry 0) withSkill
        assemble t.blobs t.admissionCapacity t.toolAuthorityRevision t.status t.recall withSpawn t.genesis t.memory
