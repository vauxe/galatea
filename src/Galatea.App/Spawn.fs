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
// Recursive (a child has spawn too), depth-bounded as a RESOURCE guard (a fork-bomb bound on instant resource, never
// a limit on the parent's reach). model override is deferred (the child rents the same model as the parent).
module Spawn =

    let spawnRef = ToolName "spawn"

    [<Literal>]
    let private maxDepth = 3

    let private depth = AsyncLocal<int>() // per spawn-chain (flows through the child's loop), so it bounds nesting depth

    // The shell-supplied dependencies the child needs. `sharedTools` is a REF to break the registry cycle: spawn lives in the
    // shared tool map, and needs that same map (incl. spawn) to build the child's registry — so a child can act and spawn.
    type Dependencies =
        { model: ModelClient
          blobs: BlobStore
          clock: Clock
          toolAccess: ToolAccessConfig list
          budget: unit -> FrameBudget
          modelTimeout: TimeSpan
          toolTimeout: TimeSpan
          authorityRevision: AuthorityRevision
          authorityPayload: string
          sharedTools: Map<string, ToolDefinition * ToolRegistry.Handler> ref }

    let private str (name: string) (ToolArgs a) : string =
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

    let private isTrue (name: string) (ToolArgs a) : bool =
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

    let schema =
        { tool = spawnRef
          description =
            "Delegate a bounded task to a fresh helper instance and join it. The child works on a separate scratch store, does not see parent memory, and returns its result before the call completes. args: {\"task\": \"what to do\"}, plus optional {\"context\": \"what it should know\"} (none by default — isolated). A helper can itself spawn."
          schema =
            Some
                """{"type":"object","properties":{"task":{"type":"string","description":"what the helper should do"},"context":{"type":"string","description":"what it should know (none by default — isolated)"}},"required":["task"]}""" }

    // Run a child to completion on a fresh ephemeral store, seeded with the brief as its first Input; collect its
    // expressed output. The child has separate memory (isolated — its recall sees nothing of the parent's). External-tool
    // entries are re-provisioned against the child's store, while mounted/unbounded adapters are shared.
    // Its store is deleted when it completes.
    let rec private runChild (d: Dependencies) (brief: string) : Task<string> =
        let childDir =
            Path.Combine(Path.GetTempPath(), "galatea-spawn-" + Guid.NewGuid().ToString "N") // a pure path; no IO yet

        task {
            // Get the child's init (dir creates + genesis fsyncs) and its drive OFF the single-writer loop thread —
            // the joined path is dispatched synchronously up to here, so a fan-out of spawns must not block the loop.
            do! Task.Yield()
            let captured = Collections.Generic.List<string>()
            let gate = obj ()

            try
                Store.init childDir
                let createdAt = d.clock.now ()

                let childGenesis: GenesisRecord =
                    { roleIdentity = "spawn"
                      projectIdentity = childDir
                      constitutionSource = "spawn"
                      constitution = ""
                      constitutionDigest = Digest(Format.hex [||])
                      profileSource = None
                      profile = None
                      profileDigest = None
                      createdAt = createdAt }

                Store.createGenesis childDir childGenesis State.initial
                Store.registerAuthority childDir d.authorityRevision d.authorityPayload
                // ONE memory: the child's own (isolated). Its recall sees only this. Runtime status is explicitly unavailable
                // because the child is ephemeral; external tools are provisioned anew rather than inheriting live handlers.
                // Shared external adapters (incl. spawn -> recursion and mounted MCP) come from `sharedTools`. Tool-output blobs
                // use the parent's blob store: the child uses the parent model adapter, and its final result is joined
                // back into the parent's ledger after the ephemeral child store is deleted.
                let childProvisioned, _ = ExternalTools.provisionWithSessions false d.toolAccess

                let childSharedTools =
                    d.sharedTools.Value |> Map.remove "spawn" |> Map.add "spawn" (schema, handler d)

                let childExternalTools =
                    (childProvisioned, childSharedTools)
                    ||> Map.fold (fun acc k v -> if Map.containsKey k acc then acc else Map.add k v acc)

                let childMem = FileMemory.createCurrent childDir d.clock []
                let childCatalog = ref None

                let childFrame pinned = { constitution = []; pinned = pinned }

                let admittedMemory =
                    FrameFit.guardMemory d.blobs d.budget childFrame (fun () -> childCatalog.Value) childMem

                let childOutput: OutputSink =
                    { deliver =
                        fun _ s ->
                            lock gate (fun () -> captured.Add s)
                            Task.FromResult()
                      stream = ignore // child output is collected whole on completion, not streamed live
                      notify = fun _ -> Task.FromResult() }

                let childTools =
                    BuiltinTools.handlers admittedMemory d.clock (Store.armWake childDir) None None childExternalTools
                    |> ToolRegistry.createWithAuthority d.authorityRevision // child: isolated recall plus memory/profile tools over its scratch memory; no history reader

                let catalog = childTools.catalog ()
                childCatalog.Value <- Some catalog
                FrameFit.require (d.budget ()) (childFrame []) catalog
                Store.registerCatalogBindings childDir catalog (ToolRegistry.bindings childTools)

                let outcomeProjection =
                    { previewGenesis = FileMemory.previewResolvedGenesis childMem childFrame
                      apply = FileMemory.projectResolved childMem }

                let childEnv: LoopEnv =
                    { storeDir = childDir
                      model = d.model
                      tools = childTools
                      output = childOutput
                      clock = d.clock
                      budget = d.budget
                      genesis =
                        fun () ->
                            childMem.readAll().GetAwaiter().GetResult()
                            |> FileMemory.pinnedParts
                            |> childFrame
                      authorityRevision = d.authorityRevision
                      modelTimeout = d.modelTimeout
                      toolTimeout = d.toolTimeout
                      admitContent = Oversized.admitParts d.blobs
                      admitResponse = Oversized.admitResponse d.blobs
                      admitOutcome = Oversized.admitOutcome d.blobs
                      outcomeReservation = Oversized.reservedOutcome
                      outcomeProjection = outcomeProjection
                      report = ignore }

                let input = Input(InputId "spawn:brief", Principal "spawn", [ Text brief ])
                let! _ = Loop.drive childEnv State.initial (SemanticSeq 0L) [ input ]
                let out = lock gate (fun () -> String.concat "\n" (List.ofSeq captured))

                return
                    if out = "" then
                        "(the spawned task produced no output)"
                    else
                        out
            finally
                try
                    Directory.Delete(childDir, true)
                with _ ->
                    ()
        }

    and handler (d: Dependencies) : ToolRegistry.Handler =
        fun args ->
            task {
                let brief0 = str "task" args

                if brief0 = "" then
                    return ToolOutcome.refused "invalid_args" "expected {task}, optionally {context}"
                else
                    let lvl = depth.Value

                    if lvl >= maxDepth then
                        return
                            ToolOutcome.refused "resource_limit" (sprintf "spawn nested too deep (depth %d)" maxDepth)
                    else
                        let context = str "context" args

                        let brief =
                            brief0
                            + if context = "" then
                                  ""
                              else
                                  "\n\nContext supplied:\n" + context

                        if isTrue "background" args then
                            return
                                ToolOutcome.refused
                                    "background_unavailable"
                                    "background spawn has no honest lifetime; use joined spawn"
                        else
                            // joined: await the child to complete, then return its result. depth flows into the child's loop.
                            depth.Value <- lvl + 1

                            try
                                let! result = runChild d brief
                                return Returned [ Text result ]
                            finally
                                depth.Value <- lvl
            }
