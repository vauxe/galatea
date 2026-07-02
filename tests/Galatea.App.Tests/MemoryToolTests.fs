module Galatea.App.MemoryToolTests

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


// ================= memory + scheduled wake tools (remember / retire / wake handlers) =================
// Memory/profile and scheduled wake behavior is exposed as plain tool handlers now (BuiltinTools.memoryAndWakeTools), called like
// any tool — there is no adapter-side "toIntent" mapping. These pin each handler's write to memory / the wake-arm.

let ``the remember tool appends a plain memory item (it can never author the constitution); empty content writes nothing`` () =
    let dir = tmpDir ()
    let mem = FileMemory.create dir clock
    // even a remember that tries to smuggle a "scope":"constitution" tag yields a plain memory Set — MemoryEdit
    // has no constructor that targets the seeded constitution.
    memoryTool mem ignore "remember" """{"scope":"constitution","content":"ada likes cats"}""" |> ignore
    let all = (mem.readAll ()).Result
    Expect.equal (List.length all) (1) "should be equal"
    Expect.equal (Format.partsText all.[0].content) ("ada likes cats") "should be equal"
    match memoryTool mem ignore "remember" """{"content":""}""" with
    | Returned p -> Expect.stringContains (Format.partsText p) ("needs content") "should contain"
    | Refused e -> failwith e
    Expect.equal (List.length (mem.readAll ()).Result) (1) "the empty-content remember wrote nothing"

let ``remember with the reserved profile id pins the standing self-entry; empty content writes nothing`` () =
    let dir = tmpDir ()
    let mem = FileMemory.create dir clock
    memoryTool mem ignore "remember" """{"id":"profile","pin":true,"content":"I am Galatea, becoming who I choose."}""" |> ignore
    Expect.equal (FileMemory.readPinned dir) ([ Text "I am Galatea, becoming who I choose." ]) "should be equal"
    memoryTool mem ignore "remember" """{"content":""}""" |> ignore // a no-op (the entry is untouched)
    Expect.equal (FileMemory.readPinned dir) ([ Text "I am Galatea, becoming who I choose." ]) "should be equal"

let ``the retire tool retires a memory by id; an empty id is a no-op`` () =
    let dir = tmpDir ()
    let mem = FileMemory.create dir clock
    memoryTool mem ignore "remember" """{"content":"retire this"}""" |> ignore
    let id = let (MemoryId i) = (mem.readAll ()).Result.[0].id in i
    match memoryTool mem ignore "retire" """{"id":""}""" with
    | Returned p -> Expect.stringContains (Format.partsText p) ("needs an id") "should contain"
    | Refused e -> failwith e
    Expect.equal (List.length (mem.readAll ()).Result) (1) "the empty-id retire dropped nothing"
    match memoryTool mem ignore "retire" (sprintf """{"id":"%s"}""" id) with
    | Returned p -> Expect.equal (Format.partsText p) "retired." "retire reports the prompt-visible success string"
    | Refused e -> failwith e
    Expect.isEmpty ((mem.readAll ()).Result) "the item was retired"

let ``memory tools return Refused when the memory edit fails`` () =
    let mem: Memory =
        { remember =
            fun edit ->
                match edit with
                | Retire _ -> Task.FromException<unit>(System.IO.IOException "locked")
                | _ -> Task.FromResult()
          readAll = fun () -> Task.FromResult([]) }
    match memoryTool mem ignore "retire" """{"id":"stuck"}""" with
    | Refused why -> Expect.stringContains why "memory edit failed" "a failed edit is a refused tool result, not a fabricated success"
    | Returned parts -> failwithf "failed memory edit must not return success: %s" (Format.partsText parts)

let ``memory tools report success from the edit itself, without rereading memory`` () =
    let wrote = ref false
    let mem: Memory =
        { remember = fun _ -> wrote.Value <- true; Task.FromResult()
          readAll = fun () -> Task.FromException<MemoryItem list>(System.IO.IOException "memory unavailable") }
    match memoryTool mem ignore "remember" """{"content":"durable enough"}""" with
    | Returned parts ->
        Expect.isTrue wrote.Value "the edit ran"
        Expect.equal (Format.partsText parts) "remembered." "success does not depend on a follow-up readAll"
    | Refused why -> failwithf "a successful edit must not be refused because readAll is unavailable: %s" why

let ``the wake tool schedules the next wake at now + seconds; negative / overflow arm nothing; zero arms now`` () =
    let mem = FileMemory.create (tmpDir ()) clock
    let arm secs =
        let armed = ref None
        let outcome = memoryTool mem (fun i -> armed.Value <- Some i) "wake" (sprintf """{"seconds":%s}""" secs)
        if secs = "60" then
            match outcome with
            | Returned p -> Expect.equal (Format.partsText p) "armed — wake in about 60 seconds." "wake reports the prompt-visible success string"
            | Refused e -> failwith e
        armed.Value
    Expect.equal (arm "60") (Some(Instant(1000L + 60_000L))) "should be equal" // clock now0 = 1000ms → absolute Instant
    Expect.equal (arm "-5") (None) "should be equal"   // negative → nothing
    Expect.equal (arm "1e18") (None) "should be equal" // so-far-future it would overflow → arms nothing (never an immediate wake)
    Expect.equal (arm "0") (Some(Instant 1000L)) "should be equal" // 0s = wake now (boundary still arms)


let tests =
    testList "Galatea.App.MemoryToolTests" [
        testList "unit" [
            testCase "the remember tool appends a plain memory item (it can never author the constitution); empty content writes nothing" ``the remember tool appends a plain memory item (it can never author the constitution); empty content writes nothing``
            testCase "remember with the reserved profile id pins the standing self-entry; empty content writes nothing" ``remember with the reserved profile id pins the standing self-entry; empty content writes nothing``
            testCase "the retire tool retires a memory by id; an empty id is a no-op" ``the retire tool retires a memory by id; an empty id is a no-op``
            testCase "memory tools return Refused when the memory edit fails" ``memory tools return Refused when the memory edit fails``
            testCase "memory tools report success from the edit itself, without rereading memory" ``memory tools report success from the edit itself, without rereading memory``
            testCase "the wake tool schedules the next wake at now + seconds; negative / overflow arm nothing; zero arms now" ``the wake tool schedules the next wake at now + seconds; negative / overflow arm nothing; zero arms now``
        ]
    ]
