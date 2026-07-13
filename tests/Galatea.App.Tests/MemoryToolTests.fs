module Galatea.App.MemoryToolTests

open Expecto

open System.IO
open System.Threading.Tasks
open Galatea.Core
open Galatea.Runtime
open Galatea.App
open Galatea.App.UnitTestSupport


// ================= memory + scheduled wake tools (remember / retire / wake handlers) =================
// Curated-memory/profile and scheduled wake behavior is exposed as plain tool handlers
// (BuiltinTools.memoryAndWakeTools). Successful handlers return normalized semantic receipts; the tests project or
// rebuild those receipts separately from invocation.

let ``the remember tool appends a plain memory item (it can never author the constitution); empty content writes nothing``
    ()
    =
    let dir = tmpDir ()
    let mem = FileMemory.create dir clock
    // even a remember that tries to smuggle a "scope":"constitution" tag yields a plain memory Set — MemoryEdit
    // has no constructor that targets the seeded constitution.
    memoryTool mem "remember" """{"scope":"constitution","content":"ada likes cats"}"""
    |> ignore

    let all = (mem.readAll ()).Result
    Expect.equal (List.length all) 1 "should be equal"
    Expect.equal (Format.partsText all.[0].content) "ada likes cats" "should be equal"

    match memoryTool mem "remember" """{"content":""}""" with
    | Refused e -> Expect.stringContains (ToolOutcome.refusalText e) "content" "should contain"
    | Returned returned -> failwithf "invalid args must not return: %s" (Format.partsText returned.content)
    | Uncertain e -> failwith e.detail

    Expect.equal (List.length (mem.readAll ()).Result) 1 "the empty-content remember wrote nothing"

let ``remember with the reserved profile id pins the standing self-entry; empty content writes nothing`` () =
    let dir = tmpDir ()
    let mem = FileMemory.create dir clock

    memoryTool mem "remember" """{"id":"profile","pin":true,"content":"I am Galatea, becoming who I choose."}"""
    |> ignore

    Expect.equal (FileMemory.readPinned dir) [ Text "I am Galatea, becoming who I choose." ] "should be equal"
    memoryTool mem "remember" """{"content":""}""" |> ignore // a no-op (the entry is untouched)
    Expect.equal (FileMemory.readPinned dir) [ Text "I am Galatea, becoming who I choose." ] "should be equal"

let ``profile is the reserved standing self-entry — remember cannot write it unpinned`` () =
    let dir = tmpDir ()
    let mem = FileMemory.create dir clock

    memoryTool mem "remember" """{"id":"profile","content":"profile without an explicit pin"}"""
    |> ignore

    Expect.equal (FileMemory.readPinned dir) [ Text "profile without an explicit pin" ] "profile is pinned by its id"

    memoryTool mem "remember" """{"id":"profile","pin":false,"content":"profile still pinned"}"""
    |> ignore

    Expect.equal
        (FileMemory.readPinned dir)
        [ Text "profile still pinned" ]
        "pin=false cannot unpin the reserved profile"

let ``remember and retire reject ids with path syntax — memory ids are map keys, not paths`` () =
    let dir = tmpDir ()
    let mem = FileMemory.create dir clock

    match memoryTool mem "remember" """{"id":"../outside","content":"escape"}""" with
    | Refused e -> Expect.stringContains (ToolOutcome.refusalText e) "memory id" "invalid id is refused"
    | Returned returned -> failwithf "invalid args must not return: %s" (Format.partsText returned.content)
    | Uncertain e -> failwith e.detail

    Expect.isEmpty (mem.readAll ()).Result "invalid id wrote nothing"
    Expect.isFalse (File.Exists(Path.Combine(dir, "outside.md"))) "invalid id did not escape memory/"

    match memoryTool mem "retire" """{"id":"../outside"}""" with
    | Refused e -> Expect.stringContains (ToolOutcome.refusalText e) "memory id" "invalid retire id is refused"
    | Returned returned -> failwithf "invalid args must not return: %s" (Format.partsText returned.content)
    | Uncertain e -> failwith e.detail

let ``remember and retire enforce the advertised ASCII id schema exactly`` () =
    let dir = tmpDir ()
    let mem = FileMemory.create dir clock

    for raw in
        [ """{"id":"\u00e9","content":"unicode"}"""
          """{"id":"abc ","content":"trailing space"}"""
          """{"id":"abc\n","content":"newline"}"""
          """{"id":"abc\r","content":"carriage return"}""" ] do
        match memoryTool mem "remember" raw with
        | Refused e -> Expect.stringContains (ToolOutcome.refusalText e) "memory id" "invalid remember id is refused"
        | Returned returned -> failwithf "invalid args must not return: %s" (Format.partsText returned.content)
        | Uncertain e -> failwith e.detail

    Expect.isEmpty (mem.readAll ()).Result "invalid ids wrote nothing"

    for raw in
        [ """{"id":"\u00e9"}"""
          """{"id":"abc "}"""
          """{"id":"abc\n"}"""
          """{"id":"abc\r"}""" ] do
        match memoryTool mem "retire" raw with
        | Refused e -> Expect.stringContains (ToolOutcome.refusalText e) "memory id" "invalid retire id is refused"
        | Returned returned -> failwithf "invalid args must not return: %s" (Format.partsText returned.content)
        | Uncertain e -> failwith e.detail

let ``remember tool schema exposes id and pin because they are part of the public tool contract`` () =
    let mem = FileMemory.create (tmpDir ()) clock
    let schema, _ = (BuiltinTools.memoryAndWakeTools mem clock).["remember"]
    let raw = schema.schema |> Option.defaultValue ""
    Expect.stringContains raw "\"id\"" "id must be typed in the tool schema"
    Expect.stringContains raw "\"pin\"" "pin must be typed in the tool schema"
    Expect.stringContains raw FileMemory.idPattern "the advertised pattern must be the runtime memory id pattern"

    Expect.stringContains
        raw
        FileMemory.idInvalidCharPattern
        "the schema must reject any character outside the runtime id alphabet"

    Expect.stringContains raw "\"minLength\":1" "the advertised min length must be the runtime memory id lower bound"

    Expect.stringContains
        raw
        (sprintf "\"maxLength\":%d" FileMemory.idMaxLength)
        "the advertised max length must be the runtime memory id length"

let ``the retire tool retires a memory by id; an empty id is invalid and writes nothing`` () =
    let dir = tmpDir ()
    let mem = FileMemory.create dir clock
    memoryTool mem "remember" """{"content":"retire this"}""" |> ignore
    let id = let (MemoryId i) = (mem.readAll ()).Result.[0].id in i

    match memoryTool mem "retire" """{"id":""}""" with
    | Refused e -> Expect.stringContains (ToolOutcome.refusalText e) "memory id" "empty id is refused"
    | Returned returned -> failwithf "invalid args must not return: %s" (Format.partsText returned.content)
    | Uncertain e -> failwith e.detail

    Expect.equal (List.length (mem.readAll ()).Result) 1 "the empty-id retire dropped nothing"

    match memoryTool mem "retire" (sprintf """{"id":"%s"}""" id) with
    | Returned returned ->
        Expect.equal (Format.partsText returned.content) "retired." "retire reports the prompt-visible success string"
    | Refused e -> failwith (ToolOutcome.refusalText e)
    | Uncertain e -> failwith e.detail

    Expect.isEmpty (mem.readAll ()).Result "the item was retired"

let ``memory tools return Refused when preflight proves an edit cannot start`` () =
    let mem: CuratedMemory =
        { validate =
            fun edit ->
                match edit with
                | Retire _ -> Task.FromResult(Error "locked")
                | _ -> Task.FromResult(Ok())
          commit = fun _ _ -> Task.FromResult()
          readAll = fun () -> Task.FromResult []
          previewPinned = fun _ -> Task.FromResult [] }

    match memoryTool mem "retire" """{"id":"stuck"}""" with
    | Refused refusal -> Expect.stringContains (ToolOutcome.refusalText refusal) "locked" "the edit did not start"
    | outcome -> failwithf "preflight failure must refuse: %A" outcome

let ``memory tools report success from the edit itself, without rereading memory`` () =
    let wrote = ref false

    let mem: CuratedMemory =
        { validate =
            fun _ ->
                wrote.Value <- true
                Task.FromResult(Ok())
          commit = fun _ _ -> Task.FromResult()
          readAll = fun () -> Task.FromException<MemoryItem list>(IOException "memory unavailable")
          previewPinned = fun _ -> Task.FromResult [] }

    match memoryTool mem "remember" """{"content":"durable enough"}""" with
    | Returned returned ->
        Expect.isTrue wrote.Value "the edit ran"
        Expect.equal (Format.partsText returned.content) "remembered." "success does not depend on a follow-up readAll"
    | Refused why ->
        failwithf
            "a successful edit must not be refused because readAll is unavailable: %s"
            (ToolOutcome.refusalText why)
    | Uncertain error -> failwith ("memory edit unexpectedly uncertain: " + error.detail)

let ``the wake tool returns durable intent without mutating the wake projection before semantic commit`` () =
    let dir = tmpDir ()
    Store.init dir
    let mem = FileMemory.create dir clock
    let args = ToolArgs """{"seconds":60}"""
    let (ToolArgs rawArgs) = args
    let definition, _ = (BuiltinTools.memoryAndWakeTools mem clock).["wake"]
    let outcome = memoryTool mem "wake" rawArgs

    Expect.isEmpty (Store.readWakes dir) "the immediate handler must not write an operational projection"

    match outcome with
    | Returned returned ->
        Expect.equal
            (Format.partsText returned.content)
            "armed — wake in about 60 seconds."
            "wake reports the prompt-visible success string"

        Expect.isSome returned.receipt "a successful semantic wake intent carries its opaque receipt"
    | Refused e -> failwith (ToolOutcome.refusalText e)
    | Uncertain e -> failwith e.detail

    let instant = Instant 61_000L

    let scheduled =
        [ { sequence = SemanticSeq 1L
            timestamp = 1000L
            event = Reply [ ReplyPart.ToolCall(definition.contract, args) ] }
          { sequence = SemanticSeq 2L
            timestamp = 1000L
            event = ToolResolved(ToolCallId(SemanticSeq 1L, 0), outcome) } ]

    Expect.isTrue (FileWake.reconcile dir scheduled) "startup rebuilds a projection lost after semantic commit"
    Expect.equal (Store.readWakes dir) [ instant ] "the committed receipt is the scheduling authority"

    let due = WakeInput.create instant

    let consumed =
        scheduled
        @ [ { sequence = SemanticSeq 3L
              timestamp = 61_000L
              event = Input(due.principal, due.content) } ]

    Expect.isTrue (FileWake.reconcile dir consumed) "a committed due input removes the projected wake"
    Expect.isEmpty (Store.readWakes dir) "consumption is derivable from semantic history"

    for invalid in [ "-5"; "1e18" ] do
        match memoryTool mem "wake" (sprintf """{"seconds":%s}""" invalid) with
        | Refused _ -> ()
        | other -> failwithf "invalid wake arguments must be refused, got %A" other


let tests =
    testList
        "Galatea.App.MemoryToolTests"
        [ testList
              "unit"
              [ testCase
                    "the remember tool appends a plain memory item (it can never author the constitution); empty content writes nothing"
                    ``the remember tool appends a plain memory item (it can never author the constitution); empty content writes nothing``
                testCase
                    "remember with the reserved profile id pins the standing self-entry; empty content writes nothing"
                    ``remember with the reserved profile id pins the standing self-entry; empty content writes nothing``
                testCase
                    "profile is the reserved standing self-entry — remember cannot write it unpinned"
                    ``profile is the reserved standing self-entry — remember cannot write it unpinned``
                testCase
                    "remember and retire reject ids with path syntax — memory ids are map keys, not paths"
                    ``remember and retire reject ids with path syntax — memory ids are map keys, not paths``
                testCase
                    "remember and retire enforce the advertised ASCII id schema exactly"
                    ``remember and retire enforce the advertised ASCII id schema exactly``
                testCase
                    "remember tool schema exposes id and pin because they are part of the public tool contract"
                    ``remember tool schema exposes id and pin because they are part of the public tool contract``
                testCase
                    "the retire tool retires a memory by id; an empty id is invalid and writes nothing"
                    ``the retire tool retires a memory by id; an empty id is invalid and writes nothing``
                testCase
                    "memory tools return Refused when preflight proves an edit cannot start"
                    ``memory tools return Refused when preflight proves an edit cannot start``
                testCase
                    "memory tools report success from the edit itself, without rereading memory"
                    ``memory tools report success from the edit itself, without rereading memory``
                testCase
                    "the wake tool returns durable intent without mutating the wake projection before semantic commit"
                    ``the wake tool returns durable intent without mutating the wake projection before semantic commit`` ] ]
