module Galatea.App.SpawnTests

open Expecto
open Galatea.TestSupport

open System
open System.IO
open System.Text.Json
open System.Threading.Tasks
open Galatea.Core
open Galatea.Runtime
open Galatea.App
open Galatea.App.UnitTestSupport


// the text content of a recent tail (the brief reaches a child as a User message)
let private recentText (recent: Message list) =
    recent |> List.collect (fun t -> t.content) |> Format.partsText

// a model that echoes whatever reached the child (so we can see the brief landed), then rests.
let private echoModel: Model =
    { respond =
        fun prompt _ ->
            Task.FromResult
                { text = "child saw: " + recentText prompt.recent
                  toolCalls = []
                  reasoning = None } }

// a model that delegates ONCE, then reports what came back — so the depth guard's "too deep" refusal (raised when a
// child would nest past maxDepth) bubbles up the chain to the top, proving the depth guard fired.
let private recursingModel: Model =
    { respond =
        fun p _ ->
            let seen =
                p.recent
                |> List.collect (fun t -> t.content)
                |> List.map (function
                    | Text x -> x
                    | ToolResult(_, _, Returned ps) -> Format.partsText ps
                    | ToolResult(_, _, Refused r) -> r
                    | _ -> "")
                |> String.concat "\n"

            let r =
                if seen.Contains "too deep" || seen.Contains "depth limit reached" then
                    { text = "depth limit reached"
                      toolCalls = []
                      reasoning = None } // a child's report (or the refusal) came back → pass it up
                else
                    { text = ""
                      toolCalls =
                        [ { tool = ToolName "spawn"
                            args = Args "{\"task\":\"go deeper\"}" } ]
                      reasoning = None }

            Task.FromResult r }

// build a spawn handler whose children get a shared tool map containing only spawn (so recursion works), driven by `model`.
let private spawnWith (model: Model) : ToolRegistry.Handler =
    let sharedTools: Map<string, ToolDefinition * ToolRegistry.Handler> ref =
        ref Map.empty

    let parentStore = tmpDir ()

    let deps: Spawn.Deps =
        { model = model
          blobs = blobsIn ()
          clock = clock
          toolAccess = []
          budget = (fun () -> { chars = 8000 })
          parentStore = parentStore
          eventWindow = 64
          timeout = TimeSpan.FromSeconds 5.0
          toolTimeout = TimeSpan.FromSeconds 5.0
          sharedTools = sharedTools }

    let h = Spawn.handler deps
    sharedTools.Value <- Map.ofList [ "spawn", (Spawn.schema, h) ]
    h

let ``joined spawn runs a child to rest on the brief and returns its expressed result`` () =
    let h = spawnWith echoModel

    match (h (Args "{\"task\": \"summarize the report\"}")).Result with
    | Returned p -> Expect.stringContains (Format.partsText p) ("summarize the report") "should contain" // the brief reached the child; its output came back
    | Refused e -> failwith e
    // a missing task refuses honestly
    match (h (Args "{}")).Result with
    | Refused m -> Expect.stringContains (m) ("task") "should contain"
    | Returned _ -> failwith "spawn with no task must refuse"

let ``spawn passes the context handed to it into the child's brief`` () =
    let h = spawnWith echoModel

    match (h (Args "{\"task\": \"do the thing\", \"context\": \"the secret is plover\"}")).Result with
    | Returned p -> Expect.stringContains (Format.partsText p) ("plover") "should contain" // the given context is in the child's view
    | Refused e -> failwith e

let ``spawn recursion is depth-bounded — the depth guard refuses past the limit, never fork-bombs`` () =
    let h = spawnWith recursingModel
    let t = h (Args "{\"task\": \"recurse\"}")

    Expect.isTrue
        (t.Wait(TimeSpan.FromSeconds 20.0))
        ("spawn must terminate under the depth guard, never recurse forever")
    // the depth guard must have fired: its "too deep" refusal bubbled up the chain
    match t.Result with
    | Returned p ->
        Expect.stringContains
            (Format.partsText p)
            ("depth limit reached")
            "the depth guard's refusal must bubble to the top — proving maxDepth bounded the recursion"
    | Refused m -> Expect.stringContains (m) ("too deep") "the top spawn itself was refused at the depth limit"

let ``spawn in the background delivers its result as an Input`` () =
    let captured = System.Collections.Concurrent.ConcurrentQueue<string>()
    Spawn.setEmitter (fun _ result -> captured.Enqueue result)
    let h = spawnWith echoModel

    match (h (Args "{\"task\": \"background-marker-xyz\", \"background\": true}")).Result with
    | Returned p -> Expect.stringContains (Format.partsText p) ("running") "should contain" // returns a handle at once
    | Refused e -> failwith e

    waitUntil (fun () -> captured |> Seq.exists (fun s -> s.Contains "background-marker-xyz"))

    Expect.isTrue
        (captured |> Seq.exists (fun s -> s.Contains "background-marker-xyz"))
        ("the backgrounded result must arrive as an Input")

let ``spawn revalidates fs ToolAccess against the child store, so a temp ToolAccess entry cannot expose child memory``
    ()
    =
    let tempRoot =
        Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)

    let cwd = Path.GetFullPath(Directory.GetCurrentDirectory())
    let sep = string Path.DirectorySeparatorChar

    if cwd = tempRoot || cwd.StartsWith(tempRoot + sep, StringComparison.Ordinal) then
        skiptest
            "checkout is under the system temp root; cannot make a parent store outside the child temp ToolAccess entry"

    let parentStore =
        Path.Combine(cwd, ".galatea-spawn-test-" + Guid.NewGuid().ToString("N"))

    try
        Store.init parentStore
        let blobs = FileBlobStore.create parentStore

        let toolAccess =
            [ { kind = "fs"
                reads = [ tempRoot ]
                writes = [ tempRoot ]
                timeoutSec = 10.0
                command = ""
                commandArgs = []
                url = ""
                prefix = ""
                unconfined = false
                shell = ""
                shellArgs = [] }
              { kind = "fs"
                reads = [ parentStore ]
                writes = [ parentStore ]
                timeoutSec = 10.0
                command = ""
                commandArgs = []
                url = ""
                prefix = ""
                unconfined = false
                shell = ""
                shellArgs = [] }
              { kind = "run"
                reads = [ tempRoot ]
                writes = [ tempRoot ]
                timeoutSec = 10.0
                command = ""
                commandArgs = []
                url = ""
                prefix = ""
                unconfined = true
                shell = ""
                shellArgs = [] } ]

        let provisioned, warnings = ExternalTools.provision parentStore blobs toolAccess

        Expect.contains
            (provisioned |> Map.toList |> List.map fst)
            "fs_read"
            "the parent store is outside the temp ToolAccess entry, so fs is available to the parent"

        Expect.contains
            (provisioned |> Map.toList |> List.map fst)
            "run"
            "the parent store is outside the temp ToolAccess entry, so run is available to the parent"

        Expect.isTrue
            (warnings |> List.exists (fun w -> w.Contains "store"))
            "the parent-store access entry must be refused for the parent and never revive for a child"

        Expect.isTrue
            (warnings |> List.exists (fun w -> w.Contains "UNCONFINED"))
            "run should still warn that it is unconfined"

        Expect.isTrue
            (warnings |> List.forall (fun w -> w.Contains "store" || w.Contains "UNCONFINED"))
            "only the parent-store rejection and run warning are expected"

        let childModel: Model =
            { respond =
                fun p _ ->
                    let names = p.catalog.tools |> List.map (fun s -> let (ToolName t) = s.tool in t)

                    let missing =
                        [ "fs_read"; "run" ] |> List.filter (fun n -> not (List.contains n names))

                    let text = "child missing: " + String.concat "," missing

                    Task.FromResult
                        { text = text
                          toolCalls = []
                          reasoning = None } }

        let memory = FileMemory.create parentStore clock

        let tools =
            Wiring.buildTools
                { blobs = blobs
                  memory = memory
                  spawnModel = childModel
                  clock = clock
                  armWake = Store.armWake parentStore
                  budget = (fun () -> { chars = 8000 })
                  eventWindow = 64
                  timeout = TimeSpan.FromSeconds 5.0
                  toolTimeout = TimeSpan.FromSeconds 5.0
                  externalTools = provisioned
                  toolAccess = toolAccess
                  parentStore = parentStore
                  deferred = Set.empty
                  skillsDir = ""
                  status = None
                  recall = None }

        match
            (tools.call
                { tool = Spawn.spawnRef
                  args = Args "{\"task\":\"inspect catalog\"}" })
                .Result
        with
        | Returned p ->
            let text = Format.partsText p
            Expect.stringContains text "fs_read" "the child must revalidate fs against its own temp store"
            Expect.stringContains text "run" "the child must not inherit a parent-store-validated run handler"
        | Refused e -> failwith e
    finally
        try
            Directory.Delete(parentStore, true)
        with _ ->
            ()

let ``spawn writes child tool-output blobs into the parent blob store before deleting child scratch`` () =
    let parentStore = tmpDir ()
    let work = tmpDir ()
    let imagePath = Path.Combine(work, "pic.png")
    let imageBytes = [| 1uy; 2uy; 3uy; 4uy |]
    File.WriteAllBytes(imagePath, imageBytes)
    let blobs = FileBlobStore.create parentStore

    let toolAccess =
        [ { kind = "fs"
            reads = [ work ]
            writes = [ work ]
            timeoutSec = 10.0
            command = ""
            commandArgs = []
            url = ""
            prefix = ""
            unconfined = false
            shell = ""
            shellArgs = [] } ]

    let provisioned, warnings = ExternalTools.provision parentStore blobs toolAccess
    Expect.isEmpty warnings "the parent ToolAccess entry should validate"
    let seenHash = ref ""

    let childModel: Model =
        { respond =
            fun p _ ->
                let image =
                    p.recent
                    |> List.collect (fun t -> t.content)
                    |> List.tryPick (function
                        | ToolResult(_, ToolName "fs_read", Returned parts) ->
                            parts
                            |> List.tryPick (function
                                | Image b -> Some b
                                | _ -> None)
                        | _ -> None)

                match image with
                | Some b ->
                    seenHash.Value <- b.hash

                    Task.FromResult
                        { text = "child saw image " + b.hash
                          toolCalls = []
                          reasoning = None }
                | None ->
                    let args = Args(sprintf """{"path":"%s"}""" imagePath)

                    Task.FromResult
                        { text = ""
                          toolCalls =
                            [ { tool = ToolName "fs_read"
                                args = args } ]
                          reasoning = None } }

    let memory = FileMemory.create parentStore clock

    let tools =
        Wiring.buildTools
            { blobs = blobs
              memory = memory
              spawnModel = childModel
              clock = clock
              armWake = Store.armWake parentStore
              budget = (fun () -> { chars = 8000 })
              eventWindow = 64
              timeout = TimeSpan.FromSeconds 5.0
              toolTimeout = TimeSpan.FromSeconds 5.0
              externalTools = provisioned
              toolAccess = toolAccess
              parentStore = parentStore
              deferred = Set.empty
              skillsDir = ""
              status = None
              recall = None }

    match
        (tools.call
            { tool = Spawn.spawnRef
              args = Args "{\"task\":\"read the image\"}" })
            .Result
    with
    | Returned p ->
        Expect.stringContains (Format.partsText p) "child saw image" "the child should see the fs_read image"
    | Refused e -> failwith e

    Expect.notEqual seenHash.Value "" "the child should report the blob hash it saw"

    match (blobs.get seenHash.Value).Result with
    | Some bytes ->
        Expect.sequenceEqual bytes imageBytes "the child tool-output blob must be readable from the parent blob store"
    | None -> failwith "child tool-output blob was not written to the parent blob store"

// ================= MCP: mounting an external MCP server over a fake in-memory transport =================

let tests =
    testList
        "Galatea.App.SpawnTests"
        [ testList
              "unit"
              [ testCase
                    "joined spawn runs a child to rest on the brief and returns its expressed result"
                    ``joined spawn runs a child to rest on the brief and returns its expressed result``
                testCase
                    "spawn passes the context handed to it into the child's brief"
                    ``spawn passes the context handed to it into the child's brief``
                testCase
                    "spawn recursion is depth-bounded — the depth guard refuses past the limit, never fork-bombs"
                    ``spawn recursion is depth-bounded — the depth guard refuses past the limit, never fork-bombs``
                testCase
                    "spawn in the background delivers its result as an Input"
                    ``spawn in the background delivers its result as an Input``
                testCase
                    "spawn revalidates fs ToolAccess against the child store, so a temp ToolAccess entry cannot expose child memory"
                    ``spawn revalidates fs ToolAccess against the child store, so a temp ToolAccess entry cannot expose child memory``
                testCase
                    "spawn writes child tool-output blobs into the parent blob store before deleting child scratch"
                    ``spawn writes child tool-output blobs into the parent blob store before deleting child scratch`` ] ]
