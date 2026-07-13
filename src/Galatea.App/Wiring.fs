namespace Galatea.App

open System
open Galatea.Core
open Galatea.Runtime

// The ONE assembly of the tool surface — Program and the test harness both call this, so the wiring can't drift
// between them. Given the owner's provisioned external tools (+ any mounted MCP, already merged by the caller), it
// layers `spawn` and `skill` on and puts the inward built-ins (recall / status / find_tool) on top. The loop applies
// the one outcome bound after invocation/reconciliation. Caller-supplied boundaries — ui, model, status / recall
// readers, the LoopEnv record itself — stay with each caller (and its fields are compiler-checked, so they can't
// silently drift the way the assembly logic below could).
module Wiring =

    type ToolDependencies =
        { blobs: BlobStore
          memory: CuratedMemory
          spawnModel: ModelClient
          clock: Clock
          budget: unit -> FrameBudget
          genesis: Genesis
          standingForPinned: ContentPart list -> StandingMaterial
          modelTimeout: TimeSpan
          reconcileTimeout: TimeSpan
          providerAuthorityRevision: AuthorityRevision
          providerAuthorityPayload: string
          toolAuthorityRevision: AuthorityRevision
          toolAuthorityPayload: string
          externalTools: Map<string, ToolRegistry.Entry> // provisioned run (+ mcp), merged by the caller
          skillsDir: string // "" = no skill tool
          status: (unit -> ToolOutcome) option // the live-situation reader (the status built-in)
          recall: (BuiltinTools.RecallFilter -> Threading.Tasks.Task<ToolOutcome>) option }

    let buildTools (t: ToolDependencies) : ToolRuntime =
        let catalog = ref None

        let memory =
            FrameFit.guardMemory t.blobs t.budget t.genesis t.standingForPinned (fun () -> catalog.Value) t.memory

        let withSkill =
            Map.add
                "skill"
                (ToolRegistry.immediate "builtin/skill:v1" Skills.schema (fun (ToolArgs raw) ->
                    task { return Skills.handle t.skillsDir raw }))
                t.externalTools

        // The thunk closes the recursive registry without making tool resolution dynamic: every parent and child gets
        // its own immutable ToolRuntime snapshot, while the rebuilt spawn entry retains the same contract/implementation.
        let rec spawnEntry () =
            Spawn.entry
                { model = t.spawnModel
                  blobs = t.blobs
                  clock = t.clock
                  budget = t.budget
                  modelTimeout = t.modelTimeout
                  reconcileTimeout = t.reconcileTimeout
                  providerAuthorityRevision = t.providerAuthorityRevision
                  providerAuthorityPayload = t.providerAuthorityPayload
                  toolAuthorityRevision = t.toolAuthorityRevision
                  toolAuthorityPayload = t.toolAuthorityPayload
                  childEntries = fun () -> Map.add "spawn" (spawnEntry ()) withSkill }

        let withSpawn = Map.add "spawn" (spawnEntry ()) withSkill

        let tools =
            BuiltinTools.handlers memory t.clock t.status t.recall withSpawn
            |> ToolRegistry.createWithAuthority t.toolAuthorityRevision

        let currentCatalog = tools.catalog
        catalog.Value <- Some currentCatalog

        let currentPinned =
            t.memory.readAll().GetAwaiter().GetResult() |> FileMemory.pinnedParts

        FrameFit.require (t.budget ()) t.genesis (t.standingForPinned currentPinned) currentCatalog
        tools
