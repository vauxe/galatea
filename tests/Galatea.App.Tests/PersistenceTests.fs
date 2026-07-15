module Galatea.App.PersistenceTests

open Expecto

open System
open System.IO
open System.Runtime.InteropServices
open Galatea.Core
open Galatea.Runtime
open Galatea.App
open Galatea.App.UnitTestSupport

let private emptyGenesis: GenesisRecord =
    { roleIdentity = "test-role"
      projectIdentity = "test-project"
      constitutionSource = "test"
      constitution = "test"
      profileSource = None
      profile = None
      createdAt = Instant 100L }

let private profileGenesis text =
    { emptyGenesis with
        profileSource = Some "test-profile"
        profile = Some text }

let private replySequence callNumber = int64 (callNumber * 2 - 1)

let private testCallId callNumber =
    ToolCallId(SemanticSeq(replySequence callNumber), 0)

let private semanticRecord sequence timestamp event =
    { sequence = SemanticSeq sequence
      timestamp = timestamp
      event = event }

let private testContract tool =
    ToolDefinition.create (ToolName tool) "test" None
    |> fun definition -> definition.contract

let private memoryCall tool args =
    ReplyPart.ToolCall(testContract tool, ToolArgs args)

let private parseMemoryEdit tool raw =
    match tool with
    | "remember" -> FileMemory.parseRemember raw
    | "retire" -> FileMemory.parseRetire raw
    | _ -> failwithf "unknown memory fixture tool: %s" tool

let private expectEditError tool raw reason =
    match parseMemoryEdit tool raw with
    | Error message -> Expect.isNonEmpty message reason
    | Ok edit -> failtestf "%s: expected Error, got %A" reason edit


// ================= multimodal parts + blobs =================

let ``FileBlobStore is content-addressed: same bytes dedup to one hash, round-trips, missing -> None`` () =
    let blobs = FileBlobStore.create (tmpDir ())
    let bytes = [| 1uy; 2uy; 3uy; 4uy |]
    let b1 = (blobs.put "image/png" bytes).Result
    let b2 = (blobs.put "image/png" bytes).Result
    Expect.equal b2.hash b1.hash "should be equal"
    Expect.equal b1.mediaType "image/png" "should be equal"

    match (blobs.get b1).Result with
    | Some got -> Expect.equal got bytes "should be equal"
    | None -> failwith "blob should round-trip"

    Expect.equal (blobs.find "deadbeefnotpresent").Result None "should be equal"

let ``FileBlobStore binds the media type into the content address`` () =
    let blobs = FileBlobStore.create (tmpDir ())
    let bytes = [| 1uy; 2uy; 3uy |]
    let png = (blobs.put "image/png" bytes).Result
    let jpeg = (blobs.put "image/jpeg" bytes).Result

    Expect.notEqual png.hash jpeg.hash "a content address must identify the complete typed blob"

    Expect.throws
        (fun () ->
            blobs.get { png with mediaType = "image/jpeg" }
            |> _.GetAwaiter().GetResult()
            |> ignore)
        "a caller cannot relabel stored bytes"

let ``FileBlobStore never returns corrupt bytes under a trusted address`` () =
    let dir = tmpDir ()
    let blobs = FileBlobStore.create dir
    let blob = (blobs.put "image/png" [| 1uy; 2uy; 3uy |]).Result
    File.WriteAllBytes(Path.Combine(dir, "blobs", blob.hash), [| 9uy |])

    Expect.throws
        (fun () -> blobs.get blob |> _.GetAwaiter().GetResult() |> ignore)
        "corruption is an integrity failure, never content"

let ``FileBlobStore repairs a corrupt file at the addressed hash`` () =
    let dir = tmpDir ()
    let blobs = FileBlobStore.create dir
    let bytes = [| 1uy; 2uy; 3uy; 4uy |]
    let b = (blobs.put "image/png" bytes).Result
    let path = Path.Combine(dir, "blobs", b.hash)

    File.WriteAllBytes(path, [| 9uy |])
    let b2 = (blobs.put "image/png" bytes).Result

    Expect.equal b2.hash b.hash "the content address should not change"

    match (blobs.get b).Result with
    | Some got -> Expect.equal got bytes "the addressed blob should be repaired"
    | None -> failwith "blob should be repaired"

let ``FileBlobStore repairs an unreadable mismatched file without reading it`` () =
    if RuntimeInformation.IsOSPlatform OSPlatform.Windows then
        skiptest "Unix file mode semantics are required"
    else
        let dir = tmpDir ()
        let blobs = FileBlobStore.create dir
        let bytes = [| 1uy; 2uy; 3uy; 4uy |]
        let b = (blobs.put "image/png" bytes).Result
        let path = Path.Combine(dir, "blobs", b.hash)

        File.WriteAllBytes(path, [| 9uy; 9uy; 9uy; 9uy; 9uy |])
        File.SetUnixFileMode(path, UnixFileMode.UserWrite)

        let b2 = (blobs.put "image/png" bytes).Result
        Expect.equal b2.hash b.hash "the content address should not change"

        match (blobs.get b).Result with
        | Some got -> Expect.equal got bytes "the unreadable mismatched blob should be replaced"
        | None -> failwith "blob should be repaired"

let ``anthropicImg / openAiImg render an image natively; a missing blob fails the model attempt`` () =
    let blobs = FileBlobStore.create (tmpDir ())
    let bytes = [| 9uy; 8uy; 7uy |]
    let b = (blobs.put "image/png" bytes).Result
    let a = Json.serialize (ModelAdapter.anthropicImg blobs b).Result
    Expect.stringContains a "\"type\":\"image\"" "should contain"
    Expect.stringContains a (Convert.ToBase64String bytes) "should contain"
    let o = Json.serialize (ModelAdapter.openAiImg blobs b).Result
    Expect.stringContains o ("data:image/png;base64," + Convert.ToBase64String bytes) "should contain"

    Expect.throws
        (fun () ->
            ModelAdapter.anthropicImg
                blobs
                { hash = String.replicate 64 "0"
                  mediaType = "image/png"
                  byteLength = 1L }
            |> _.GetAwaiter().GetResult()
            |> ignore)
        "the adapter must not change the committed frame behind its digest"

// ================= FileMemory: lossless, legible =================

let ``FileMemory markdown round-trips text + image refs and an inner --- fence`` () =
    let item: MemoryItem =
        { id = MemoryId "7-2"
          content =
            [ Text "line one\n--- not a fence ---\nthe photo"
              Image
                  { hash = "deadbeef"
                    mediaType = "image/png"
                    byteLength = 2L } ]
          committedAt = Instant 111L
          pinned = false }

    let markdown = FileMemory.toMarkdown item
    Expect.stringContains markdown "committedAt: 111" "the projection names the current version's commit time"
    Expect.isFalse (markdown.Contains "createdAt:") "the projection does not call an update timestamp a creation time"
    Expect.equal (FileMemory.ofMarkdown markdown) item "should be equal"

let ``FileMemory markdown preserves a CRLF body verbatim (lossless; the identical-content no-op holds)`` () =
    let item: MemoryItem =
        { id = MemoryId "crlf-1"
          content = [ Text "first line\r\nsecond line\r\nthird" ] // a body the model emitted with \r\n
          committedAt = Instant 222L
          pinned = false }

    let rt = FileMemory.ofMarkdown (FileMemory.toMarkdown item)
    Expect.equal rt item "should be equal" // the \r is preserved — never silently normalized away

let ``FileMemory ofMarkdown ignores unknown frontmatter fields, content intact`` () =
    let markdown =
        "---\nid: 9-1\nscope: relationship\nkind: insight\ncommittedAt: 42\n---\nada likes tea"

    let it = FileMemory.ofMarkdown markdown
    Expect.equal (Format.partsText it.content) "ada likes tea" "should be equal" // dropped fields simply ignored, content intact
    Expect.equal it.id (MemoryId "9-1") "should be equal"
    Expect.equal it.committedAt (Instant 42L) "should be equal"

let ``FileMemory parsers return exact normalized edits for valid remember and retire`` () =
    let hash = String.replicate 64 "a"

    Expect.equal
        (FileMemory.parseRemember "{\"content\":\"keep exactly\"}")
        (Ok(Upsert(None, [ Text "keep exactly" ], None)))
        "the minimal remember has one unmodified text part"

    Expect.equal
        (FileMemory.parseRemember (
            sprintf
                "{\"id\":\"profile\",\"content\":\"with images\",\"pin\":true,\"images\":[\"[image %s image/png 3]\",\"%s image/jpeg 4\"]}"
                hash
                hash
        ))
        (Ok(
            Upsert(
                Some FileMemory.profileId,
                [ Text "with images"
                  Image
                      { hash = hash
                        mediaType = "image/png"
                        byteLength = 3L }
                  Image
                      { hash = hash
                        mediaType = "image/jpeg"
                        byteLength = 4L } ],
                Some true
            )
        ))
        "all valid fields produce one normalized edit"

    Expect.equal
        (FileMemory.parseRetire "{\"id\":\"profile\"}")
        (Ok(Retire FileMemory.profileId))
        "retire requires exactly one valid id"

let ``FileMemory parsers reject malformed and non-object input`` () =
    for raw in [ null; ""; "{"; "null"; "[]"; "\"text\""; "42"; "true" ] do
        expectEditError "remember" raw "memory edit arguments must be one JSON object"

let ``FileMemory parsers reject ambiguous fields and invalid scalar values`` () =
    [ "remember", "{}", "missing content"
      "remember", """{"content":"  \n  "}""", "blank content"
      "remember", "{\"content\":null}", "null content"
      "remember", "{\"content\":1}", "non-string content"
      "remember", "{\"content\":\"ok\",\"id\":null}", "null id"
      "remember", "{\"content\":\"ok\",\"id\":\"../escape\"}", "invalid id"
      "remember", "{\"content\":\"ok\",\"pin\":\"true\"}", "non-boolean pin"
      "remember", "{\"content\":\"ok\",\"pin\":null}", "null pin"
      "remember", "{\"content\":\"ok\",\"images\":null}", "null images"
      "remember", "{\"content\":\"ok\",\"images\":{}}", "non-array images"
      "remember", "{\"content\":\"ok\",\"scope\":\"constitution\"}", "unknown field"
      "remember", "{\"content\":\"one\",\"content\":\"two\"}", "duplicate field"
      "retire", "{}", "missing retire id"
      "retire", "{\"id\":1}", "non-string retire id"
      "retire", "{\"id\":\"../escape\"}", "invalid retire id"
      "retire", "{\"id\":\"profile\",\"content\":\"extra\"}", "inapplicable retire field"
      "retire", "{\"id\":\"profile\",\"pin\":true}", "inapplicable retire pin"
      "retire", "{\"id\":\"profile\",\"images\":[]}", "inapplicable retire images"
      "retire", "{\"id\":\"one\",\"id\":\"two\"}", "duplicate retire id" ]
    |> List.iter (fun (tool, raw, reason) -> expectEditError tool raw reason)

let ``FileMemory parseRemember rejects the entire images field when any handle is invalid`` () =
    let hash = String.replicate 64 "a"

    Expect.equal
        (FileMemory.parseRemember "{\"content\":\"text only\",\"images\":[]}")
        (Ok(Upsert(None, [ Text "text only" ], None)))
        "an explicitly empty images array is an honest text-only edit"

    [ "{\"content\":\"x\",\"images\":[1]}"
      "{\"content\":\"x\",\"images\":[\"deadbeef image/png 3\"]}"
      sprintf "{\"content\":\"x\",\"images\":[\"%s image/svg+xml 3\"]}" hash
      sprintf "{\"content\":\"x\",\"images\":[\"%s image/png 0\"]}" hash
      sprintf "{\"content\":\"x\",\"images\":[\"%s image/png -1\"]}" hash
      sprintf "{\"content\":\"x\",\"images\":[\"%s image/png many\"]}" hash
      sprintf "{\"content\":\"x\",\"images\":[\"[image %s image/png 3\"]}" hash
      sprintf "{\"content\":\"x\",\"images\":[\"%s image/png 3\",\"invalid image/png 4\"]}" hash ]
    |> List.iter (fun raw -> expectEditError "remember" raw "one invalid image invalidates the complete edit")

let ``FileMemory.readAll orders same-millisecond memories deterministically (tiebreak by id)`` () =
    let dir = tmpDir ()
    let clk: Clock = { now = fun () -> Instant 500L } // several writes share a millisecond (one Intent can carry many Write edits)
    let mem = FileMemory.create dir clk

    for w in [ "alpha"; "beta"; "gamma"; "delta" ] do
        (mem.commit (Instant 500L) (Upsert(None, [ Text w ], None))).Wait()

    let ids =
        (mem.readAll ()).Result |> List.map (fun i -> let (MemoryId id) = i.id in id)

    Expect.equal ids (List.sort ids) "should be equal" // same-ms items come back in deterministic id order, not fs-enumeration order

let ``FileMemory remember then readAll returns the written item — the full memory set`` () =
    let dir = tmpDir ()
    let mem = FileMemory.create dir clock
    (mem.commit (Instant 1000L) (Upsert(None, [ Text "I noticed the rain." ], None))).Wait()
    let all = (mem.readAll ()).Result
    Expect.equal (List.length all) 1 "should be equal"
    Expect.equal (Format.partsText all.[0].content) "I noticed the rain." "should be equal"

let ``FileMemory live view follows the semantic commit even when its file projection fails`` () =
    let dir = tmpDir ()
    let mem = FileMemory.create dir clock
    Directory.CreateDirectory(Path.Combine(dir, "memory", "blocked.md")) |> ignore

    Expect.throws
        (fun () ->
            mem.commit (Instant 777L) (Upsert(Some(MemoryId "blocked"), [ Text "committed fact" ], None))
            |> _.GetAwaiter().GetResult())
        "projection failure is surfaced"

    let item = mem.readAll().Result |> List.exactlyOne
    Expect.equal (Format.partsText item.content) "committed fact" "live memory still reflects semantic authority"
    Expect.equal item.committedAt (Instant 777L) "the terminal event timestamp is authoritative"

let ``FileMemory readAll returns items oldest-first by committedAt`` () =
    let dir = tmpDir ()
    let t = ref 0L
    let mem = FileMemory.create dir (clockRef t)
    t.Value <- 300L
    (mem.commit (Instant 300L) (Upsert(None, [ Text "third" ], None))).Wait()
    t.Value <- 100L
    (mem.commit (Instant 100L) (Upsert(None, [ Text "first" ], None))).Wait()
    t.Value <- 200L
    (mem.commit (Instant 200L) (Upsert(None, [ Text "second" ], None))).Wait()

    let contents =
        (mem.readAll ()).Result |> List.map (fun i -> Format.partsText i.content)

    Expect.equal contents [ "first"; "second"; "third" ] "should be equal"

let ``FileMemory Retire removes an item from the active set (the ledger keeps the history)`` () =
    let dir = tmpDir ()
    let mem = FileMemory.create dir clock
    (mem.commit (Instant 1000L) (Upsert(None, [ Text "keep me" ], None))).Wait()
    (mem.commit (Instant 1000L) (Upsert(None, [ Text "retire me" ], None))).Wait()
    let all = (mem.readAll ()).Result

    let retireId =
        (all |> List.find (fun i -> Format.partsText i.content = "retire me")).id

    (mem.commit (Instant 1000L) (Retire retireId)).Wait()

    let after =
        (mem.readAll ()).Result |> List.map (fun i -> Format.partsText i.content)

    Expect.equal after [ "keep me" ] "should be equal"

let ``FileMemory does NOT evict — it is lossless; the runtime never deletes what was not retired`` () =
    let dir = tmpDir ()
    let mem = FileMemory.create dir clock

    for i in 1..200 do
        (mem.commit (Instant 1000L) (Upsert(None, [ Text(sprintf "memory %d" i) ], None))).Wait()

    Expect.equal (List.length (mem.readAll ()).Result) 200 "should be equal" // all 200 kept — no cap, no forgetting bound

let ``FileMemory commit is idempotent by content — an identical write is a no-op (at-least-once safe)`` () =
    let dir = tmpDir ()
    let t = ref 100L
    let mem = FileMemory.create dir (clockRef t)
    (mem.commit (Instant 100L) (Upsert(None, [ Text "the same note" ], None))).Wait()
    t.Value <- 200L
    (mem.commit (Instant 200L) (Upsert(None, [ Text "the same note" ], None))).Wait() // a redrive of the identical write, later
    let all = (mem.readAll ()).Result
    Expect.equal (List.length all) 1 "should be equal" // kept once — never duplicated by a redrive
    Expect.equal all.[0].committedAt (Instant 100L) "should be equal" // the no-op truly skipped the rewrite — original timestamp preserved

let ``FileMemory applies an explicit pin change to content-addressed memory`` () =
    let dir = tmpDir ()
    let mem = FileMemory.create dir clock
    let content = [ Text "pin this note" ]
    (mem.commit (Instant 100L) (Upsert(None, content, None))).Wait()
    (mem.commit (Instant 200L) (Upsert(None, content, Some true))).Wait()

    let item = mem.readAll().Result |> List.exactlyOne
    Expect.isTrue item.pinned "pin is part of the requested upsert, not discarded as duplicate delivery"
    Expect.equal item.committedAt (Instant 200L) "a changed pin is a new committed memory state"

let ``FileMemory content addresses preserve part structure`` () =
    let dir = tmpDir ()
    let mem = FileMemory.create dir clock
    (mem.commit (Instant 100L) (Upsert(None, [ Text "one"; Text "two" ], None))).Wait()
    (mem.commit (Instant 200L) (Upsert(None, [ Text "one\ntwo" ], None))).Wait()

    Expect.equal
        (mem.readAll().Result |> List.length)
        2
        "distinct structured content cannot collapse to the same address"

let ``FileMemory refuses to rebind a content address`` () =
    let dir = tmpDir ()
    let mem = FileMemory.create dir clock
    (mem.commit (Instant 100L) (Upsert(None, [ Text "addressed content" ], None))).Wait()
    let addressedId = (mem.readAll().Result |> List.exactlyOne).id

    match (mem.validate (Upsert(Some addressedId, [ Text "different content" ], None))).Result with
    | Error _ -> ()
    | Ok() -> failtest "a SHA-256 content address cannot become a mutable explicit key"

let ``FileMemory commit includes image mediaType in the content-addressed id`` () =
    let dir = tmpDir ()
    let mem = FileMemory.create dir clock

    (mem.commit
        (Instant 1000L)
        (Upsert(
            None,
            [ Text "same image bytes"
              Image
                  { hash = "abc123"
                    mediaType = "image/png"
                    byteLength = 3L } ],
            None
        )))
        .Wait()

    (mem.commit
        (Instant 1000L)
        (Upsert(
            None,
            [ Text "same image bytes"
              Image
                  { hash = "abc123"
                    mediaType = "image/jpeg"
                    byteLength = 3L } ],
            None
        )))
        .Wait()

    let all = (mem.readAll ()).Result
    Expect.equal (List.length all) 2 "same hash with different media type is different memory content"

    Expect.equal
        (all
         |> List.collect (fun i -> i.content)
         |> List.choose (function
             | Image b -> Some b.mediaType
             | _ -> None)
         |> Set.ofList)
        (set [ "image/png"; "image/jpeg" ])
        "both media types remain reachable"

let private memorySucceeded callTs cid tool args answerTs =
    let replySeq = replySequence cid

    let edit =
        match parseMemoryEdit tool args with
        | Ok edit -> edit
        | parsed -> failwithf "memory fixture must contain a valid normalized edit, got %A" parsed

    let outcome =
        ToolOutcome.returnedWithReceipt (FileMemory.memoryReceipt edit) [ Text "ok" ]

    [ semanticRecord replySeq callTs (Reply [ memoryCall tool args ])
      semanticRecord (replySeq + 1L) answerTs (ToolResolved(testCallId cid, outcome)) ]

let ``FileMemory.foldEdits replays the ledger to the current memory set (content-addressed Set idempotent-first ts; profile Set last-wins)``
    ()
    =
    let events: SemanticRecord list =
        [ yield! memorySucceeded 90L 1 "remember" "{\"content\":\"alpha\"}" 100L
          yield! memorySucceeded 140L 2 "remember" "{\"content\":\"alpha\"}" 150L // identical → idempotent
          yield! memorySucceeded 190L 3 "remember" "{\"content\":\"beta\"}" 200L
          yield! memorySucceeded 240L 4 "remember" "{\"id\":\"profile\",\"content\":\"profile v1\"}" 250L
          yield! memorySucceeded 290L 5 "remember" "{\"id\":\"profile\",\"content\":\"profile v2\"}" 300L ]

    let items = FileMemory.foldEdits events
    Expect.equal (List.length items) 3 "two distinct memories + the profile"
    let alpha = items |> List.find (fun i -> Format.partsText i.content = "alpha")

    Expect.equal
        alpha.committedAt
        (Instant 100L)
        "Write is idempotent-first by successful ToolResolved time, not attempted-call time"

    let prof = items |> List.find (fun i -> i.id = FileMemory.profileId)
    Expect.equal (Format.partsText prof.content) "profile v2" "profile remember: the last write wins"

let ``FileMemory.foldEdits: a Retire removes the item from the current memory set`` () =
    let one = memorySucceeded 90L 1 "remember" "{\"content\":\"ephemeral\"}" 100L
    let (MemoryId eid) = (FileMemory.foldEdits one).[0].id

    let withRetire =
        one @ memorySucceeded 190L 2 "retire" (sprintf "{\"id\":\"%s\"}" eid) 200L

    Expect.isEmpty (FileMemory.foldEdits withRetire) "the retired memory is gone from the current memory set"

let ``FileMemory.foldEdits ignores refused memory calls because only a successful ToolResolved commits`` () =
    let events =
        [ semanticRecord 1L 100L (Reply [ memoryCall "remember" "{\"content\":\"not committed\"}" ])
          semanticRecord 2L 200L (ToolResolved(testCallId 1, ToolOutcome.refused "io_failed" "disk failed")) ]

    Expect.isEmpty (FileMemory.foldEdits events) "a refused memory tool result must not become current memory on replay"

let ``FileMemory.foldEdits does not reinterpret arbitrary Returned content as a memory commit`` () =
    let events =
        [ semanticRecord 1L 100L (Reply [ memoryCall "remember" "{\"content\":\"intent only\"}" ])
          semanticRecord
              2L
              200L
              (ToolResolved(testCallId 1, ToolOutcome.returned [ Text "arbitrary adapter completion" ])) ]

    Expect.isEmpty
        (FileMemory.foldEdits events)
        "only the normalized receipt produced by the memory tool may advance curated memory"

let ``FileMemory.foldEdits requires a receipt to resolve a recorded memory call`` () =
    let edit = Upsert(None, [ Text "not authorized by this call" ], None)

    let outcome =
        ToolOutcome.returnedWithReceipt (FileMemory.memoryReceipt edit) [ Text "forged" ]

    let orphan = [ semanticRecord 1L 100L (ToolResolved(testCallId 1, outcome)) ]

    let unrelated =
        [ semanticRecord 1L 90L (Reply [ memoryCall "status" "{}" ])
          semanticRecord 2L 100L (ToolResolved(testCallId 1, outcome)) ]

    Expect.isEmpty (FileMemory.foldEdits orphan) "an outcome without its recorded call has no projection authority"

    Expect.isEmpty (FileMemory.foldEdits unrelated) "a receipt cannot turn another tool's result into a memory edit"

let ``FileMemory.foldEdits requires the receipt to match the recorded arguments`` () =
    let receiptEdit = Upsert(None, [ Text "receipt content" ], None)

    let outcome =
        ToolOutcome.returnedWithReceipt (FileMemory.memoryReceipt receiptEdit) [ Text "forged" ]

    let events =
        [ semanticRecord 1L 100L (Reply [ memoryCall "remember" "{\"content\":\"called content\"}" ])
          semanticRecord 2L 200L (ToolResolved(testCallId 1, outcome)) ]

    Expect.isEmpty
        (FileMemory.foldEdits events)
        "a receipt cannot replace the edit expressed by the recorded tool arguments"

let ``FileMemory.foldEdits ignores invalid memory tool attempts because they are not formed edits`` () =
    let events =
        [ semanticRecord 1L 100L (Reply [ memoryCall "remember" "{\"id\":\"../outside\",\"content\":\"escape\"}" ])
          semanticRecord
              2L
              110L
              (ToolResolved(testCallId 1, ToolOutcome.returned [ Text "(remember needs a valid id)" ]))
          yield! memorySucceeded 190L 2 "remember" "{\"content\":\"kept\"}" 200L
          semanticRecord 5L 290L (Reply [ memoryCall "retire" "{\"id\":\"../outside\"}" ])
          semanticRecord 6L 300L (ToolResolved(testCallId 3, ToolOutcome.returned [ Text "(retire needs a valid id)" ])) ]

    let items = FileMemory.foldEdits events
    Expect.equal (List.length items) 1 "invalid attempts are validation responses, not replay-fatal schema corruption"
    Expect.equal (Format.partsText items.[0].content) "kept" "the valid memory still replays"

let ``FileMemory.reconcile repairs an unreadable file from the ledger; a no-ledger-source corrupt file is reported``
    ()
    =
    let dir = tmpDir ()
    let mem = FileMemory.create dir (clockRef (ref 100L))
    (mem.commit (Instant 100L) (Upsert(None, [ Text "my recoverable memory" ], None))).Wait()
    let memFile = (Directory.GetFiles(Path.Combine(dir, "memory"), "*.md")).[0]
    File.WriteAllText(memFile, "corrupt — no fences") // the recoverable one (has a ledger source)
    File.WriteAllText(Path.Combine(dir, "memory", "orphan.md"), "corrupt — no fences") // no ledger source

    let events =
        memorySucceeded 90L 1 "remember" "{\"content\":\"my recoverable memory\"}" 100L

    let reconciliation = FileMemory.reconcile dir emptyGenesis events
    Expect.equal (List.length reconciliation.repaired) 1 "the ledger-sourced file is repaired"

    Expect.stringContains
        (String.concat "," reconciliation.unreconciled)
        "orphan.md"
        "the no-ledger-source corrupt file is reported, never silently dropped"

    let all = (mem.readAll ()).Result
    Expect.equal (List.length all) 1 "the repaired memory is readable again (orphan still skipped)"
    Expect.equal (Format.partsText all.[0].content) "my recoverable memory" "repaired content matches the ledger"

let ``FileMemory.reconcile returns the ledger-derived current view it already computed`` () =
    let dir = tmpDir ()

    let events = memorySucceeded 90L 1 "remember" "{\"content\":\"one fold\"}" 100L

    let reconciliation = FileMemory.reconcile dir emptyGenesis events

    Expect.equal
        (reconciliation.current |> List.map (fun item -> Format.partsText item.content))
        [ "one fold" ]
        "startup can initialize live memory from reconciliation without replaying the ledger again"

let ``FileMemory.reconcile repairs a parseable but drifted current item from the ledger`` () =
    let dir = tmpDir ()
    let mem = FileMemory.create dir (clockRef (ref 100L))
    (mem.commit (Instant 100L) (Upsert(None, [ Text "ledger truth" ], None))).Wait()
    let memFile = (Directory.GetFiles(Path.Combine(dir, "memory"), "*.md")).[0]
    let original = FileMemory.ofMarkdown (File.ReadAllText memFile)

    let drifted =
        { original with
            content = [ Text "tampered but parseable" ] }

    File.WriteAllText(memFile, FileMemory.toMarkdown drifted)
    let events = memorySucceeded 90L 1 "remember" "{\"content\":\"ledger truth\"}" 100L
    let reconciliation = FileMemory.reconcile dir emptyGenesis events

    Expect.equal
        (List.length reconciliation.repaired)
        1
        "a parseable item that disagrees with the ledger is repaired, not kept as current"

    Expect.equal
        (Format.partsText (mem.readAll ()).Result.[0].content)
        "ledger truth"
        "the ledger-authored content is current again"

let ``FileMemory.reconcile repairs a parseable current item whose timestamp drifted from the ledger`` () =
    let dir = tmpDir ()
    let mem = FileMemory.create dir (clockRef (ref 100L))
    (mem.commit (Instant 100L) (Upsert(None, [ Text "ledger time" ], None))).Wait()
    let memFile = (Directory.GetFiles(Path.Combine(dir, "memory"), "*.md")).[0]
    let original = FileMemory.ofMarkdown (File.ReadAllText memFile)

    let drifted =
        { original with
            committedAt = Instant 999L }

    File.WriteAllText(memFile, FileMemory.toMarkdown drifted)
    let events = memorySucceeded 90L 1 "remember" "{\"content\":\"ledger time\"}" 100L
    let reconciliation = FileMemory.reconcile dir emptyGenesis events

    Expect.equal
        (List.length reconciliation.repaired)
        1
        "a timestamp drift changes recall ordering/time filters, so it is repaired too"

    Expect.equal (mem.readAll ()).Result.[0].committedAt (Instant 100L) "the ledger commit timestamp is restored"

let ``FileMemory.reconcile removes a parseable ledger-orphan from the current memory set`` () =
    let dir = tmpDir ()
    let mem = FileMemory.create dir (clockRef (ref 100L))
    (mem.commit (Instant 100L) (Upsert(None, [ Text "retired truth" ], None))).Wait()
    let memFile = (Directory.GetFiles(Path.Combine(dir, "memory"), "*.md")).[0]
    let item = FileMemory.ofMarkdown (File.ReadAllText memFile)
    (mem.commit (Instant 200L) (Retire item.id)).Wait()
    File.WriteAllText(memFile, FileMemory.toMarkdown item)
    let (MemoryId id) = item.id

    let events =
        [ yield! memorySucceeded 90L 1 "remember" "{\"content\":\"retired truth\"}" 100L
          yield! memorySucceeded 190L 2 "retire" (sprintf "{\"id\":\"%s\"}" id) 200L ]

    let reconciliation = FileMemory.reconcile dir emptyGenesis events

    Expect.stringContains
        (String.concat "," reconciliation.unreconciled)
        (Path.GetFileName memFile)
        "a parseable file with no current ledger source is reported"

    Expect.isEmpty (mem.readAll ()).Result "the orphan is not kept as current memory after boot reconcile"

let ``FileMemory.reconcile keeps the parseable genesis-seeded profile before any successful profile edit`` () =
    let dir = tmpDir ()
    let reconciliation = FileMemory.reconcile dir (profileGenesis "seeded profile") []

    Expect.isEmpty
        reconciliation.unreconciled
        "the reserved seed profile is current even before the model has updated it into the ledger"

    Expect.equal
        (FileMemory.pinnedParts reconciliation.current)
        [ Text "seeded profile" ]
        "the seeded profile remains furnished"

let ``FileMemory.reconcile keeps a parseable profile entry before any successful profile edit`` () =
    let dir = tmpDir ()
    Directory.CreateDirectory(Path.Combine(dir, "memory")) |> ignore

    let current =
        { id = FileMemory.profileId
          content = [ Text "current profile" ]
          committedAt = Instant 100L
          pinned = true }

    File.WriteAllText(Path.Combine(dir, "memory", "profile.md"), FileMemory.toMarkdown current)
    let reconciliation = FileMemory.reconcile dir (profileGenesis "current profile") []

    Expect.isEmpty
        reconciliation.unreconciled
        "before a successful profile edit, the current profile file is already current"

    Expect.equal
        (FileMemory.pinnedParts reconciliation.current)
        [ Text "current profile" ]
        "the profile remains furnished"

let ``FileMemory.reconcile removes a stale profile once the ledger retired profile`` () =
    let dir = tmpDir ()
    FileMemory.reconcile dir (profileGenesis "seeded profile") [] |> ignore
    let events = memorySucceeded 190L 1 "retire" "{\"id\":\"profile\"}" 200L

    let reconciliation =
        FileMemory.reconcile dir (profileGenesis "seeded profile") events

    Expect.stringContains
        (String.concat "," reconciliation.unreconciled)
        "profile.md"
        "a profile retired in the ledger is not protected by the pre-edit current-profile rule"

    Expect.equal
        (FileMemory.pinnedParts reconciliation.current)
        []
        "the retired profile is no longer furnished as current"

let ``FileMemory.reconcile ignores a refused profile update and preserves the seeded profile`` () =
    let dir = tmpDir ()
    FileMemory.reconcile dir (profileGenesis "seeded profile") [] |> ignore

    let events =
        [ semanticRecord 1L 200L (Reply [ memoryCall "remember" "{\"id\":\"profile\",\"content\":\"failed rewrite\"}" ])
          semanticRecord 2L 250L (ToolResolved(testCallId 1, ToolOutcome.refused "io_failed" "disk failed")) ]

    let reconciliation =
        FileMemory.reconcile dir (profileGenesis "seeded profile") events

    Expect.isEmpty reconciliation.unreconciled "a refused profile edit is not a ledger-authored current profile"

    Expect.equal
        (FileMemory.pinnedParts reconciliation.current)
        [ Text "seeded profile" ]
        "the current profile remains furnished until a successful profile edit"

let ``FileMemory.reconcile rebuilds a MISSING (deleted) file from the ledger, not only a corrupt one`` () =
    let dir = tmpDir ()
    let mem = FileMemory.create dir (clockRef (ref 100L))
    (mem.commit (Instant 100L) (Upsert(None, [ Text "a deleted memory" ], None))).Wait()
    File.Delete((Directory.GetFiles(Path.Combine(dir, "memory"), "*.md")).[0]) // out-of-band deletion (not corruption)

    Expect.equal
        (List.length (mem.readAll ()).Result)
        1
        "projection deletion cannot override the live ledger-derived memory view"

    let events =
        memorySucceeded 90L 1 "remember" "{\"content\":\"a deleted memory\"}" 100L

    let reconciliation = FileMemory.reconcile dir emptyGenesis events

    Expect.equal
        (List.length reconciliation.repaired)
        1
        "the deleted file is rebuilt from the ledger (a lost current item, not only a corrupt one)"

    Expect.equal (Format.partsText (mem.readAll ()).Result.[0].content) "a deleted memory" "the memory is back"

let ``pinnedParts furnishes every pinned entry — profile bare, others with their bracketed id`` () =
    let dir = tmpDir ()
    let t = ref 100L
    let mem = FileMemory.create dir (clockRef t)
    (mem.commit (Instant 100L) (Upsert(Some FileMemory.profileId, [ Text "the self-entry" ], Some true))).Wait()
    t.Value <- 200L
    (mem.commit (Instant 200L) (Upsert(Some(MemoryId "goals"), [ Text "ship the runtime" ], Some true))).Wait()
    t.Value <- 300L
    (mem.commit (Instant 300L) (Upsert(None, [ Text "unpinned fact" ], None))).Wait()
    let text = mem.readAll().Result |> FileMemory.pinnedParts |> Format.partsText
    Expect.stringContains text "the self-entry" "profile content furnished, bare"
    Expect.stringContains text "[goals]" "a pinned entry carries its bracketed id"
    Expect.stringContains text "ship the runtime" "pinned content furnished"
    Expect.isFalse (text.Contains "unpinned fact") "unpinned entries stay out of the frame"

let ``remember with an id upserts in place; an omitted pin preserves the entry's pin`` () =
    let dir = tmpDir ()
    let t = ref 100L
    let mem = FileMemory.create dir (clockRef t)
    (mem.commit (Instant 100L) (Upsert(Some(MemoryId "goals"), [ Text "v1" ], Some true))).Wait()
    t.Value <- 200L
    (mem.commit (Instant 200L) (Upsert(Some(MemoryId "goals"), [ Text "v2" ], None))).Wait() // an update that omits pin
    let all = (mem.readAll ()).Result
    Expect.equal (List.length all) 1 "superseded in place, never duplicated"
    Expect.equal (Format.partsText all.[0].content) "v2" "latest content wins"
    Expect.isTrue all.[0].pinned "the pin survives an update that omits it"

// ================= FileMemory: the profile (reserved, named, superseded in place) =================

let ``a pinned profile Set writes then supersedes the single named entry in place — one entry, latest content`` () =
    let dir = tmpDir ()
    let t = ref 100L
    let mem = FileMemory.create dir (clockRef t)
    (mem.commit (Instant 100L) (Upsert(Some FileMemory.profileId, [ Text "I am just waking." ], Some true))).Wait()
    t.Value <- 200L

    (mem.commit
        (Instant 200L)
        (Upsert(Some FileMemory.profileId, [ Text "I am Galatea, and I choose my own becoming." ], Some true)))
        .Wait()

    let all = (mem.readAll ()).Result
    Expect.equal (List.length all) 1 "should be equal" // never duplicated — one reserved entry, superseded in place
    Expect.equal (Format.partsText all.[0].content) "I am Galatea, and I choose my own becoming." "should be equal" // latest content wins
    Expect.equal all.[0].committedAt (Instant 200L) "should be equal" // committedAt re-stamped when the content changed

let ``an identical profile Set is idempotent — a redrive does not re-stamp committedAt`` () =
    let dir = tmpDir ()
    let t = ref 100L
    let mem = FileMemory.create dir (clockRef t)
    (mem.commit (Instant 100L) (Upsert(Some FileMemory.profileId, [ Text "current profile" ], Some true))).Wait()
    t.Value <- 200L
    (mem.commit (Instant 200L) (Upsert(Some FileMemory.profileId, [ Text "current profile" ], Some true))).Wait() // a redrive of the identical profile
    let all = (mem.readAll ()).Result
    Expect.equal (List.length all) 1 "should be equal"
    Expect.equal all.[0].committedAt (Instant 100L) "should be equal" // the no-op truly skipped the rewrite — original timestamp preserved

let ``profile id is pinned by invariant, not by a mutable frontmatter flag`` () =
    let item =
        FileMemory.ofMarkdown "---\nid: profile\ncommittedAt: 100\npinned: false\n---\ncurrent profile"

    Expect.isTrue item.pinned "profile is the standing self-entry whenever it exists"

let ``FileMemory refuses unsafe explicit ids before they can become projection paths`` () =
    let dir = tmpDir ()
    let mem = FileMemory.create dir clock

    Expect.throws
        (fun () ->
            (mem.commit (Instant 1000L) (Upsert(Some(MemoryId "../outside"), [ Text "escape" ], Some true)))
                .GetAwaiter()
                .GetResult()
            |> ignore)
        "unsafe ids are invalid map keys"

    Expect.isEmpty (mem.readAll ()).Result "the invalid id wrote no current memory"
    Expect.isFalse (File.Exists(Path.Combine(dir, "outside.md"))) "the projection path cannot escape memory/"

// ================= Tool runtime: registry + built-ins =================

let tests =
    testList
        "Galatea.App.PersistenceTests"
        [ testList
              "unit"
              [ testCase
                    "FileMemory markdown round-trips text + image refs and an inner --- fence"
                    ``FileMemory markdown round-trips text + image refs and an inner --- fence``
                testCase
                    "FileMemory markdown preserves a CRLF body verbatim (lossless; the identical-content no-op holds)"
                    ``FileMemory markdown preserves a CRLF body verbatim (lossless; the identical-content no-op holds)``
                testCase
                    "FileMemory ofMarkdown ignores unknown frontmatter fields, content intact"
                    ``FileMemory ofMarkdown ignores unknown frontmatter fields, content intact``
                testCase
                    "FileMemory parsers return exact normalized edits for valid remember and retire"
                    ``FileMemory parsers return exact normalized edits for valid remember and retire``
                testCase
                    "FileMemory parsers reject malformed and non-object input"
                    ``FileMemory parsers reject malformed and non-object input``
                testCase
                    "FileMemory parsers reject ambiguous fields and invalid scalar values"
                    ``FileMemory parsers reject ambiguous fields and invalid scalar values``
                testCase
                    "FileMemory parseRemember rejects the entire images field when any handle is invalid"
                    ``FileMemory parseRemember rejects the entire images field when any handle is invalid`` ]
          testList
              "integration"
              [ testCase
                    "FileBlobStore is content-addressed: same bytes dedup to one hash, round-trips, missing -> None"
                    ``FileBlobStore is content-addressed: same bytes dedup to one hash, round-trips, missing -> None``
                testCase
                    "FileBlobStore binds the media type into the content address"
                    ``FileBlobStore binds the media type into the content address``
                testCase
                    "FileBlobStore never returns corrupt bytes under a trusted address"
                    ``FileBlobStore never returns corrupt bytes under a trusted address``
                testCase
                    "FileBlobStore repairs a corrupt file at the addressed hash"
                    ``FileBlobStore repairs a corrupt file at the addressed hash``
                testCase
                    "FileBlobStore repairs an unreadable mismatched file without reading it"
                    ``FileBlobStore repairs an unreadable mismatched file without reading it``
                testCase
                    "anthropicImg / openAiImg render an image natively; a missing blob fails the model attempt"
                    ``anthropicImg / openAiImg render an image natively; a missing blob fails the model attempt``
                testCase
                    "FileMemory.readAll orders same-millisecond memories deterministically (tiebreak by id)"
                    ``FileMemory.readAll orders same-millisecond memories deterministically (tiebreak by id)``
                testCase
                    "FileMemory remember then readAll returns the written item — the full memory set"
                    ``FileMemory remember then readAll returns the written item — the full memory set``
                testCase
                    "FileMemory live view follows the semantic commit even when its file projection fails"
                    ``FileMemory live view follows the semantic commit even when its file projection fails``
                testCase
                    "FileMemory readAll returns items oldest-first by committedAt"
                    ``FileMemory readAll returns items oldest-first by committedAt``
                testCase
                    "FileMemory Retire removes an item from the active set (the ledger keeps the history)"
                    ``FileMemory Retire removes an item from the active set (the ledger keeps the history)``
                testCase
                    "FileMemory does NOT evict — it is lossless; the runtime never deletes what was not retired"
                    ``FileMemory does NOT evict — it is lossless; the runtime never deletes what was not retired``
                testCase
                    "FileMemory commit is idempotent by content — an identical write is a no-op (at-least-once safe)"
                    ``FileMemory commit is idempotent by content — an identical write is a no-op (at-least-once safe)``
                testCase
                    "FileMemory applies an explicit pin change to content-addressed memory"
                    ``FileMemory applies an explicit pin change to content-addressed memory``
                testCase
                    "FileMemory content addresses preserve part structure"
                    ``FileMemory content addresses preserve part structure``
                testCase
                    "FileMemory refuses to rebind a content address"
                    ``FileMemory refuses to rebind a content address``
                testCase
                    "FileMemory commit includes image mediaType in the content-addressed id"
                    ``FileMemory commit includes image mediaType in the content-addressed id``
                testCase
                    "FileMemory.foldEdits replays the ledger to the current memory set (content-addressed Set idempotent-first ts; profile Set last-wins)"
                    ``FileMemory.foldEdits replays the ledger to the current memory set (content-addressed Set idempotent-first ts; profile Set last-wins)``
                testCase
                    "FileMemory.foldEdits: a Retire removes the item from the current memory set"
                    ``FileMemory.foldEdits: a Retire removes the item from the current memory set``
                testCase
                    "FileMemory.foldEdits ignores refused memory calls because only a successful ToolResolved commits"
                    ``FileMemory.foldEdits ignores refused memory calls because only a successful ToolResolved commits``
                testCase
                    "FileMemory.foldEdits does not reinterpret arbitrary Returned content as a memory commit"
                    ``FileMemory.foldEdits does not reinterpret arbitrary Returned content as a memory commit``
                testCase
                    "FileMemory.foldEdits requires a receipt to resolve a recorded memory call"
                    ``FileMemory.foldEdits requires a receipt to resolve a recorded memory call``
                testCase
                    "FileMemory.foldEdits requires the receipt to match the recorded arguments"
                    ``FileMemory.foldEdits requires the receipt to match the recorded arguments``
                testCase
                    "FileMemory.foldEdits ignores invalid memory tool attempts because they are not formed edits"
                    ``FileMemory.foldEdits ignores invalid memory tool attempts because they are not formed edits``
                testCase
                    "FileMemory.reconcile repairs an unreadable file from the ledger; a no-ledger-source corrupt file is reported"
                    ``FileMemory.reconcile repairs an unreadable file from the ledger; a no-ledger-source corrupt file is reported``
                testCase
                    "FileMemory.reconcile returns the ledger-derived current view it already computed"
                    ``FileMemory.reconcile returns the ledger-derived current view it already computed``
                testCase
                    "FileMemory.reconcile repairs a parseable but drifted current item from the ledger"
                    ``FileMemory.reconcile repairs a parseable but drifted current item from the ledger``
                testCase
                    "FileMemory.reconcile repairs a parseable current item whose timestamp drifted from the ledger"
                    ``FileMemory.reconcile repairs a parseable current item whose timestamp drifted from the ledger``
                testCase
                    "FileMemory.reconcile removes a parseable ledger-orphan from the current memory set"
                    ``FileMemory.reconcile removes a parseable ledger-orphan from the current memory set``
                testCase
                    "FileMemory.reconcile keeps the parseable genesis-seeded profile before any successful profile edit"
                    ``FileMemory.reconcile keeps the parseable genesis-seeded profile before any successful profile edit``
                testCase
                    "FileMemory.reconcile keeps a parseable profile entry before any successful profile edit"
                    ``FileMemory.reconcile keeps a parseable profile entry before any successful profile edit``
                testCase
                    "FileMemory.reconcile removes a stale profile once the ledger retired profile"
                    ``FileMemory.reconcile removes a stale profile once the ledger retired profile``
                testCase
                    "FileMemory.reconcile ignores a refused profile update and preserves the seeded profile"
                    ``FileMemory.reconcile ignores a refused profile update and preserves the seeded profile``
                testCase
                    "FileMemory.reconcile rebuilds a MISSING (deleted) file from the ledger, not only a corrupt one"
                    ``FileMemory.reconcile rebuilds a MISSING (deleted) file from the ledger, not only a corrupt one``
                testCase
                    "pinnedParts furnishes every pinned entry — profile bare, others with their bracketed id"
                    ``pinnedParts furnishes every pinned entry — profile bare, others with their bracketed id``
                testCase
                    "remember with an id upserts in place; an omitted pin preserves the entry's pin"
                    ``remember with an id upserts in place; an omitted pin preserves the entry's pin``
                testCase
                    "a pinned profile Set writes then supersedes the single named entry in place — one entry, latest content"
                    ``a pinned profile Set writes then supersedes the single named entry in place — one entry, latest content``
                testCase
                    "an identical profile Set is idempotent — a redrive does not re-stamp committedAt"
                    ``an identical profile Set is idempotent — a redrive does not re-stamp committedAt``
                testCase
                    "profile id is pinned by invariant, not by a mutable frontmatter flag"
                    ``profile id is pinned by invariant, not by a mutable frontmatter flag``
                testCase
                    "FileMemory refuses unsafe explicit ids before they can become projection paths"
                    ``FileMemory refuses unsafe explicit ids before they can become projection paths`` ] ]
