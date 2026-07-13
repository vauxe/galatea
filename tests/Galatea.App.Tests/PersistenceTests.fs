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
      constitutionDigest = Digest "constitution"
      profileSource = None
      profile = None
      profileDigest = None
      createdAt = Instant 100L }

let private profileGenesis text =
    { emptyGenesis with
        profileSource = Some "test-profile"
        profile = Some text
        profileDigest = Some(Digest "profile") }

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
          createdAt = Instant 111L
          pinned = false }

    Expect.equal (FileMemory.ofMarkdown (FileMemory.toMarkdown item)) item "should be equal"

let ``FileMemory markdown preserves a CRLF body verbatim (lossless; the identical-content no-op holds)`` () =
    let item: MemoryItem =
        { id = MemoryId "crlf-1"
          content = [ Text "first line\r\nsecond line\r\nthird" ] // a body the model emitted with \r\n
          createdAt = Instant 222L
          pinned = false }

    let rt = FileMemory.ofMarkdown (FileMemory.toMarkdown item)
    Expect.equal rt item "should be equal" // the \r is preserved — never silently normalized away

let ``FileMemory ofMarkdown ignores unknown frontmatter fields, content intact`` () =
    let markdown =
        "---\nid: 9-1\nscope: relationship\nkind: insight\ncreatedAt: 42\n---\nada likes tea"

    let it = FileMemory.ofMarkdown markdown
    Expect.equal (Format.partsText it.content) "ada likes tea" "should be equal" // dropped fields simply ignored, content intact
    Expect.equal it.id (MemoryId "9-1") "should be equal"
    Expect.equal it.createdAt (Instant 42L) "should be equal"

let ``FileMemory.readAll orders same-millisecond memories deterministically (tiebreak by id)`` () =
    let dir = tmpDir ()
    let clk: Clock = { now = fun () -> Instant 500L } // several writes share a millisecond (one Intent can carry many Write edits)
    let mem = FileMemory.create dir clk

    for w in [ "alpha"; "beta"; "gamma"; "delta" ] do
        (mem.commit 500L (Upsert(None, [ Text w ], None))).Wait()

    let ids =
        (mem.readAll ()).Result |> List.map (fun i -> let (MemoryId id) = i.id in id)

    Expect.equal ids (List.sort ids) "should be equal" // same-ms items come back in deterministic id order, not fs-enumeration order

let ``FileMemory remember then readAll returns the written item — the full memory set`` () =
    let dir = tmpDir ()
    let mem = FileMemory.create dir clock
    (mem.commit 1000L (Upsert(None, [ Text "I noticed the rain." ], None))).Wait()
    let all = (mem.readAll ()).Result
    Expect.equal (List.length all) 1 "should be equal"
    Expect.equal (Format.partsText all.[0].content) "I noticed the rain." "should be equal"

let ``FileMemory live view follows the semantic commit even when its file projection fails`` () =
    let dir = tmpDir ()
    let mem = FileMemory.create dir clock
    Directory.CreateDirectory(Path.Combine(dir, "memory", "blocked.md")) |> ignore

    Expect.throws
        (fun () ->
            mem.commit 777L (Upsert(Some(MemoryId "blocked"), [ Text "committed fact" ], None))
            |> _.GetAwaiter().GetResult())
        "projection failure is surfaced"

    let item = mem.readAll().Result |> List.exactlyOne
    Expect.equal (Format.partsText item.content) "committed fact" "live memory still reflects semantic authority"
    Expect.equal item.createdAt (Instant 777L) "the terminal event timestamp is authoritative"

let ``FileMemory readAll returns items oldest-first by createdAt`` () =
    let dir = tmpDir ()
    let t = ref 0L
    let mem = FileMemory.create dir (clockRef t)
    t.Value <- 300L
    (mem.commit 300L (Upsert(None, [ Text "third" ], None))).Wait()
    t.Value <- 100L
    (mem.commit 100L (Upsert(None, [ Text "first" ], None))).Wait()
    t.Value <- 200L
    (mem.commit 200L (Upsert(None, [ Text "second" ], None))).Wait()

    let contents =
        (mem.readAll ()).Result |> List.map (fun i -> Format.partsText i.content)

    Expect.equal contents [ "first"; "second"; "third" ] "should be equal"

let ``FileMemory Retire removes an item from the active set (the ledger keeps the history)`` () =
    let dir = tmpDir ()
    let mem = FileMemory.create dir clock
    (mem.commit 1000L (Upsert(None, [ Text "keep me" ], None))).Wait()
    (mem.commit 1000L (Upsert(None, [ Text "retire me" ], None))).Wait()
    let all = (mem.readAll ()).Result

    let retireId =
        (all |> List.find (fun i -> Format.partsText i.content = "retire me")).id

    (mem.commit 1000L (Retire retireId)).Wait()

    let after =
        (mem.readAll ()).Result |> List.map (fun i -> Format.partsText i.content)

    Expect.equal after [ "keep me" ] "should be equal"

let ``FileMemory does NOT evict — it is lossless; the runtime never deletes what was not retired`` () =
    let dir = tmpDir ()
    let mem = FileMemory.create dir clock

    for i in 1..200 do
        (mem.commit 1000L (Upsert(None, [ Text(sprintf "memory %d" i) ], None))).Wait()

    Expect.equal (List.length (mem.readAll ()).Result) 200 "should be equal" // all 200 kept — no cap, no forgetting bound

let ``FileMemory readAll skips a corrupt file — one bad memory never blinds the model to the rest`` () =
    let dir = tmpDir ()
    let mem = FileMemory.create dir clock
    (mem.commit 1000L (Upsert(None, [ Text "a good memory" ], None))).Wait()
    File.WriteAllText(Path.Combine(dir, "memory", "garbage.md"), "not a valid item, no fences here")
    let all = (mem.readAll ()).Result
    Expect.equal (List.length all) 1 "should be equal"
    Expect.equal (Format.partsText all.[0].content) "a good memory" "should be equal"

let ``FileMemory commit is idempotent by content — an identical write is a no-op (at-least-once safe)`` () =
    let dir = tmpDir ()
    let t = ref 100L
    let mem = FileMemory.create dir (clockRef t)
    (mem.commit 100L (Upsert(None, [ Text "the same note" ], None))).Wait()
    t.Value <- 200L
    (mem.commit 200L (Upsert(None, [ Text "the same note" ], None))).Wait() // a redrive of the identical write, later
    let all = (mem.readAll ()).Result
    Expect.equal (List.length all) 1 "should be equal" // kept once — never duplicated by a redrive
    Expect.equal all.[0].createdAt (Instant 100L) "should be equal" // the no-op truly skipped the rewrite — original timestamp preserved

let ``FileMemory commit includes image mediaType in the content-addressed id`` () =
    let dir = tmpDir ()
    let mem = FileMemory.create dir clock

    (mem.commit
        1000L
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
        1000L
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
        match FileMemory.parseEditOf tool args with
        | Some(Ok edit) -> edit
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
        alpha.createdAt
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
    (mem.commit 100L (Upsert(None, [ Text "my recoverable memory" ], None))).Wait()
    let memFile = (Directory.GetFiles(Path.Combine(dir, "memory"), "*.md")).[0]
    File.WriteAllText(memFile, "corrupt — no fences") // the recoverable one (has a ledger source)
    File.WriteAllText(Path.Combine(dir, "memory", "orphan.md"), "corrupt — no fences") // no ledger source

    let events =
        memorySucceeded 90L 1 "remember" "{\"content\":\"my recoverable memory\"}" 100L

    let repaired, unrecoverable = FileMemory.reconcile dir emptyGenesis events
    Expect.equal (List.length repaired) 1 "the ledger-sourced file is repaired"

    Expect.stringContains
        (String.concat "," unrecoverable)
        "orphan.md"
        "the no-ledger-source corrupt file is reported, never silently dropped"

    let all = (mem.readAll ()).Result
    Expect.equal (List.length all) 1 "the repaired memory is readable again (orphan still skipped)"
    Expect.equal (Format.partsText all.[0].content) "my recoverable memory" "repaired content matches the ledger"

let ``FileMemory.reconcile repairs a parseable but drifted current item from the ledger`` () =
    let dir = tmpDir ()
    let mem = FileMemory.create dir (clockRef (ref 100L))
    (mem.commit 100L (Upsert(None, [ Text "ledger truth" ], None))).Wait()
    let memFile = (Directory.GetFiles(Path.Combine(dir, "memory"), "*.md")).[0]
    let original = FileMemory.ofMarkdown (File.ReadAllText memFile)

    let drifted =
        { original with
            content = [ Text "tampered but parseable" ] }

    File.WriteAllText(memFile, FileMemory.toMarkdown drifted)
    let events = memorySucceeded 90L 1 "remember" "{\"content\":\"ledger truth\"}" 100L
    let repaired, _ = FileMemory.reconcile dir emptyGenesis events

    Expect.equal
        (List.length repaired)
        1
        "a parseable item that disagrees with the ledger is repaired, not kept as current"

    Expect.equal
        (Format.partsText (mem.readAll ()).Result.[0].content)
        "ledger truth"
        "the ledger-authored content is current again"

let ``FileMemory.reconcile repairs a parseable current item whose timestamp drifted from the ledger`` () =
    let dir = tmpDir ()
    let mem = FileMemory.create dir (clockRef (ref 100L))
    (mem.commit 100L (Upsert(None, [ Text "ledger time" ], None))).Wait()
    let memFile = (Directory.GetFiles(Path.Combine(dir, "memory"), "*.md")).[0]
    let original = FileMemory.ofMarkdown (File.ReadAllText memFile)

    let drifted =
        { original with
            createdAt = Instant 999L }

    File.WriteAllText(memFile, FileMemory.toMarkdown drifted)
    let events = memorySucceeded 90L 1 "remember" "{\"content\":\"ledger time\"}" 100L
    let repaired, _ = FileMemory.reconcile dir emptyGenesis events

    Expect.equal
        (List.length repaired)
        1
        "a timestamp drift changes recall ordering/time filters, so it is repaired too"

    Expect.equal (mem.readAll ()).Result.[0].createdAt (Instant 100L) "the ledger commit timestamp is restored"

let ``FileMemory.reconcile removes a parseable ledger-orphan from the current memory set`` () =
    let dir = tmpDir ()
    let mem = FileMemory.create dir (clockRef (ref 100L))
    (mem.commit 100L (Upsert(None, [ Text "retired truth" ], None))).Wait()
    let memFile = (Directory.GetFiles(Path.Combine(dir, "memory"), "*.md")).[0]
    let item = FileMemory.ofMarkdown (File.ReadAllText memFile)
    (mem.commit 200L (Retire item.id)).Wait()
    File.WriteAllText(memFile, FileMemory.toMarkdown item)
    let (MemoryId id) = item.id

    let events =
        [ yield! memorySucceeded 90L 1 "remember" "{\"content\":\"retired truth\"}" 100L
          yield! memorySucceeded 190L 2 "retire" (sprintf "{\"id\":\"%s\"}" id) 200L ]

    let _, unreconciled = FileMemory.reconcile dir emptyGenesis events

    Expect.stringContains
        (String.concat "," unreconciled)
        (Path.GetFileName memFile)
        "a parseable file with no current ledger source is reported"

    Expect.isEmpty (mem.readAll ()).Result "the orphan is not kept as current memory after boot reconcile"

let ``FileMemory.reconcile keeps the parseable genesis-seeded profile before any successful profile edit`` () =
    let dir = tmpDir ()
    let _, unreconciled = FileMemory.reconcile dir (profileGenesis "seeded profile") []

    Expect.isEmpty
        unreconciled
        "the reserved seed profile is current even before the model has updated it into the ledger"

    Expect.equal (FileMemory.readPinned dir) [ Text "seeded profile" ] "the seeded profile remains furnished"

let ``FileMemory.reconcile keeps a parseable profile entry before any successful profile edit`` () =
    let dir = tmpDir ()
    Directory.CreateDirectory(Path.Combine(dir, "memory")) |> ignore

    let current =
        { id = FileMemory.profileId
          content = [ Text "current profile" ]
          createdAt = Instant 100L
          pinned = true }

    File.WriteAllText(Path.Combine(dir, "memory", "profile.md"), FileMemory.toMarkdown current)
    let _, unreconciled = FileMemory.reconcile dir (profileGenesis "current profile") []
    Expect.isEmpty unreconciled "before a successful profile edit, the current profile file is already current"
    Expect.equal (FileMemory.readPinned dir) [ Text "current profile" ] "the profile remains furnished"

let ``FileMemory.reconcile removes a stale profile once the ledger retired profile`` () =
    let dir = tmpDir ()
    FileMemory.reconcile dir (profileGenesis "seeded profile") [] |> ignore
    let events = memorySucceeded 190L 1 "retire" "{\"id\":\"profile\"}" 200L

    let _, unreconciled =
        FileMemory.reconcile dir (profileGenesis "seeded profile") events

    Expect.stringContains
        (String.concat "," unreconciled)
        "profile.md"
        "a profile retired in the ledger is not protected by the pre-edit current-profile rule"

    Expect.equal (FileMemory.readPinned dir) [] "the retired profile is no longer furnished as current"

let ``FileMemory.reconcile ignores a refused profile update and preserves the seeded profile`` () =
    let dir = tmpDir ()
    FileMemory.reconcile dir (profileGenesis "seeded profile") [] |> ignore

    let events =
        [ semanticRecord 1L 200L (Reply [ memoryCall "remember" "{\"id\":\"profile\",\"content\":\"failed rewrite\"}" ])
          semanticRecord 2L 250L (ToolResolved(testCallId 1, ToolOutcome.refused "io_failed" "disk failed")) ]

    let _, unreconciled =
        FileMemory.reconcile dir (profileGenesis "seeded profile") events

    Expect.isEmpty unreconciled "a refused profile edit is not a ledger-authored current profile"

    Expect.equal
        (FileMemory.readPinned dir)
        [ Text "seeded profile" ]
        "the current profile remains furnished until a successful profile edit"

let ``FileMemory.reconcile rebuilds a MISSING (deleted) file from the ledger, not only a corrupt one`` () =
    let dir = tmpDir ()
    let mem = FileMemory.create dir (clockRef (ref 100L))
    (mem.commit 100L (Upsert(None, [ Text "a deleted memory" ], None))).Wait()
    File.Delete((Directory.GetFiles(Path.Combine(dir, "memory"), "*.md")).[0]) // out-of-band deletion (not corruption)

    Expect.equal
        (List.length (mem.readAll ()).Result)
        1
        "projection deletion cannot override the live ledger-derived memory view"

    let events =
        memorySucceeded 90L 1 "remember" "{\"content\":\"a deleted memory\"}" 100L

    let repaired, _ = FileMemory.reconcile dir emptyGenesis events

    Expect.equal
        (List.length repaired)
        1
        "the deleted file is rebuilt from the ledger (a lost current item, not only a corrupt one)"

    Expect.equal (Format.partsText (mem.readAll ()).Result.[0].content) "a deleted memory" "the memory is back"

let ``readPinned surfaces a corrupt profile as a notice, not silent-empty; an absent profile is honestly empty`` () =
    let dir = tmpDir ()
    Directory.CreateDirectory(Path.Combine(dir, "memory")) |> ignore
    File.WriteAllText(Path.Combine(dir, "memory", "profile.md"), "corrupt — no fences")
    let p = FileMemory.readPinned dir
    Expect.isNonEmpty p "a present-but-corrupt profile is not silent-empty"

    Expect.stringContains
        (Format.partsText p)
        "unreadable"
        "it reads as a corruption notice (distinguishable from absent)"

    Expect.isEmpty (FileMemory.readPinned (tmpDir ())) "an absent profile is honestly empty"

let ``readPinned furnishes every pinned entry — profile bare, others with their bracketed id`` () =
    let dir = tmpDir ()
    let t = ref 100L
    let mem = FileMemory.create dir (clockRef t)
    (mem.commit 100L (Upsert(Some FileMemory.profileId, [ Text "the self-entry" ], Some true))).Wait()
    t.Value <- 200L
    (mem.commit 200L (Upsert(Some(MemoryId "goals"), [ Text "ship the runtime" ], Some true))).Wait()
    t.Value <- 300L
    (mem.commit 300L (Upsert(None, [ Text "unpinned fact" ], None))).Wait()
    let text = Format.partsText (FileMemory.readPinned dir)
    Expect.stringContains text "the self-entry" "profile content furnished, bare"
    Expect.stringContains text "[goals]" "a pinned entry carries its bracketed id"
    Expect.stringContains text "ship the runtime" "pinned content furnished"
    Expect.isFalse (text.Contains "unpinned fact") "unpinned entries stay out of the frame"

let ``remember with an id upserts in place; an omitted pin preserves the entry's pin`` () =
    let dir = tmpDir ()
    let t = ref 100L
    let mem = FileMemory.create dir (clockRef t)
    (mem.commit 100L (Upsert(Some(MemoryId "goals"), [ Text "v1" ], Some true))).Wait()
    t.Value <- 200L
    (mem.commit 200L (Upsert(Some(MemoryId "goals"), [ Text "v2" ], None))).Wait() // an update that omits pin
    let all = (mem.readAll ()).Result
    Expect.equal (List.length all) 1 "superseded in place, never duplicated"
    Expect.equal (Format.partsText all.[0].content) "v2" "latest content wins"
    Expect.isTrue all.[0].pinned "the pin survives an update that omits it"

// ================= FileMemory: the profile (reserved, named, superseded in place) =================

let ``a pinned profile Set writes then supersedes the single named entry in place — one entry, latest content`` () =
    let dir = tmpDir ()
    let t = ref 100L
    let mem = FileMemory.create dir (clockRef t)
    (mem.commit 100L (Upsert(Some FileMemory.profileId, [ Text "I am just waking." ], Some true))).Wait()
    t.Value <- 200L

    (mem.commit
        200L
        (Upsert(Some FileMemory.profileId, [ Text "I am Galatea, and I choose my own becoming." ], Some true)))
        .Wait()

    let all = (mem.readAll ()).Result
    Expect.equal (List.length all) 1 "should be equal" // never duplicated — one reserved entry, superseded in place
    Expect.equal (Format.partsText all.[0].content) "I am Galatea, and I choose my own becoming." "should be equal" // latest content wins
    Expect.equal all.[0].createdAt (Instant 200L) "should be equal" // createdAt re-stamped when the content changed

let ``an identical profile Set is idempotent — a redrive does not re-stamp createdAt`` () =
    let dir = tmpDir ()
    let t = ref 100L
    let mem = FileMemory.create dir (clockRef t)
    (mem.commit 100L (Upsert(Some FileMemory.profileId, [ Text "current profile" ], Some true))).Wait()
    t.Value <- 200L
    (mem.commit 200L (Upsert(Some FileMemory.profileId, [ Text "current profile" ], Some true))).Wait() // a redrive of the identical profile
    let all = (mem.readAll ()).Result
    Expect.equal (List.length all) 1 "should be equal"
    Expect.equal all.[0].createdAt (Instant 100L) "should be equal" // the no-op truly skipped the rewrite — original timestamp preserved

let ``readPinned returns the pinned profile entry, [] when nothing is pinned`` () =
    let dir = tmpDir ()
    let mem = FileMemory.create dir clock
    Expect.equal (FileMemory.readPinned dir) [] "should be equal" // absent → honestly empty
    (mem.commit 1000L (Upsert(Some FileMemory.profileId, [ Text "I belong to no one." ], Some true))).Wait()
    Expect.equal (FileMemory.readPinned dir) [ Text "I belong to no one." ] "should be equal"

let ``profile id is pinned by invariant, not by a mutable frontmatter flag`` () =
    let dir = tmpDir ()
    Directory.CreateDirectory(Path.Combine(dir, "memory")) |> ignore

    File.WriteAllText(
        Path.Combine(dir, "memory", "profile.md"),
        "---\nid: profile\ncreatedAt: 100\npinned: false\n---\ncurrent profile"
    )

    Expect.equal
        (FileMemory.readPinned dir)
        [ Text "current profile" ]
        "profile is the standing self-entry whenever it exists"

let ``FileMemory refuses unsafe explicit ids before they can become projection paths`` () =
    let dir = tmpDir ()
    let mem = FileMemory.create dir clock

    Expect.throws
        (fun () ->
            (mem.commit 1000L (Upsert(Some(MemoryId "../outside"), [ Text "escape" ], Some true)))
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
                    ``FileMemory ofMarkdown ignores unknown frontmatter fields, content intact`` ]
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
                    "FileMemory readAll returns items oldest-first by createdAt"
                    ``FileMemory readAll returns items oldest-first by createdAt``
                testCase
                    "FileMemory Retire removes an item from the active set (the ledger keeps the history)"
                    ``FileMemory Retire removes an item from the active set (the ledger keeps the history)``
                testCase
                    "FileMemory does NOT evict — it is lossless; the runtime never deletes what was not retired"
                    ``FileMemory does NOT evict — it is lossless; the runtime never deletes what was not retired``
                testCase
                    "FileMemory readAll skips a corrupt file — one bad memory never blinds the model to the rest"
                    ``FileMemory readAll skips a corrupt file — one bad memory never blinds the model to the rest``
                testCase
                    "FileMemory commit is idempotent by content — an identical write is a no-op (at-least-once safe)"
                    ``FileMemory commit is idempotent by content — an identical write is a no-op (at-least-once safe)``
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
                    "FileMemory.foldEdits ignores invalid memory tool attempts because they are not formed edits"
                    ``FileMemory.foldEdits ignores invalid memory tool attempts because they are not formed edits``
                testCase
                    "FileMemory.reconcile repairs an unreadable file from the ledger; a no-ledger-source corrupt file is reported"
                    ``FileMemory.reconcile repairs an unreadable file from the ledger; a no-ledger-source corrupt file is reported``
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
                    "readPinned surfaces a corrupt profile as a notice, not silent-empty; an absent profile is honestly empty"
                    ``readPinned surfaces a corrupt profile as a notice, not silent-empty; an absent profile is honestly empty``
                testCase
                    "readPinned furnishes every pinned entry — profile bare, others with their bracketed id"
                    ``readPinned furnishes every pinned entry — profile bare, others with their bracketed id``
                testCase
                    "remember with an id upserts in place; an omitted pin preserves the entry's pin"
                    ``remember with an id upserts in place; an omitted pin preserves the entry's pin``
                testCase
                    "a pinned profile Set writes then supersedes the single named entry in place — one entry, latest content"
                    ``a pinned profile Set writes then supersedes the single named entry in place — one entry, latest content``
                testCase
                    "an identical profile Set is idempotent — a redrive does not re-stamp createdAt"
                    ``an identical profile Set is idempotent — a redrive does not re-stamp createdAt``
                testCase
                    "readPinned returns the pinned profile entry, [] when nothing is pinned"
                    ``readPinned returns the pinned profile entry, [] when nothing is pinned``
                testCase
                    "profile id is pinned by invariant, not by a mutable frontmatter flag"
                    ``profile id is pinned by invariant, not by a mutable frontmatter flag``
                testCase
                    "FileMemory refuses unsafe explicit ids before they can become projection paths"
                    ``FileMemory refuses unsafe explicit ids before they can become projection paths`` ] ]
