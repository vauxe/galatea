namespace Galatea.App

open System
open System.IO
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Galatea.Core
open Galatea.Runtime

// spawn: delegate a bounded task to a fresh, ephemeral CHILD instance of the being — its own body, given only the
// brief the model writes (+ any context; none by default → isolated, its own scratch, BLIND to the parent's memory).
// The child runs on its own temporary store to rest, and its expressed result returns to the parent. It is a tool
// behind Invoke; the kernel is unchanged (a child is just another being-instance run to completion).
//
//   joined   {task [, context]}                 → block until the child rests; return its result.
//   session  {task [, context], session:true}   → return a handle now; the result arrives later as a Perceived (the
//                                                  same inbound path a run session uses).
//
// Recursive (a child has spawn too), depth-bounded as a RESOURCE guard (a fork-bomb bound on instant resource, never
// a cap on the parent's reach). model override is deferred (the child rents the same model as the parent).
module Spawn =

    let spawnRef = ToolRef "spawn"

    [<Literal>]
    let private maxDepth = 3
    let private depth = AsyncLocal<int>() // per spawn-chain (flows through the child's loop), so it bounds nesting depth

    // session-mode result injection: set once by the shell to the parent's inbox (like the run-session emitter).
    let mutable private emitter: string -> string -> unit = fun _ _ -> ()
    let setEmitter (f: string -> string -> unit) = emitter <- f

    // The shell-supplied deps the child needs. `world` is a REF to break the registry cycle: spawn lives in the world
    // tool map, and needs that same map (incl. spawn) to build the child's registry — so a child can act and spawn.
    type Deps =
        { mind: Mind
          blobs: Blobs
          clock: Clock
          grants: ToolGrant list
          parentStore: string
          budget: unit -> Budget
          recentBound: int
          timeout: TimeSpan
          toolTimeout: TimeSpan
          world: Map<string, ToolSchema * ToolRegistry.Handler> ref }

    let private str (name: string) (Args a) : string =
        let a = if isNull a then "" else a.Trim()
        if a.StartsWith "{" then
            try
                use doc = JsonDocument.Parse a
                match doc.RootElement.TryGetProperty name with
                | true, v when v.ValueKind = JsonValueKind.String -> v.GetString()
                | _ -> ""
            with _ -> ""
        elif name = "task" then a // a bare string is the task brief
        else ""

    let private isTrue (name: string) (Args a) : bool =
        let a = if isNull a then "" else a.Trim()
        if a.StartsWith "{" then
            try
                use doc = JsonDocument.Parse a
                match doc.RootElement.TryGetProperty name with true, v -> v.ValueKind = JsonValueKind.True | _ -> false
            with _ -> false
        else false

    // Run a child to rest on a fresh ephemeral store, seeded with the brief as its first Perceived; collect its
    // expressed output. The child has its OWN memory (isolated — its recall sees nothing of the parent's). Capability-
    // enforced world tools are re-provisioned against the child's store, while mounted/unbounded adapters are shared.
    // Its store is deleted when it rests.
    let private runChild (d: Deps) (brief: string) : Task<string> =
        let childDir = Path.Combine(Path.GetTempPath(), "galatea-spawn-" + Guid.NewGuid().ToString("N")) // a pure path; no IO yet
        task {
            // Get the child's init (dir creates + genesis fsyncs) and its drive OFF the single-writer loop thread —
            // the joined path is dispatched synchronously up to here, so a fan-out of spawns must not block the loop.
            do! Task.Yield()
            let captured = System.Collections.Generic.List<string>()
            let gate = obj ()
            try
                Store.init childDir
                // ONE memory: the child's own (isolated). Its recall sees only this, and the store (incl. memory/)
                // is never fs-grantable (Capability.validate), so the child can't reach its own scratch by inheriting
                // a parent-validated fs handler whose grant happens to cover /tmp. No status (the child is ephemeral);
                // shared world adapters (incl. spawn → recursion and mounted MCP) come from `world`. Tool-output blobs
                // use the parent's blob store: the child rents the parent mind adapter, and its final result is joined
                // back into the parent's record after the ephemeral child store is deleted.
                let childGrants = d.grants |> List.filter (WorldTools.validForStore d.parentStore)
                let childProvisioned, _ = WorldTools.provision childDir d.blobs childGrants
                let childWorld =
                    (childProvisioned, d.world.Value)
                    ||> Map.fold (fun acc k v -> if Map.containsKey k acc then acc else Map.add k v acc)
                let childMem = FileMemory.create childDir d.clock
                let childFaces: Faces =
                    { express = (fun s -> lock gate (fun () -> captured.Add s); Task.FromResult())
                      stream = ignore // a child's words are collected whole on rest, not streamed live
                      notify = (fun _ -> Task.FromResult()) }
                let childTools =
                    BuiltinTools.handlers childMem d.clock (Store.armWake childDir) None None childWorld
                    |> Map.map (fun _ (s, h) -> s, Oversized.wrap d.blobs h)
                    |> ToolRegistry.create // child: own recall + self-authoring over its own (empty) scratch memory; no status / no history
                let childEnv: Env =
                    { dir = childDir; mind = d.mind; memory = childMem; tools = childTools; faces = childFaces
                      clock = d.clock; budget = d.budget; recentBound = d.recentBound
                      timeout = d.timeout; toolTimeout = d.toolTimeout; pace = (fun () -> Task.FromResult())
                      constitution = (fun () -> []); profile = (fun () -> []); report = ignore; notePromptChars = ignore } // a child is ephemeral — no budget calibration
                let! _ = Loop.drive childEnv State.initial 0 [ Perceived(Sender "spawn", [ Text brief ]) ]
                let out = lock gate (fun () -> String.concat "\n" (List.ofSeq captured))
                return (if out = "" then "(the spawned task produced no output)" else out)
            finally
                try Directory.Delete(childDir, true) with _ -> ()
        }

    let handler (d: Deps) : ToolRegistry.Handler =
        fun args ->
            task {
                let brief0 = str "task" args
                if brief0 = "" then
                    return Refused "bad args: expected {task} (a brief for the helper), optional {context}, {session:true}"
                else
                    let lvl = depth.Value
                    if lvl >= maxDepth then
                        return Refused(sprintf "spawn nested too deep (depth %d) — a resource guard, not a limit on your reach" maxDepth)
                    else
                        let context = str "context" args
                        let brief = brief0 + (if context = "" then "" else "\n\nContext you were given:\n" + context)
                        if isTrue "session" args then
                            // async: a fresh flow at depth+1; its result reaches the parent as a Perceived when it finishes
                            let id = Guid.NewGuid().ToString("N").Substring(0, 8)
                            let work () : Task =
                                task {
                                    depth.Value <- lvl + 1
                                    // Honest at the (async) boundary: if child genesis/drive throws, surface the failure
                                    // down the SAME Perceived path as the success — never let an unobserved Task fault swallow the promised delivery.
                                    try
                                        let! result = runChild d brief
                                        emitter ("spawn " + id) result
                                    with ex ->
                                        emitter ("spawn " + id) (sprintf "(spawned task %s failed: %s)" id ex.Message)
                                }
                            Task.Run(work) |> ignore
                            return Returned [ Text(sprintf "spawned %s (running) — its result will reach you when it finishes" id) ]
                        else
                            // joined: await the child to rest, then return its result. depth flows into the child's loop.
                            depth.Value <- lvl + 1
                            try
                                let! result = runChild d brief
                                return Returned [ Text result ]
                            finally
                                depth.Value <- lvl
            }

    let schema =
        { tool = spawnRef
          description =
            "Delegate a bounded task to a fresh helper instance of yourself — it works on its own scratch (it does NOT see your memory) and returns its result. args: {\"task\": \"what to do\"}, plus optional {\"context\": \"what it should know\"} (none by default — it is isolated) and {\"session\": true} to run it in the background (its result reaches you as a message when it finishes) rather than waiting. You can run several at once, and a helper can itself spawn."
          schema = Some """{"type":"object","properties":{"task":{"type":"string","description":"what the helper should do"},"context":{"type":"string","description":"what it should know (none by default — it is isolated)"},"session":{"type":"boolean","description":"run in the background; its result reaches you as a message"}},"required":["task"]}""" }
