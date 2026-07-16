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
// (BuiltinTools.memoryAndWakeTools). Projections derive their state from the recorded call and successful terminal event.

let private standingMemory (memory: CuratedMemory) =
    memory.readAll().Result |> FileMemory.pinnedParts

let ``the remember tool rejects unknown fields, appends plain memory, and rejects empty content`` () =
    let dir = tmpDir ()
    let mem = FileMemory.create dir clock

    match memoryTool mem "remember" """{"scope":"constitution","content":"ada likes cats"}""" with
    | Refused e -> Expect.stringContains (ToolOutcome.refusalText e) "field" "unknown fields are refused"
    | outcome -> failtestf "unknown memory fields must be refused, got %A" outcome

    Expect.isEmpty (mem.readAll ()).Result "an ambiguous remember writes nothing"

    memoryTool mem "remember" """{"content":"ada likes cats"}""" |> ignore

    let all = (mem.readAll ()).Result
    Expect.equal (List.length all) 1 "should be equal"
    Expect.equal (Format.partsText all.[0].content) "ada likes cats" "should be equal"

    match memoryTool mem "remember" """{"content":""}""" with
    | Refused e -> Expect.stringContains (ToolOutcome.refusalText e) "content" "should contain"
    | Returned returned -> failwithf "invalid args must not return: %s" (Format.partsText returned.content)
    | Uncertain e -> failwith e.detail

    Expect.equal (List.length (mem.readAll ()).Result) 1 "the empty-content remember wrote nothing"

let ``remember without an id uses the full content digest`` () =
    let mem = FileMemory.create (tmpDir ()) clock

    memoryTool mem "remember" """{"content":"content-addressed memory"}""" |> ignore

    let (MemoryId id) = (mem.readAll ()).Result |> List.exactlyOne |> _.id
    Expect.isTrue (Format.isSha256Hex id) "a content address is the complete SHA-256 digest"

let ``remember with the reserved profile id pins the standing self-entry; empty content writes nothing`` () =
    let dir = tmpDir ()
    let mem = FileMemory.create dir clock

    memoryTool mem "remember" """{"id":"profile","pin":true,"content":"I am Galatea, becoming who I choose."}"""
    |> ignore

    Expect.equal (standingMemory mem) [ Text "I am Galatea, becoming who I choose." ] "should be equal"
    memoryTool mem "remember" """{"content":""}""" |> ignore // a no-op (the entry is untouched)
    Expect.equal (standingMemory mem) [ Text "I am Galatea, becoming who I choose." ] "should be equal"

let ``profile is the reserved standing self-entry — remember cannot write it unpinned`` () =
    let dir = tmpDir ()
    let mem = FileMemory.create dir clock

    memoryTool mem "remember" """{"id":"profile","content":"profile without an explicit pin"}"""
    |> ignore

    Expect.equal (standingMemory mem) [ Text "profile without an explicit pin" ] "profile is pinned by its id"

    memoryTool mem "remember" """{"id":"profile","pin":false,"content":"profile still pinned"}"""
    |> ignore

    Expect.equal (standingMemory mem) [ Text "profile still pinned" ] "pin=false cannot unpin the reserved profile"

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
    let schema, _ = (BuiltinTools.memoryAndWakeTools mem).["remember"]
    let raw = schema.schema |> Option.defaultValue ""
    Expect.stringContains raw "\"id\"" "id must be typed in the tool schema"
    Expect.stringContains raw "\"pin\"" "pin must be typed in the tool schema"
    Expect.stringContains raw FileMemory.idPattern "the advertised pattern must be the runtime memory id pattern"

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
    let args = ToolArgs """{"at":61000}"""
    let (ToolArgs rawArgs) = args
    let definition, _ = (BuiltinTools.memoryAndWakeTools mem).["wake"]
    let outcome = memoryTool mem "wake" rawArgs

    Expect.isEmpty (Store.readWakes dir) "the immediate handler must not write an operational projection"

    match outcome with
    | Returned returned ->
        Expect.equal
            (Format.partsText returned.content)
            "armed — wake at 61000."
            "wake reports the prompt-visible success string"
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
    Expect.equal (Store.readWakes dir) [ instant ] "the recorded call is the scheduling authority"

    let unrelatedDefinition = ToolDefinition.create (ToolName "status") "status" None

    let unrelated =
        [ { sequence = SemanticSeq 1L
            timestamp = 1000L
            event = Reply [ ReplyPart.ToolCall(unrelatedDefinition.contract, ToolArgs "{}") ] }
          { sequence = SemanticSeq 2L
            timestamp = 1000L
            event = ToolResolved(ToolCallId(SemanticSeq 1L, 0), outcome) } ]

    Expect.isEmpty (FileWake.current unrelated) "another tool's result cannot grant scheduling authority"

    let differentArgs =
        [ { sequence = SemanticSeq 1L
            timestamp = 1000L
            event = Reply [ ReplyPart.ToolCall(definition.contract, ToolArgs "{\"at\":121000}") ] }
          { sequence = SemanticSeq 2L
            timestamp = 1000L
            event = ToolResolved(ToolCallId(SemanticSeq 1L, 0), outcome) } ]

    Expect.equal
        (FileWake.current differentArgs)
        [ Instant 121_000L ]
        "the returned display content cannot replace the instant expressed by the recorded call"

    let due = WakeInput.create instant

    let consumed =
        scheduled
        @ [ { sequence = SemanticSeq 3L
              timestamp = 61_000L
              event = Input(due.principal, due.content) } ]

    Expect.isTrue (FileWake.reconcile dir consumed) "a committed due input removes the projected wake"
    Expect.isEmpty (Store.readWakes dir) "consumption is derivable from semantic history"

    for equivalentInteger in [ "61000.0"; "6.1e4" ] do
        match memoryTool mem "wake" (sprintf """{"at":%s}""" equivalentInteger) with
        | Returned _ -> ()
        | other -> failwithf "schema-equivalent integer %s was rejected as %A" equivalentInteger other

    for invalid in [ "-5"; "0.5"; "9223372036854775808"; "1e30" ] do
        match memoryTool mem "wake" (sprintf """{"at":%s}""" invalid) with
        | Refused refusal -> Expect.equal refusal.code "invalid_args" "static range errors belong to argument parsing"
        | other -> failwithf "invalid wake arguments must be refused, got %A" other

    let wakeSchema, _ = (BuiltinTools.memoryAndWakeTools mem).["wake"]

    Expect.stringContains
        (wakeSchema.schema |> Option.defaultValue "")
        "\"type\":\"integer\",\"minimum\":0,\"maximum\":9223372036854775807"
        "the advertised range matches the parser's absolute instant range"

    for invalid in
        [ null
          ""
          "null"
          "[]"
          "{bad"
          "{}"
          """{"at":"61000"}"""
          """{"extra":61000}"""
          """{"at":61000,"at":30000}""" ] do
        match memoryTool mem "wake" invalid with
        | Refused refusal -> Expect.equal refusal.code "invalid_args" "invalid wake input is explicit"
        | outcome -> failwithf "invalid wake args %A unexpectedly produced %A" invalid outcome

let ``a consumed wake instant cannot be rearmed`` () =
    let instant = Instant 61_000L
    let due = WakeInput.create instant
    let definition = ToolDefinition.create (ToolName "wake") "wake" None
    let initialArgs = ToolArgs "{\"at\":61000}"
    let rearmArgs = ToolArgs "{\"at\":61000}"

    let outcome = ToolOutcome.returned [ Text "armed" ]

    let records =
        [ { sequence = SemanticSeq 1L
            timestamp = 1_000L
            event = Reply [ ReplyPart.ToolCall(definition.contract, initialArgs) ] }
          { sequence = SemanticSeq 2L
            timestamp = 1_000L
            event = ToolResolved(ToolCallId(SemanticSeq 1L, 0), outcome) }
          { sequence = SemanticSeq 3L
            timestamp = 61_000L
            event = Input(due.principal, due.content) }
          { sequence = SemanticSeq 4L
            timestamp = 61_000L
            event = Reply [ ReplyPart.ToolCall(definition.contract, rearmArgs) ] }
          { sequence = SemanticSeq 5L
            timestamp = 61_000L
            event = ToolResolved(ToolCallId(SemanticSeq 4L, 0), outcome) } ]

    Expect.isEmpty
        (FileWake.current records)
        "a consumed absolute instant remains consumed even when a later wake call resolves to it"

    let dir = tmpDir ()
    Store.init dir

    Store.createGenesis
        dir
        { roleIdentity = "test-role"
          projectIdentity = "test-project"
          constitutionSource = "test"
          constitution = "test"
          profileSource = None
          profile = None
          createdAt = Instant 0L }

    let state =
        Decide.decide State.initial (Input(due.principal, due.content))
        |> Option.defaultWith (fun () -> failtest "the canonical wake input should be admissible")

    Store.commitInput dir 61_000L due due.content state |> ignore

    FileWake.projectResolved
        dir
        61_000L
        { id = ToolCallId(SemanticSeq 4L, 0)
          contract = definition.contract
          args = rearmArgs }
        outcome
    |> _.Wait()

    Expect.isEmpty (Store.readWakes dir) "incremental projection cannot arm an already-consumed instant"


let tests =
    testList
        "Galatea.App.MemoryToolTests"
        [ testList
              "unit"
              [ testCase
                    "the remember tool rejects unknown fields, appends plain memory, and rejects empty content"
                    ``the remember tool rejects unknown fields, appends plain memory, and rejects empty content``
                testCase
                    "remember without an id uses the full content digest"
                    ``remember without an id uses the full content digest``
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
                    ``the wake tool returns durable intent without mutating the wake projection before semantic commit``
                testCase "a consumed wake instant cannot be rearmed" ``a consumed wake instant cannot be rearmed`` ] ]
