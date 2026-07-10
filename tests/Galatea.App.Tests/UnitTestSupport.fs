module Galatea.App.UnitTestSupport

open System
open System.IO
open Galatea.Core
open Galatea.Runtime
open Galatea.App

let now0 = Instant 1000L
let clock: Clock = { now = fun () -> now0 }
let clockRef (r: int64 ref) : Clock = { now = fun () -> Instant r.Value }

let tmpDir () =
    let d =
        Path.Combine(Path.GetTempPath(), "galatea-test-" + Guid.NewGuid().ToString "N")

    Directory.CreateDirectory d |> ignore
    d

// Run sessions emit their output process-globally. Capture by session id so tests remain parallel-safe.
let internal sessionCaptures =
    Collections.Concurrent.ConcurrentQueue<string * string>()

let wireSessions () =
    Sessions.setEmitter (fun id burst -> sessionCaptures.Enqueue(id, burst))

let capturedFor (id: string) =
    sessionCaptures
    |> Seq.filter (fun (i, _) -> i = id)
    |> Seq.map snd
    |> String.concat "\n"

let sessionIdOf (o: ToolOutcome) =
    match o with
    | Returned parts ->
        let text = Format.partsText parts
        text.Substring(text.IndexOf "session " + 8).Split(' ').[0]
    | Refused e -> failwith ("session open should succeed: " + ToolOutcome.refusalText e)
    | Uncertain e -> failwith ("session open outcome was uncertain: " + e.detail)

let waitUntil (pred: unit -> bool) =
    let mutable n = 0

    while not (pred ()) && n < 200 do
        System.Threading.Thread.Sleep 20
        n <- n + 1

let blobsIn () = FileBlobStore.create (tmpDir ())

let invokeTool (tools: ToolRuntime) (name: ToolName) (args: ToolArgs) =
    let contract =
        tools.catalog().tools
        |> List.tryFind (fun definition -> definition.tool = name)
        |> Option.map _.contract
        |> Option.defaultValue
            { name = name
              contractDigest = Digest "not-presented" }

    match tools.resolve contract with
    | Some binding -> binding.invoke args
    | None ->
        System.Threading.Tasks.Task.FromResult(ToolOutcome.refused "binding_unavailable" "tool binding is unavailable")

let callTool (tools: ToolRuntime) (name: ToolName) (args: ToolArgs) = (invokeTool tools name args).Result

let refusalText = ToolOutcome.refusalText

let memoryTool (memory: CuratedMemory) (armWake: Instant -> unit) (name: string) (args: string) : ToolOutcome =
    let _, handler = (BuiltinTools.memoryAndWakeTools memory clock armWake).[name]
    let outcome = (handler (ToolArgs args)).Result

    match outcome, FileMemory.parseEditOf name args with
    | Returned _, Some(Ok edit) ->
        let (Instant committedAt) = clock.now ()
        memory.commit committedAt edit |> _.GetAwaiter().GetResult()
    | _ -> ()

    outcome
