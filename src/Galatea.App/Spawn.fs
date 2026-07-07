namespace Galatea.App

open System
open System.IO
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Galatea.Core
open Galatea.Runtime

// spawn: delegate a bounded task to a fresh, ephemeral child runtime instance, given only the
// brief the model writes (+ any context; none by default → isolated, separate scratch, BLIND to the parent's memory).
// The child runs on a temporary store until completion, and its expressed result returns to the parent. It is a tool
// behind CallTool; the core is unchanged (a child is just another runtime instance run to completion).
//
//   joined      {task [, context]}                     → block until the child completes; return its result.
//   background  {task [, context], background:true}    → return a handle now; the result arrives later as an Input
//                                                         (the same inbound PATH a run session uses — a shared
//                                                         mechanism, not a session: a background child fires once,
//                                                         with no write-back or close; `session` stays the run/peer concept).
//
// Recursive (a child has spawn too), depth-bounded as a RESOURCE guard (a fork-bomb bound on instant resource, never
// a limit on the parent's reach). model override is deferred (the child rents the same model as the parent).
module Spawn =

    let spawnRef = ToolName "spawn"

    [<Literal>]
    let private maxDepth = 3

    let private depth = AsyncLocal<int>() // per spawn-chain (flows through the child's loop), so it bounds nesting depth

    // session-mode result injection: set once by the shell to the parent's inbox (like the run-session emitter).
    let mutable private emitter: string -> string -> unit = fun _ _ -> ()
    let setEmitter (f: string -> string -> unit) = emitter <- f

    // The shell-supplied deps the child needs. `sharedTools` is a REF to break the registry cycle: spawn lives in the
    // shared tool map, and needs that same map (incl. spawn) to build the child's registry — so a child can act and spawn.
    type Deps =
        { model: Model
          blobs: BlobStore
          clock: Clock
          toolAccess: ToolAccessConfig list
          parentStore: string
          budget: unit -> Budget
          eventWindow: int
          timeout: TimeSpan
          toolTimeout: TimeSpan
          sharedTools: Map<string, ToolDefinition * ToolRegistry.Handler> ref }

    let private str (name: string) (Args a) : string =
        let a = if isNull a then "" else a.Trim()

        if a.StartsWith("{", StringComparison.Ordinal) then
            try
                use doc = JsonDocument.Parse a

                match doc.RootElement.TryGetProperty name with
                | true, v when v.ValueKind = JsonValueKind.String -> v.GetString()
                | _ -> ""
            with _ ->
                ""
        elif name = "task" then
            a // a bare string is the task brief
        else
            ""

    let private isTrue (name: string) (Args a) : bool =
        let a = if isNull a then "" else a.Trim()

        if a.StartsWith("{", StringComparison.Ordinal) then
            try
                use doc = JsonDocument.Parse a

                match doc.RootElement.TryGetProperty name with
                | true, v -> v.ValueKind = JsonValueKind.True
                | _ -> false
            with _ ->
                false
        else
            false

    // Run a child to completion on a fresh ephemeral store, seeded with the brief as its first Input; collect its
    // expressed output. The child has separate memory (isolated — its recall sees nothing of the parent's). ToolAccess
    // entries are re-provisioned against the child's store, while mounted/unbounded adapters are shared.
    // Its store is deleted when it completes.
    let private runChild (d: Deps) (brief: string) : Task<string> =
        let childDir =
            Path.Combine(Path.GetTempPath(), "galatea-spawn-" + Guid.NewGuid().ToString("N")) // a pure path; no IO yet

        task {
            // Get the child's init (dir creates + genesis fsyncs) and its drive OFF the single-writer loop thread —
            // the joined path is dispatched synchronously up to here, so a fan-out of spawns must not block the loop.
            do! Task.Yield()
            let captured = System.Collections.Generic.List<string>()
            let gate = obj ()

            try
                Store.init childDir
                // ONE memory: the child's own (isolated). Its recall sees only this, and the store (incl. memory/)
                // is never exposed through fs tools (ToolAccess.validate), so the child cannot access its scratch by inheriting
                // a parent-validated fs handler whose allowed path happens to cover /tmp. No status (the child is ephemeral);
                // shared external adapters (incl. spawn -> recursion and mounted MCP) come from `sharedTools`. Tool-output blobs
                // use the parent's blob store: the child uses the parent model adapter, and its final result is joined
                // back into the parent's ledger after the ephemeral child store is deleted.
                let childAccess =
                    d.toolAccess |> List.filter (ExternalTools.validForStore d.parentStore)

                let childProvisioned, _ = ExternalTools.provision childDir d.blobs childAccess

                let childExternalTools =
                    (childProvisioned, d.sharedTools.Value)
                    ||> Map.fold (fun acc k v -> if Map.containsKey k acc then acc else Map.add k v acc)

                let childMem = FileMemory.create childDir d.clock

                let childUi: Ui =
                    { display =
                        (fun s ->
                            lock gate (fun () -> captured.Add s)
                            Task.FromResult())
                      stream = ignore // child output is collected whole on completion, not streamed live
                      notify = (fun _ -> Task.FromResult()) }

                let childTools =
                    BuiltinTools.handlers childMem d.clock (Store.armWake childDir) None None childExternalTools
                    |> Map.map (fun _ (s, h) -> s, Oversized.wrap d.blobs h)
                    |> ToolRegistry.create // child: isolated recall plus memory/profile tools over its empty scratch memory; no status / no history

                let childEnv: Env =
                    { dir = childDir
                      model = d.model
                      tools = childTools
                      ui = childUi
                      clock = d.clock
                      budget = d.budget
                      eventWindow = d.eventWindow
                      timeout = d.timeout
                      toolTimeout = d.toolTimeout
                      pace = (fun () -> Task.FromResult())
                      externalTool = (fun (ToolName n) -> Map.containsKey n childExternalTools)
                      constitution = (fun () -> [])
                      pinned = (fun () -> [])
                      report = ignore
                      notePromptChars = ignore } // a child is ephemeral — no budget calibration

                let! _ = Loop.drive childEnv State.initial 0 [ Input(Sender "spawn", [ Text brief ]) ]
                let out = lock gate (fun () -> String.concat "\n" (List.ofSeq captured))

                return
                    (if out = "" then
                         "(the spawned task produced no output)"
                     else
                         out)
            finally
                try
                    Directory.Delete(childDir, true)
                with _ ->
                    ()
        }

    let handler (d: Deps) : ToolRegistry.Handler =
        fun args ->
            task {
                let brief0 = str "task" args

                if brief0 = "" then
                    return
                        Refused
                            "bad args: expected {task} (a brief for the helper), optional {context}, {background:true}"
                else
                    let lvl = depth.Value

                    if lvl >= maxDepth then
                        return
                            Refused(
                                sprintf
                                    "spawn nested too deep (depth %d) — a resource guard, not a delegation permission limit"
                                    maxDepth
                            )
                    else
                        let context = str "context" args

                        let brief =
                            brief0
                            + (if context = "" then
                                   ""
                               else
                                   "\n\nContext supplied:\n" + context)

                        if isTrue "background" args then
                            // async: a fresh flow at depth+1; its result is emitted to the parent as an Input when it finishes
                            let id = Guid.NewGuid().ToString("N").Substring(0, 8)

                            let work () : Task =
                                task {
                                    depth.Value <- lvl + 1
                                    // Honest at the (async) boundary: if child genesis/drive throws, surface the failure
                                    // down the SAME Input path as the success — never let an unobserved Task error drop the promised delivery.
                                    try
                                        let! result = runChild d brief
                                        emitter ("spawn " + id) result
                                    with ex ->
                                        emitter ("spawn " + id) (sprintf "(spawned task %s failed: %s)" id ex.Message)
                                }

                            Task.Run(work) |> ignore

                            return
                                Returned
                                    [ Text(
                                          sprintf
                                              "spawned %s (running) — its result will be delivered when it finishes"
                                              id
                                      ) ]
                        else
                            // joined: await the child to complete, then return its result. depth flows into the child's loop.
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
            "Delegate a bounded task to a fresh helper instance. It works on a separate scratch store, does not see parent memory, and returns its result. args: {\"task\": \"what to do\"}, plus optional {\"context\": \"what it should know\"} (none by default — isolated) and {\"background\": true} to run in the background; the result is delivered as a message when it finishes. Several helpers can run at once, and a helper can itself spawn."
          schema =
            Some
                """{"type":"object","properties":{"task":{"type":"string","description":"what the helper should do"},"context":{"type":"string","description":"what it should know (none by default — isolated)"},"background":{"type":"boolean","description":"run in the background; the result is delivered as a message"}},"required":["task"]}""" }
