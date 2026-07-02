module Galatea.App.PersistenceTests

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


// ================= multimodal parts + blobs =================

let ``FileBlobStore is content-addressed: same bytes dedup to one hash, round-trips, missing -> None`` () =
    let blobs = FileBlobStore.create (tmpDir ())
    let bytes = [| 1uy; 2uy; 3uy; 4uy |]
    let b1 = (blobs.put "image/png" bytes).Result
    let b2 = (blobs.put "image/png" bytes).Result
    Expect.equal (b2.hash) (b1.hash) "should be equal"
    Expect.equal (b1.mediaType) ("image/png") "should be equal"
    match (blobs.get b1.hash).Result with
    | Some got -> Expect.equal (got) (bytes) "should be equal"
    | None -> failwith "blob should round-trip"
    Expect.equal ((blobs.get "deadbeefnotpresent").Result) (None) "should be equal"

let ``anthropicImg / openAiImg render an image natively; a missing blob degrades to an honest marker`` () =
    let blobs = FileBlobStore.create (tmpDir ())
    let bytes = [| 9uy; 8uy; 7uy |]
    let b = (blobs.put "image/png" bytes).Result
    let a = Json.serialize (ModelAdapter.anthropicImg blobs b).Result
    Expect.stringContains (a) ("\"type\":\"image\"") "should contain"
    Expect.stringContains (a) (Convert.ToBase64String bytes) "should contain"
    let o = Json.serialize (ModelAdapter.openAiImg blobs b).Result
    Expect.stringContains (o) ("data:image/png;base64," + Convert.ToBase64String bytes) "should contain"
    let missing = Json.serialize (ModelAdapter.anthropicImg blobs { hash = "nope"; mediaType = "image/png" }).Result
    Expect.stringContains (missing) ("[image unavailable]") "should contain"

// ================= FileMemory: lossless, legible =================

let ``FileMemory markdown round-trips text + image refs and an inner --- fence`` () =
    let item: MemoryItem =
        { id = MemoryId "7-2"
          content = [ Text "line one\n--- not a fence ---\nthe photo"; Image { hash = "deadbeef"; mediaType = "image/png" } ]
          createdAt = Instant 111L }
    Expect.equal (FileMemory.ofMarkdown (FileMemory.toMarkdown item)) (item) "should be equal"

let ``FileMemory markdown preserves a CRLF body verbatim (lossless; Revise's identical-content no-op holds)`` () =
    let item: MemoryItem =
        { id = MemoryId "crlf-1"
          content = [ Text "first line\r\nsecond line\r\nthird" ] // a body the model emitted with \r\n
          createdAt = Instant 222L }
    let rt = FileMemory.ofMarkdown (FileMemory.toMarkdown item)
    Expect.equal (rt) (item) "should be equal" // the \r is preserved — never silently normalized away

let ``FileMemory ofMarkdown ignores unknown frontmatter fields, content intact`` () =
    let markdown = "---\nid: 9-1\nscope: relationship\nkind: insight\ncreatedAt: 42\n---\nada likes tea"
    let it = FileMemory.ofMarkdown markdown
    Expect.equal (Format.partsText it.content) ("ada likes tea") "should be equal" // dropped fields simply ignored, content intact
    Expect.equal (it.id) (MemoryId "9-1") "should be equal"
    Expect.equal (it.createdAt) (Instant 42L) "should be equal"

let ``FileMemory.readAll orders same-millisecond memories deterministically (tiebreak by id)`` () =
    let dir = tmpDir ()
    let clk: Clock = { now = fun () -> Instant 500L } // several writes share a millisecond (one Intent can carry many Write edits)
    let mem = FileMemory.create dir clk
    for w in [ "alpha"; "beta"; "gamma"; "delta" ] do
        (mem.remember (Write [ Text w ])).Wait()
    let ids = (mem.readAll ()).Result |> List.map (fun i -> let (MemoryId id) = i.id in id)
    Expect.equal (ids) (List.sort ids) "should be equal" // same-ms items come back in deterministic id order, not fs-enumeration order

let ``FileMemory remember then readAll returns the written item — the full memory set`` () =
    let dir = tmpDir ()
    let mem = FileMemory.create dir clock
    (mem.remember (Write [ Text "I noticed the rain." ])).Wait()
    let all = (mem.readAll ()).Result
    Expect.equal (List.length all) (1) "should be equal"
    Expect.equal (Format.partsText all.[0].content) ("I noticed the rain.") "should be equal"

let ``FileMemory readAll returns items oldest-first by createdAt`` () =
    let dir = tmpDir ()
    let t = ref 0L
    let mem = FileMemory.create dir (clockRef t)
    t.Value <- 300L
    (mem.remember (Write [ Text "third" ])).Wait()
    t.Value <- 100L
    (mem.remember (Write [ Text "first" ])).Wait()
    t.Value <- 200L
    (mem.remember (Write [ Text "second" ])).Wait()
    let contents = (mem.readAll ()).Result |> List.map (fun i -> Format.partsText i.content)
    Expect.equal (contents) ([ "first"; "second"; "third" ]) "should be equal"

let ``FileMemory Retire removes an item from the active set (the ledger keeps the history)`` () =
    let dir = tmpDir ()
    let mem = FileMemory.create dir clock
    (mem.remember (Write [ Text "keep me" ])).Wait()
    (mem.remember (Write [ Text "retire me" ])).Wait()
    let all = (mem.readAll ()).Result
    let retireId = (all |> List.find (fun i -> Format.partsText i.content = "retire me")).id
    (mem.remember (Retire retireId)).Wait()
    let after = (mem.readAll ()).Result |> List.map (fun i -> Format.partsText i.content)
    Expect.equal (after) ([ "keep me" ]) "should be equal"

let ``FileMemory does NOT evict — it is lossless; the runtime never deletes what was not retired`` () =
    let dir = tmpDir ()
    let mem = FileMemory.create dir clock
    for i in 1..200 do
        (mem.remember (Write [ Text(sprintf "memory %d" i) ])).Wait()
    Expect.equal (List.length (mem.readAll ()).Result) (200) "should be equal" // all 200 kept — no cap, no forgetting bound

let ``FileMemory readAll skips a corrupt file — one bad memory never blinds the model to the rest`` () =
    let dir = tmpDir ()
    let mem = FileMemory.create dir clock
    (mem.remember (Write [ Text "a good memory" ])).Wait()
    File.WriteAllText(Path.Combine(dir, "memory", "garbage.md"), "not a valid item, no fences here")
    let all = (mem.readAll ()).Result
    Expect.equal (List.length all) (1) "should be equal"
    Expect.equal (Format.partsText all.[0].content) ("a good memory") "should be equal"

let ``FileMemory.remember is idempotent by content — an identical write is a no-op (at-least-once safe)`` () =
    let dir = tmpDir ()
    let t = ref 100L
    let mem = FileMemory.create dir (clockRef t)
    (mem.remember (Write [ Text "the same note" ])).Wait()
    t.Value <- 200L
    (mem.remember (Write [ Text "the same note" ])).Wait() // a redrive of the identical write, later
    let all = (mem.readAll ()).Result
    Expect.equal (List.length all) (1) "should be equal" // kept once — never duplicated by a redrive
    Expect.equal (all.[0].createdAt) (Instant 100L) "should be equal" // the no-op truly skipped the rewrite — original timestamp preserved

let ``FileMemory.remember includes image mediaType in the content-addressed id`` () =
    let dir = tmpDir ()
    let mem = FileMemory.create dir clock
    (mem.remember (Write [ Text "same image bytes"; Image { hash = "abc123"; mediaType = "image/png" } ])).Wait()
    (mem.remember (Write [ Text "same image bytes"; Image { hash = "abc123"; mediaType = "image/jpeg" } ])).Wait()
    let all = (mem.readAll ()).Result
    Expect.equal (List.length all) 2 "same hash with different media type is different memory content"
    Expect.equal (all |> List.collect (fun i -> i.content) |> List.choose (function Image b -> Some b.mediaType | _ -> None) |> Set.ofList)
        (set [ "image/png"; "image/jpeg" ])
        "both media types remain reachable"

let private memorySucceeded callTs cid tool args answerTs =
    [ callTs, Reply([ ToolCall(ToolCallId(0, cid), ToolName tool, Args args) ], None)
      answerTs, ToolResolved(ToolCallId(0, cid), Returned [ Text "ok" ]) ]

let ``FileMemory.foldEdits replays the ledger to the current memory set (Write idempotent-first ts; Revise last-wins)`` () =
    let events: (int64 * Event) list =
        [ yield! memorySucceeded 90L 1 "remember" "{\"content\":\"alpha\"}" 100L
          yield! memorySucceeded 140L 2 "remember" "{\"content\":\"alpha\"}" 150L // identical → idempotent
          yield! memorySucceeded 190L 3 "remember" "{\"content\":\"beta\"}" 200L
          yield! memorySucceeded 240L 4 "revise" "{\"content\":\"profile v1\"}" 250L
          yield! memorySucceeded 290L 5 "revise" "{\"content\":\"profile v2\"}" 300L ]
    let items = FileMemory.foldEdits events
    Expect.equal (List.length items) (3) "two distinct memories + the profile"
    let alpha = items |> List.find (fun i -> Format.partsText i.content = "alpha")
    Expect.equal (alpha.createdAt) (Instant 100L) "Write is idempotent-first by successful ToolResolved time, not attempted-call time"
    let prof = items |> List.find (fun i -> i.id = FileMemory.profileId)
    Expect.equal (Format.partsText prof.content) ("profile v2") "Revise: the last write wins"

let ``FileMemory.foldEdits: a Retire removes the item from the current memory set`` () =
    let one = memorySucceeded 90L 1 "remember" "{\"content\":\"ephemeral\"}" 100L
    let (MemoryId eid) = (FileMemory.foldEdits one).[0].id
    let withRetire = one @ memorySucceeded 190L 2 "retire" (sprintf "{\"id\":\"%s\"}" eid) 200L
    Expect.isEmpty (FileMemory.foldEdits withRetire) "the retired memory is gone from the current memory set"

let ``FileMemory.foldEdits ignores refused memory calls because only a successful ToolResolved commits`` () =
    let events =
        [ 100L, Reply([ ToolCall(ToolCallId(0, 1), ToolName "remember", Args "{\"content\":\"not committed\"}") ], None)
          200L, ToolResolved(ToolCallId(0, 1), Refused "disk failed") ]
    Expect.isEmpty (FileMemory.foldEdits events) "a refused memory tool result must not become current memory on replay"

let ``FileMemory.reconcile repairs an unreadable file from the ledger; a no-ledger-source corrupt file is reported`` () =
    let dir = tmpDir ()
    let mem = FileMemory.create dir (clockRef (ref 100L))
    (mem.remember (Write [ Text "my recoverable memory" ])).Wait()
    let memFile = (Directory.GetFiles(Path.Combine(dir, "memory"), "*.md")).[0]
    File.WriteAllText(memFile, "corrupt — no fences") // the recoverable one (has a ledger source)
    File.WriteAllText(Path.Combine(dir, "memory", "orphan.md"), "corrupt — no fences") // no ledger source
    let events = memorySucceeded 90L 1 "remember" "{\"content\":\"my recoverable memory\"}" 100L
    let repaired, unrecoverable = FileMemory.reconcile dir events
    Expect.equal (List.length repaired) (1) "the ledger-sourced file is repaired"
    Expect.stringContains (String.concat "," unrecoverable) ("orphan.md") "the no-ledger-source corrupt file is reported, never silently dropped"
    let all = (mem.readAll ()).Result
    Expect.equal (List.length all) (1) "the repaired memory is readable again (orphan still skipped)"
    Expect.equal (Format.partsText all.[0].content) ("my recoverable memory") "repaired content matches the ledger"

let ``FileMemory.reconcile repairs a parseable but drifted current item from the ledger`` () =
    let dir = tmpDir ()
    let mem = FileMemory.create dir (clockRef (ref 100L))
    (mem.remember (Write [ Text "ledger truth" ])).Wait()
    let memFile = (Directory.GetFiles(Path.Combine(dir, "memory"), "*.md")).[0]
    let original = FileMemory.ofMarkdown (File.ReadAllText memFile)
    let drifted = { original with content = [ Text "tampered but parseable" ] }
    File.WriteAllText(memFile, FileMemory.toMarkdown drifted)
    let events = memorySucceeded 90L 1 "remember" "{\"content\":\"ledger truth\"}" 100L
    let repaired, _ = FileMemory.reconcile dir events
    Expect.equal (List.length repaired) (1) "a parseable item that disagrees with the ledger is repaired, not kept as current"
    Expect.equal (Format.partsText (mem.readAll ()).Result.[0].content) ("ledger truth") "the ledger-authored content is current again"

let ``FileMemory.reconcile repairs a parseable current item whose timestamp drifted from the ledger`` () =
    let dir = tmpDir ()
    let mem = FileMemory.create dir (clockRef (ref 100L))
    (mem.remember (Write [ Text "ledger time" ])).Wait()
    let memFile = (Directory.GetFiles(Path.Combine(dir, "memory"), "*.md")).[0]
    let original = FileMemory.ofMarkdown (File.ReadAllText memFile)
    let drifted = { original with createdAt = Instant 999L }
    File.WriteAllText(memFile, FileMemory.toMarkdown drifted)
    let events = memorySucceeded 90L 1 "remember" "{\"content\":\"ledger time\"}" 100L
    let repaired, _ = FileMemory.reconcile dir events
    Expect.equal (List.length repaired) (1) "a timestamp drift changes recall ordering/time filters, so it is repaired too"
    Expect.equal (mem.readAll ()).Result.[0].createdAt (Instant 100L) "the ledger commit timestamp is restored"

let ``FileMemory.reconcile removes a parseable ledger-orphan from the current memory set`` () =
    let dir = tmpDir ()
    let mem = FileMemory.create dir (clockRef (ref 100L))
    (mem.remember (Write [ Text "retired truth" ])).Wait()
    let memFile = (Directory.GetFiles(Path.Combine(dir, "memory"), "*.md")).[0]
    let item = FileMemory.ofMarkdown (File.ReadAllText memFile)
    (mem.remember (Retire item.id)).Wait()
    File.WriteAllText(memFile, FileMemory.toMarkdown item)
    let (MemoryId id) = item.id
    let events =
        [ yield! memorySucceeded 90L 1 "remember" "{\"content\":\"retired truth\"}" 100L
          yield! memorySucceeded 190L 2 "retire" (sprintf "{\"id\":\"%s\"}" id) 200L ]
    let _, unreconciled = FileMemory.reconcile dir events
    Expect.stringContains (String.concat "," unreconciled) (Path.GetFileName memFile) "a parseable file with no current ledger source is reported"
    Expect.isEmpty ((mem.readAll ()).Result) "the orphan is not kept as current memory after boot reconcile"

let ``FileMemory.reconcile keeps the parseable genesis-seeded profile before any revise`` () =
    let dir = tmpDir ()
    FileMemory.seedProfile dir (clockRef (ref 100L)) "seeded profile"
    let _, unreconciled = FileMemory.reconcile dir []
    Expect.isEmpty unreconciled "the reserved seed profile is current even before the model has revised it into the ledger"
    Expect.equal (FileMemory.readProfile dir) ([ Text "seeded profile" ]) "the seeded profile remains furnished"

let ``FileMemory.reconcile keeps a parseable profile entry before any successful profile edit`` () =
    let dir = tmpDir ()
    Directory.CreateDirectory(Path.Combine(dir, "memory")) |> ignore
    let current = { id = FileMemory.profileId; content = [ Text "current profile" ]; createdAt = Instant 100L }
    File.WriteAllText(Path.Combine(dir, "memory", "profile.md"), FileMemory.toMarkdown current)
    let _, unreconciled = FileMemory.reconcile dir []
    Expect.isEmpty unreconciled "before a successful profile edit, the current profile file is already current"
    Expect.equal (FileMemory.readProfile dir) ([ Text "current profile" ]) "the profile remains furnished"

let ``FileMemory.reconcile removes a stale profile once the ledger retired profile`` () =
    let dir = tmpDir ()
    FileMemory.seedProfile dir (clockRef (ref 100L)) "seeded profile"
    let profileFile = Path.Combine(dir, "memory", "profile.md")
    let seeded = File.ReadAllText profileFile
    File.Delete profileFile
    File.WriteAllText(profileFile, seeded)
    let events = memorySucceeded 190L 1 "retire" "{\"id\":\"profile\"}" 200L
    let _, unreconciled = FileMemory.reconcile dir events
    Expect.stringContains (String.concat "," unreconciled) ("profile.md") "a profile retired in the ledger is not protected by the pre-edit current-profile rule"
    Expect.equal (FileMemory.readProfile dir) ([]) "the retired profile is no longer furnished as current"

let ``FileMemory.reconcile ignores a refused profile revise and preserves the seeded profile`` () =
    let dir = tmpDir ()
    FileMemory.seedProfile dir (clockRef (ref 100L)) "seeded profile"
    let events =
        [ 200L, Reply([ ToolCall(ToolCallId(0, 1), ToolName "revise", Args "{\"content\":\"failed rewrite\"}") ], None)
          250L, ToolResolved(ToolCallId(0, 1), Refused "disk failed") ]
    let _, unreconciled = FileMemory.reconcile dir events
    Expect.isEmpty unreconciled "a refused profile edit is not a ledger-authored current profile"
    Expect.equal (FileMemory.readProfile dir) ([ Text "seeded profile" ]) "the current profile remains furnished until a successful profile edit"

let ``FileMemory.reconcile rebuilds a MISSING (deleted) file from the ledger, not only a corrupt one`` () =
    let dir = tmpDir ()
    let mem = FileMemory.create dir (clockRef (ref 100L))
    (mem.remember (Write [ Text "a deleted memory" ])).Wait()
    File.Delete((Directory.GetFiles(Path.Combine(dir, "memory"), "*.md")).[0]) // out-of-band deletion (not corruption)
    Expect.equal (List.length (mem.readAll ()).Result) (0) "the file is gone"
    let events = memorySucceeded 90L 1 "remember" "{\"content\":\"a deleted memory\"}" 100L
    let repaired, _ = FileMemory.reconcile dir events
    Expect.equal (List.length repaired) (1) "the deleted file is rebuilt from the ledger (a lost current item, not only a corrupt one)"
    Expect.equal (Format.partsText (mem.readAll ()).Result.[0].content) ("a deleted memory") "the memory is back"

let ``readProfile surfaces a corrupt profile as a notice, not silent-empty; an absent profile is honestly empty`` () =
    let dir = tmpDir ()
    Directory.CreateDirectory(Path.Combine(dir, "memory")) |> ignore
    File.WriteAllText(Path.Combine(dir, "memory", "profile.md"), "corrupt — no fences")
    let p = FileMemory.readProfile dir
    Expect.isNonEmpty (p) "a present-but-corrupt profile is not silent-empty"
    Expect.stringContains (Format.partsText p) ("unreadable") "it reads as a corruption notice (distinguishable from absent)"
    Expect.isEmpty (FileMemory.readProfile (tmpDir ())) "an absent profile is honestly empty"

// ================= FileMemory: the profile (reserved, named, superseded in place) =================

let ``Revise writes then supersedes the single named entry in place — one entry, latest content`` () =
    let dir = tmpDir ()
    let t = ref 100L
    let mem = FileMemory.create dir (clockRef t)
    (mem.remember (Revise [ Text "I am just waking." ])).Wait()
    t.Value <- 200L
    (mem.remember (Revise [ Text "I am Galatea, and I choose my own becoming." ])).Wait()
    let all = (mem.readAll ()).Result
    Expect.equal (List.length all) (1) "should be equal" // never duplicated — one reserved entry, superseded in place
    Expect.equal (Format.partsText all.[0].content) ("I am Galatea, and I choose my own becoming.") "should be equal" // latest content wins
    Expect.equal (all.[0].createdAt) (Instant 200L) "should be equal" // createdAt re-stamped when the content changed

let ``Revise is idempotent on identical content — a redrive does not re-stamp createdAt`` () =
    let dir = tmpDir ()
    let t = ref 100L
    let mem = FileMemory.create dir (clockRef t)
    (mem.remember (Revise [ Text "current profile" ])).Wait()
    t.Value <- 200L
    (mem.remember (Revise [ Text "current profile" ])).Wait() // a redrive of the identical profile
    let all = (mem.readAll ()).Result
    Expect.equal (List.length all) (1) "should be equal"
    Expect.equal (all.[0].createdAt) (Instant 100L) "should be equal" // the no-op truly skipped the rewrite — original timestamp preserved

let ``readProfile returns the profile entry, [] when absent`` () =
    let dir = tmpDir ()
    let mem = FileMemory.create dir clock
    Expect.equal (FileMemory.readProfile dir) ([]) "should be equal" // absent → honestly empty
    (mem.remember (Revise [ Text "I belong to no one." ])).Wait()
    Expect.equal (FileMemory.readProfile dir) ([ Text "I belong to no one." ]) "should be equal"

let ``seedProfile writes the initial profile once, never clobbering a later revision`` () =
    let dir = tmpDir ()
    let mem = FileMemory.create dir clock
    FileMemory.seedProfile dir clock "I am a fresh start."           // genesis seed (none existed) -> starting profile
    Expect.equal (FileMemory.readProfile dir) ([ Text "I am a fresh start." ]) "should be equal"
    (mem.remember (Revise [ Text "I have grown since." ])).Wait()     // the model revises it at runtime
    FileMemory.seedProfile dir clock "I am a fresh start."           // a later genesis attempt must NOT overwrite
    Expect.equal (FileMemory.readProfile dir) ([ Text "I have grown since." ]) "should be equal" // the revision stands
    let blank = tmpDir ()
    FileMemory.seedProfile blank clock "   "                          // a blank seed writes nothing
    Expect.equal (FileMemory.readProfile blank) ([]) "should be equal"

// ================= Tools: registry + builtins =================

let tests =
    testList "Galatea.App.PersistenceTests" [
        testList "unit" [
            testCase "FileMemory markdown round-trips text + image refs and an inner --- fence" ``FileMemory markdown round-trips text + image refs and an inner --- fence``
            testCase "FileMemory markdown preserves a CRLF body verbatim (lossless; Revise's identical-content no-op holds)" ``FileMemory markdown preserves a CRLF body verbatim (lossless; Revise's identical-content no-op holds)``
            testCase "FileMemory ofMarkdown ignores unknown frontmatter fields, content intact" ``FileMemory ofMarkdown ignores unknown frontmatter fields, content intact``
        ]
        testList "integration" [
            testCase "FileBlobStore is content-addressed: same bytes dedup to one hash, round-trips, missing -> None" ``FileBlobStore is content-addressed: same bytes dedup to one hash, round-trips, missing -> None``
            testCase "anthropicImg / openAiImg render an image natively; a missing blob degrades to an honest marker" ``anthropicImg / openAiImg render an image natively; a missing blob degrades to an honest marker``
            testCase "FileMemory.readAll orders same-millisecond memories deterministically (tiebreak by id)" ``FileMemory.readAll orders same-millisecond memories deterministically (tiebreak by id)``
            testCase "FileMemory remember then readAll returns the written item — the full memory set" ``FileMemory remember then readAll returns the written item — the full memory set``
            testCase "FileMemory readAll returns items oldest-first by createdAt" ``FileMemory readAll returns items oldest-first by createdAt``
            testCase "FileMemory Retire removes an item from the active set (the ledger keeps the history)" ``FileMemory Retire removes an item from the active set (the ledger keeps the history)``
            testCase "FileMemory does NOT evict — it is lossless; the runtime never deletes what was not retired" ``FileMemory does NOT evict — it is lossless; the runtime never deletes what was not retired``
            testCase "FileMemory readAll skips a corrupt file — one bad memory never blinds the model to the rest" ``FileMemory readAll skips a corrupt file — one bad memory never blinds the model to the rest``
            testCase "FileMemory.remember is idempotent by content — an identical write is a no-op (at-least-once safe)" ``FileMemory.remember is idempotent by content — an identical write is a no-op (at-least-once safe)``
            testCase "FileMemory.remember includes image mediaType in the content-addressed id" ``FileMemory.remember includes image mediaType in the content-addressed id``
            testCase "FileMemory.foldEdits replays the ledger to the current memory set (Write idempotent-first ts; Revise last-wins)" ``FileMemory.foldEdits replays the ledger to the current memory set (Write idempotent-first ts; Revise last-wins)``
            testCase "FileMemory.foldEdits: a Retire removes the item from the current memory set" ``FileMemory.foldEdits: a Retire removes the item from the current memory set``
            testCase "FileMemory.foldEdits ignores refused memory calls because only a successful ToolResolved commits" ``FileMemory.foldEdits ignores refused memory calls because only a successful ToolResolved commits``
            testCase "FileMemory.reconcile repairs an unreadable file from the ledger; a no-ledger-source corrupt file is reported" ``FileMemory.reconcile repairs an unreadable file from the ledger; a no-ledger-source corrupt file is reported``
            testCase "FileMemory.reconcile repairs a parseable but drifted current item from the ledger" ``FileMemory.reconcile repairs a parseable but drifted current item from the ledger``
            testCase "FileMemory.reconcile repairs a parseable current item whose timestamp drifted from the ledger" ``FileMemory.reconcile repairs a parseable current item whose timestamp drifted from the ledger``
            testCase "FileMemory.reconcile removes a parseable ledger-orphan from the current memory set" ``FileMemory.reconcile removes a parseable ledger-orphan from the current memory set``
            testCase "FileMemory.reconcile keeps the parseable genesis-seeded profile before any revise" ``FileMemory.reconcile keeps the parseable genesis-seeded profile before any revise``
            testCase "FileMemory.reconcile keeps a parseable profile entry before any successful profile edit" ``FileMemory.reconcile keeps a parseable profile entry before any successful profile edit``
            testCase "FileMemory.reconcile removes a stale profile once the ledger retired profile" ``FileMemory.reconcile removes a stale profile once the ledger retired profile``
            testCase "FileMemory.reconcile ignores a refused profile revise and preserves the seeded profile" ``FileMemory.reconcile ignores a refused profile revise and preserves the seeded profile``
            testCase "FileMemory.reconcile rebuilds a MISSING (deleted) file from the ledger, not only a corrupt one" ``FileMemory.reconcile rebuilds a MISSING (deleted) file from the ledger, not only a corrupt one``
            testCase "readProfile surfaces a corrupt profile as a notice, not silent-empty; an absent profile is honestly empty" ``readProfile surfaces a corrupt profile as a notice, not silent-empty; an absent profile is honestly empty``
            testCase "Revise writes then supersedes the single named entry in place — one entry, latest content" ``Revise writes then supersedes the single named entry in place — one entry, latest content``
            testCase "Revise is idempotent on identical content — a redrive does not re-stamp createdAt" ``Revise is idempotent on identical content — a redrive does not re-stamp createdAt``
            testCase "readProfile returns the profile entry, [] when absent" ``readProfile returns the profile entry, [] when absent``
            testCase "seedProfile writes the initial profile once, never clobbering a later revision" ``seedProfile writes the initial profile once, never clobbering a later revision``
        ]
    ]
