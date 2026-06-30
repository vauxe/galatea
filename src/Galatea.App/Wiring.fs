namespace Galatea.App

open System
open System.Threading.Tasks
open Galatea.Core
open Galatea.Runtime

// The ONE assembly of the tool surface — Program and the test harness both call this, so the wiring can't drift
// between them. Given the owner's provisioned world tools (+ any mounted MCP, already merged by the caller), it
// layers `spawn` and `skill` on, bounds every world-tool output exactly once, defers the MCP long tail from the
// always-rendered frame, and puts the inward built-ins (recall / status / find_tool) on top. The caller-supplied
// boundaries — the faces, the mind source, the status / recall readers, the Env record itself — stay with each caller
// (and the Env's fields are compiler-checked, so they can't silently drift the way the assembly logic below could).
module Wiring =

    type Tooling =
        { blobs: Blobs
          memory: Memory
          spawnMind: Mind          // the mind a spawned child rents (the same model as the parent)
          clock: Clock
          armWake: Instant -> unit // arm a durable scheduled wake (the `wake` tool's handler reaches it; Store.armWake bound to the store dir)
          budget: unit -> Budget
          recentBound: int
          timeout: TimeSpan
          toolTimeout: TimeSpan    // the generous per-invoke backstop (Loop.Env.toolTimeout), passed to a spawned child's loop
          world: Map<string, ToolSchema * ToolRegistry.Handler>   // provisioned fs / run (+ mcp), merged by the caller
          grants: ToolGrant list                                  // capability-enforced grants, revalidated for each child store
          parentStore: string                                     // store that grants must not touch before any child revalidation
          deferred: Set<string>                                   // MCP tool names kept out of the always-rendered frame
          skillsDir: string                                       // "" = no skill tool
          status: (unit -> Outcome) option                        // the live-situation reader (the status built-in)
          recall: (BuiltinTools.RecallFilter -> Outcome) option } // the ledger-history reader (recall scope:history)

    let private capabilityToolNames = Set.ofList [ "fs_read"; "fs_write"; "fs_edit"; "run" ]

    // `spawn` is always available — a fresh child runtime instance, given the same owner grants so it can act and
    // itself spawn (recursion, depth-bounded in Spawn). `skill` only when a skills dir is configured. The UNWRAPPED
    // `we` feeds the loop's own Oversized.wrap below, so each parent handler is bounded EXACTLY once — wrapping twice
    // would re-blob an already-bounded result behind a truncated ref. A child re-provisions capability tools against
    // its own store before wrapping them.
    let buildTools (t: Tooling) : Tools =
        let spawnWorld: Map<string, ToolSchema * ToolRegistry.Handler> ref = ref Map.empty
        let spawnDeps: Spawn.Deps =
            { mind = t.spawnMind; blobs = t.blobs; clock = t.clock; grants = t.grants; budget = t.budget
              parentStore = t.parentStore; recentBound = t.recentBound; timeout = t.timeout; toolTimeout = t.toolTimeout; world = spawnWorld }
        let we = Map.add "spawn" (Spawn.schema, Spawn.handler spawnDeps) t.world
        let we = if t.skillsDir <> "" then Map.add "skill" (Skills.schema, (fun (Args raw) -> task { return Skills.handle t.skillsDir raw })) we else we
        spawnWorld.Value <- we |> Map.filter (fun name _ -> not (Set.contains name capabilityToolNames))
        BuiltinTools.handlers t.memory t.clock t.armWake t.status t.recall we
        |> Map.map (fun _ (s, h) -> s, Oversized.wrap t.blobs h)
        |> ToolRegistry.createDeferring t.deferred
