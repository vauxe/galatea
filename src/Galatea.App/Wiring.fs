namespace Galatea.App

open System
open Galatea.Core
open Galatea.Runtime

// The ONE assembly of the tool surface — Program and the test harness both call this, so the wiring can't drift
// between them. Given the owner's provisioned external tools (+ any mounted MCP, already merged by the caller), it
// layers `spawn` and `skill` on and puts the inward built-ins (recall / status / find_tool) on top. The loop applies
// the one outcome bound after invocation/reconciliation. Caller-supplied boundaries — ui, model, status / recall
// readers, the Env record itself — stay with each caller (and the Env's fields are compiler-checked, so they can't
// silently drift the way the assembly logic below could).
module Wiring =

    type Tooling =
        { blobs: BlobStore
          memory: Memory
          spawnModel: Model // the model a spawned child uses (the same model as the parent)
          clock: Clock
          armWake: Instant -> unit // arm a durable scheduled wake (the `wake` tool's handler reaches it; Store.armWake bound to the store dir)
          budget: unit -> Budget
          frameForPinned: ContentPart list -> Genesis
          modelTimeout: TimeSpan
          toolTimeout: TimeSpan // the generous per-tool-call backstop (Loop.Env.toolTimeout), passed to a spawned child's loop
          authorityRevision: Revision
          authorityPayload: string
          externalTools: Map<string, ToolDefinition * ToolRegistry.Handler> // provisioned run (+ mcp), merged by the caller
          toolAccess: ToolAccessConfig list // external entries provisioned independently for each child
          skillsDir: string // "" = no skill tool
          status: (unit -> ToolOutcome) option // the live-situation reader (the status built-in)
          recall: (BuiltinTools.RecallFilter -> Threading.Tasks.Task<ToolOutcome>) option }

    let private toolAccessToolNames = Set.singleton "run"

    // `spawn` is always available. Parent handlers are wrapped once below; a child re-provisions ToolAccess tools against
    // its own store before wrapping them.
    let buildTools (t: Tooling) : Tools =
        let catalog = ref None

        let memory =
            FrameFit.guardMemory t.blobs t.budget t.frameForPinned (fun () -> catalog.Value) t.memory

        let spawnSharedTools: Map<string, ToolDefinition * ToolRegistry.Handler> ref =
            ref Map.empty

        let spawnDeps: Spawn.Deps =
            { model = t.spawnModel
              blobs = t.blobs
              clock = t.clock
              toolAccess = t.toolAccess
              budget = t.budget
              modelTimeout = t.modelTimeout
              toolTimeout = t.toolTimeout
              authorityRevision = t.authorityRevision
              authorityPayload = t.authorityPayload
              sharedTools = spawnSharedTools }

        let withSpawn =
            Map.add "spawn" (Spawn.schema, Spawn.handler spawnDeps) t.externalTools

        let withSkill =
            Map.add "skill" (Skills.schema, (fun (Args raw) -> task { return Skills.handle t.skillsDir raw })) withSpawn

        spawnSharedTools.Value <-
            withSkill
            |> Map.filter (fun name _ -> not (Set.contains name toolAccessToolNames))

        let tools =
            BuiltinTools.handlers memory t.clock t.armWake t.status t.recall withSkill
            |> ToolRegistry.createWithAuthority t.authorityRevision

        let currentCatalog = tools.catalog ()
        catalog.Value <- Some currentCatalog

        let currentPinned =
            t.memory.readAll().GetAwaiter().GetResult() |> FileMemory.pinnedParts

        FrameFit.require (t.budget ()) (t.frameForPinned currentPinned) currentCatalog
        tools
