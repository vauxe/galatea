namespace Galatea.App

open System
open System.Threading.Tasks
open Galatea.Core
open Galatea.Runtime

// The ONE assembly of the tool surface — Program and the test harness both call this, so the wiring can't drift
// between them. Given the owner's provisioned external tools (+ any mounted MCP, already merged by the caller), it
// layers `spawn` and `skill` on, bounds every external-tool output exactly once, defers the MCP long tail from the
// always-rendered frame, and puts the inward built-ins (recall / status / find_tool) on top. The caller-supplied
// boundaries — the ui, the model source, the status / recall readers, the Env record itself — stay with each caller
// (and the Env's fields are compiler-checked, so they can't silently drift the way the assembly logic below could).
module Wiring =

    type Tooling =
        { blobs: BlobStore
          memory: Memory
          spawnModel: Model // the model a spawned child uses (the same model as the parent)
          clock: Clock
          armWake: Instant -> unit // arm a durable scheduled wake (the `wake` tool's handler reaches it; Store.armWake bound to the store dir)
          budget: unit -> Budget
          eventWindow: int
          timeout: TimeSpan
          toolTimeout: TimeSpan // the generous per-tool-call backstop (Loop.Env.toolTimeout), passed to a spawned child's loop
          externalTools: Map<string, ToolDefinition * ToolRegistry.Handler> // provisioned fs / run (+ mcp), merged by the caller
          toolAccess: ToolAccessConfig list // ToolAccess entries, revalidated for each child store
          parentStore: string // store that ToolAccess must not expose before any child revalidation
          deferred: Set<string> // MCP tool names kept out of the always-rendered frame
          skillsDir: string // "" = no skill tool
          status: (unit -> ToolOutcome) option // the live-situation reader (the status built-in)
          recall: (BuiltinTools.RecallFilter -> ToolOutcome) option } // the ledger-history reader (recall scope:history)

    let private toolAccessToolNames =
        Set.ofList [ "fs_read"; "fs_write"; "fs_edit"; "run" ]

    // `spawn` is always available — a fresh child runtime instance, given the same owner tool access so it can act and
    // itself spawn (recursion, depth-bounded in Spawn). `skill` only when a skills dir is configured. The UNWRAPPED
    // `we` feeds the loop's own Oversized.wrap below, so each parent handler is bounded EXACTLY once — wrapping twice
    // would re-blob an already-bounded result behind a truncated ref. A child re-provisions ToolAccess tools against
    // its own store before wrapping them.
    let buildTools (t: Tooling) : Tools =
        let spawnSharedTools: Map<string, ToolDefinition * ToolRegistry.Handler> ref =
            ref Map.empty

        let spawnDeps: Spawn.Deps =
            { model = t.spawnModel
              blobs = t.blobs
              clock = t.clock
              toolAccess = t.toolAccess
              budget = t.budget
              parentStore = t.parentStore
              eventWindow = t.eventWindow
              timeout = t.timeout
              toolTimeout = t.toolTimeout
              sharedTools = spawnSharedTools }

        let withSpawn =
            Map.add "spawn" (Spawn.schema, Spawn.handler spawnDeps) t.externalTools

        let withSkill =
            if t.skillsDir <> "" then
                Map.add
                    "skill"
                    (Skills.schema, (fun (Args raw) -> task { return Skills.handle t.skillsDir raw }))
                    withSpawn
            else
                withSpawn

        spawnSharedTools.Value <-
            withSkill
            |> Map.filter (fun name _ -> not (Set.contains name toolAccessToolNames))

        BuiltinTools.handlers t.memory t.clock t.armWake t.status t.recall withSkill
        |> Map.map (fun _ (s, h) -> s, Oversized.wrap t.blobs h)
        |> ToolRegistry.createDeferring t.deferred
