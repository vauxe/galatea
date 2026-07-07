module Galatea.App.UnitTestSupport

open System
open System.IO
open System.Threading.Tasks
open Galatea.Core
open Galatea.Runtime
open Galatea.App

let now0 = Instant 1000L
let clock: Clock = { now = (fun () -> now0) }
let clockRef (r: int64 ref) : Clock = { now = (fun () -> Instant r.Value) }

let tmpDir () =
    let d =
        Path.Combine(Path.GetTempPath(), "galatea-test-" + Guid.NewGuid().ToString("N"))

    Directory.CreateDirectory d |> ignore
    d

// Run sessions emit their output process-globally. Capture by session id so tests remain parallel-safe.
let internal sessionCaptures =
    System.Collections.Concurrent.ConcurrentQueue<string * string>()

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
        text.Substring(text.IndexOf("session ") + 8).Split(' ').[0]
    | Refused e -> failwith ("session open should succeed: " + e)

let waitUntil (pred: unit -> bool) =
    let mutable n = 0

    while not (pred ()) && n < 200 do
        System.Threading.Thread.Sleep 20
        n <- n + 1

let blobsIn () = FileBlobStore.create (tmpDir ())

let memoryTool (memory: Memory) (armWake: Instant -> unit) (name: string) (args: string) : ToolOutcome =
    let (_, handler) = (BuiltinTools.memoryAndWakeTools memory clock armWake).[name]
    (handler (Args args)).Result
