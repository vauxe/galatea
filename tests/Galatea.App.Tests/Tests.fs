module Galatea.App.Tests

open System
open System.IO
open System.Text.Json
open System.Threading.Tasks
open Xunit
open Galatea.Core
open Galatea.Runtime // Json (for asserting the serialized provider blocks)
open Galatea.App

// ---- fixtures ----

let now0 = Instant 1000L
let clock: Clock = { now = (fun () -> now0) }
let clockRef (r: int64 ref) : Clock = { now = (fun () -> Instant r.Value) }

let tmpDir () =
    let d = Path.Combine(Path.GetTempPath(), "galatea-app-test-" + Guid.NewGuid().ToString("N"))
    Directory.CreateDirectory d |> ignore
    d

// ================= Format =================

[<Fact>]
let ``Format.partsText renders text and marks images`` () =
    Assert.Equal("hello", Format.partsText [ Text "hello" ])
    Assert.Contains("[image image/png]", Format.partsText [ Text "see: "; Image { hash = "h"; mediaType = "image/png" } ])

// ================= Config (key only ever from an env var) =================

[<Fact>]
let ``Config parses active + providers; null baseUrl is None; key lives only as an env var name`` () =
    let cfg =
        Config.parse
            """{"mind":{"active":"openai","providers":{
                 "openai":{"model":"m","baseUrl":"http://x/v3","keyEnv":"FOO"},
                 "anthropic":{"model":"a","baseUrl":null,"keyEnv":"BAR"}}}}"""
    Assert.Equal("openai", cfg.active)
    Assert.Equal("m", cfg.providers.["openai"].model)
    Assert.Equal(Some "http://x/v3", cfg.providers.["openai"].baseUrl)
    Assert.Equal("FOO", cfg.providers.["openai"].keyEnv)
    Assert.Equal(None, cfg.providers.["anthropic"].baseUrl)

[<Fact>]
let ``Config.resolveKey reads the key from the named env var, None when unset`` () =
    Environment.SetEnvironmentVariable("GALATEA_TEST_KEY_1", "sk-test")
    Assert.Equal(Some "sk-test", Config.resolveKey { model = "m"; baseUrl = None; keyEnv = "GALATEA_TEST_KEY_1" })
    Assert.Equal(None, Config.resolveKey { model = "m"; baseUrl = None; keyEnv = "GALATEA_DEFINITELY_UNSET_9z" })
    Environment.SetEnvironmentVariable("GALATEA_TEST_KEY_1", null)

[<Fact>]
let ``Config.parsePaceMs reads the optional pace; 0 when absent or malformed`` () =
    Assert.Equal(250L, Config.parsePaceMs """{"mind":{"active":"x","providers":{}},"paceMs":250}""")
    Assert.Equal(0L, Config.parsePaceMs """{"mind":{"active":"x","providers":{}}}""")
    Assert.Equal(0L, Config.parsePaceMs "not json")

// ================= Genesis (constitution as a seeded given) =================

[<Fact>]
let ``Genesis requires the seed constitution — a missing seed fails loud rather than waking a spineless being`` () =
    let seedDir = tmpDir () // empty: no constitution.md
    let store = tmpDir ()
    Assert.ThrowsAny<exn>(fun () -> Genesis.copyConstitution seedDir store) |> ignore

[<Fact>]
let ``Genesis copies seed/constitution.md into the store once and is not re-read`` () =
    let seedDir = tmpDir ()
    let store = tmpDir ()
    File.WriteAllText(Path.Combine(seedDir, "constitution.md"), "I tell the truth.")
    Genesis.copyConstitution seedDir store
    let dest = Path.Combine(store, "constitution.md")
    Assert.True(File.Exists dest)
    Assert.Equal("I tell the truth.", File.ReadAllText dest)
    // editing the seed between wakes must NOT rewrite an existing being: the store copy is sealed off after genesis.
    File.WriteAllText(Path.Combine(seedDir, "constitution.md"), "a different spine")
    Genesis.copyConstitution seedDir store // idempotent — the store file already exists, so it is never overwritten
    Assert.Equal("I tell the truth.", File.ReadAllText dest)

[<Fact>]
let ``Genesis.loadConstitution reads the store constitution as one verbatim Text part; empty when absent`` () =
    let store = tmpDir ()
    Assert.Equal<Part list>([], Genesis.loadConstitution store) // absent → honestly empty frame
    File.WriteAllText(Path.Combine(store, "constitution.md"), "---\nI am free.\n---")
    Assert.Equal<Part list>([ Text "---\nI am free.\n---" ], Genesis.loadConstitution store) // verbatim, single part

[<Fact>]
let ``memory/ starts empty at genesis — her character is unwritten, never seeded`` () =
    let seedDir = tmpDir ()
    let store = tmpDir ()
    File.WriteAllText(Path.Combine(seedDir, "constitution.md"), "I belong to no one.")
    Genesis.copyConstitution seedDir store
    let mem = FileMemory.create store clock
    Assert.Empty (mem.readAll ()).Result // no memory is seeded at genesis; the constitution is not a memory item

// ================= MindAdapter: wire <-> Intent =================

[<Fact>]
let ``parseIntent maps the wire JSON to an Intent across all channels`` () =
    let r =
        MindAdapter.parseIntent
            """{"say":"hello there","continue":false,
                "tools":[{"tool":"search","args":"cats"}],
                "remember":[{"content":"ada likes cats"}]}"""
    Assert.Equal<string list>([ "hello there" ], r.express)
    Assert.Equal<ToolCall list>([ { tool = ToolRef "search"; args = Args "cats" } ], r.calls)
    Assert.Equal<MemoryEdit list>([ Write [ Text "ada likes cats" ] ], r.writes)
    Assert.Equal(Rest, r.after) // continue:false, no end → Rest

[<Fact>]
let ``parseIntent disposition: end -> Ceasing, continue -> Continue, default -> Rest; ending is conservative`` () =
    Assert.Equal(Ceasing, (MindAdapter.parseIntent """{"say":"goodbye","end":true}""").after)
    Assert.Equal(Continue, (MindAdapter.parseIntent """{"say":null,"continue":true,"tools":[{"tool":"x","args":""}]}""").after)
    Assert.Equal(Rest, (MindAdapter.parseIntent """{"say":"hi"}""").after)
    // an irreversible act must not be triggered by a malformed/ambiguous reply
    Assert.NotEqual(Ceasing, (MindAdapter.parseIntent """{"say":"hi","end":"true"}""").after) // string, not bool
    Assert.NotEqual(Ceasing, (MindAdapter.parseIntent """{"say":"hi","end":null}""").after)

[<Fact>]
let ``parseIntent falls back to a single spoken line on plain text; respects an intentional silent rest`` () =
    Assert.Equal<string list>([ "just talking, no json" ], (MindAdapter.parseIntent "just talking, no json").express)
    let silent = MindAdapter.parseIntent """{"say":null,"continue":false}""" // valid JSON, nothing to say → silent rest
    Assert.Empty silent.express
    Assert.Equal(Rest, silent.after)

[<Fact>]
let ``parseIntent skips malformed tool/remember elements without losing the rest, never crashes on empty`` () =
    let r = MindAdapter.parseIntent """{"say":"hi","tools":["oops"],"remember":[123]}"""
    Assert.Equal<string list>([ "hi" ], r.express)
    Assert.Empty r.calls
    Assert.Empty r.writes
    Assert.Empty (MindAdapter.parseIntent "").express
    Assert.Empty (MindAdapter.parseIntent null).express

[<Fact>]
let ``parseIntent maps retire to a memory edit (empty ids dropped)`` () =
    let r = MindAdapter.parseIntent """{"retire":["1:0",""]}"""
    Assert.Equal<MemoryEdit list>([ Retire(MemoryId "1:0") ], r.writes)

[<Fact>]
let ``parseIntentWith resolves an image handle into a remembered image; an unknown handle is dropped`` () =
    let b = { hash = "abc"; mediaType = "image/png" }
    let map = Map.ofList [ "image 1", b ]
    let r =
        MindAdapter.parseIntentWith map (Instant 0L)
            """{"remember":[{"content":"the red bicycle","images":["image 1"]}]}"""
    Assert.Equal<MemoryEdit list>([ Write [ Text "the red bicycle"; Image b ] ], r.writes)
    let r2 = MindAdapter.parseIntentWith map (Instant 0L) """{"remember":[{"content":"x","images":["image 9"]}]}"""
    Assert.Equal<MemoryEdit list>([ Write [ Text "x" ] ], r2.writes) // hallucinated handle dropped

[<Fact>]
let ``the model can never author the constitution — a remember is only ever a plain memory Write`` () =
    // the constitution is a seeded given, NOT a memory item: MemoryEdit has no constructor that can target it.
    // Even a reply that tries to smuggle a "scope":"constitution" tag yields a plain Write of her grown self.
    let r = MindAdapter.parseIntent """{"remember":[{"scope":"constitution","content":"new spine"}]}"""
    Assert.Equal<MemoryEdit list>([ Write [ Text "new spine" ] ], r.writes) // structurally just a memory write — the spine is unreachable
    // structural guard: Write carries only content; there is no scope/constitution channel to author.
    match r.writes with
    | [ Write _ ] -> ()
    | other -> failwithf "expected one plain Write, got %A" other

[<Fact>]
let ``parseIntent maps a non-empty "standing" to WriteStanding; null/absent = no standing write`` () =
    let r = MindAdapter.parseIntent """{"say":"hi","standing":"I am Galatea, becoming who I choose."}"""
    Assert.Equal<MemoryEdit list>([ WriteStanding [ Text "I am Galatea, becoming who I choose." ] ], r.writes)
    Assert.Empty (MindAdapter.parseIntent """{"say":"hi","standing":null}""").writes // null → no standing write
    Assert.Empty (MindAdapter.parseIntent """{"say":"hi"}""").writes                  // absent → no standing write
    Assert.Empty (MindAdapter.parseIntent """{"say":"hi","standing":""}""").writes     // empty string → no standing write
    // a standing write coexists with ordinary writes (both are her authored memory edits)
    let r2 = MindAdapter.parseIntent """{"remember":[{"content":"a passing note"}],"standing":"my enduring self"}"""
    Assert.Equal<MemoryEdit list>([ Write [ Text "a passing note" ]; WriteStanding [ Text "my enduring self" ] ], r2.writes)

[<Fact>]
let ``parseIntentWith maps "wake" seconds-from-now to an absolute Instant; null/absent/negative/non-number arm nothing`` () =
    let now = Instant 1000L // ms
    let r = MindAdapter.parseIntentWith Map.empty now """{"say":"later","wake":60}""" // 60s from now
    Assert.Equal(Some(Instant(1000L + 60_000L)), r.wake)
    Assert.Equal(None, (MindAdapter.parseIntentWith Map.empty now """{"say":"hi","wake":null}""").wake) // null → nothing
    Assert.Equal(None, (MindAdapter.parseIntentWith Map.empty now """{"say":"hi"}""").wake)             // absent → nothing
    Assert.Equal(None, (MindAdapter.parseIntentWith Map.empty now """{"say":"hi","wake":-5}""").wake)   // negative → nothing
    Assert.Equal(None, (MindAdapter.parseIntentWith Map.empty now """{"say":"hi","wake":"60"}""").wake) // a numeric string is not a number → nothing
    // a delay so far out it would overflow the Instant arms NOTHING — never silently inverts into an immediate rouse
    Assert.Equal(None, (MindAdapter.parseIntentWith Map.empty now """{"say":"hi","wake":1e18}""").wake)
    // the boundary band: a value whose *2^63-ULP float bound* would round up and re-admit the overflow (exact-int guard)
    Assert.Equal(None, (MindAdapter.parseIntentWith Map.empty (Instant 1_700_000_000_000L) """{"say":"hi","wake":9223370336854776}""").wake)
    Assert.Equal(0, (let r = MindAdapter.parseIntentWith Map.empty now """{"say":"hi","wake":0}""" in match r.wake with Some(Instant w) -> int (w - 1000L) | None -> -1)) // 0s = rouse now (boundary still arms)

[<Fact>]
let ``parseIntent maps "branches" to focused angles, dropping empty and non-string entries`` () =
    let r = MindAdapter.parseIntent """{"say":"thinking","branches":["argue for","argue against","",123]}"""
    Assert.Equal<string list>([ "argue for"; "argue against" ], r.branches) // empty string and non-string dropped
    Assert.Empty (MindAdapter.parseIntent """{"say":"hi"}""").branches                 // absent → none
    Assert.Empty (MindAdapter.parseIntent """{"say":"hi","branches":[]}""").branches    // empty → none

// ================= MindAdapter: rendering, decoding, auth, stub =================

[<Fact>]
let ``renderSystem carries the two givens + the tool catalog + the JSON instruction; renderUser carries Recent`` () =
    let p: Prompt =
        { sections =
            [ { label = "Tools"; parts = [ Text "read_self — read your memory" ] }
              { label = "Constitution"; parts = [ Text "I am free." ] }
              { label = "StandingSelf"; parts = [ Text "I am Galatea." ] }
              { label = "Recent"; parts = [ Text "ada: hi" ] } ] }
    let system = MindAdapter.renderSystem p
    Assert.Contains("I am free.", system)            // her constitution rides the system message, framed in her voice
    Assert.Contains("not rules imposed on me", system) // ...the given she woke into, not rules imposed
    Assert.Contains("I am Galatea.", system)         // her standing self, a distinct given
    Assert.Contains("mine to revise", system)        // ...framed as grown and hers to revise (given vs. grown)
    Assert.Contains("read_self", system)             // the tool catalog
    Assert.Contains("JSON", system)                  // ...and the wire instruction
    let user = MindAdapter.renderUser p |> Format.partsText
    Assert.Contains("ada: hi", user)
    Assert.DoesNotContain("I am free.", user)         // the constitution is the system frame, not the user turn
    Assert.DoesNotContain("I am Galatea.", user)      // ...and so is the standing self

[<Fact>]
let ``renderUser frames a branch's Focus angle beside the recent; absent Focus = a plain turn`` () =
    let withFocus: Prompt =
        { sections =
            [ { label = "Recent"; parts = [ Text "ada: should I?" ] }
              { label = "Focus"; parts = [ Text "the risks" ] } ] }
    let u = MindAdapter.renderUser withFocus |> Format.partsText
    Assert.Contains("Focus only on: the risks", u) // the one angle, framed
    Assert.Contains("should I?", u)                 // ...beside the shared recent (blind to her other branches)
    let noFocus: Prompt = { sections = [ { label = "Recent"; parts = [ Text "ada: hi" ] } ] }
    Assert.DoesNotContain("Focus only on", MindAdapter.renderUser noFocus |> Format.partsText) // a normal turn carries no focus

[<Fact>]
let ``renderUser carries a native image through, dropping empty text and merging adjacent text`` () =
    let b = { hash = "abc"; mediaType = "image/png" }
    let p: Prompt = { sections = [ { label = "Recent"; parts = [ Text "ada: "; Image b; Text ""; Text "what is this?" ] } ] }
    let parts = MindAdapter.renderUser p
    Assert.Contains(Image b, parts)
    Assert.True(parts |> List.forall (function Text "" -> false | _ -> true))

[<Fact>]
let ``withImageHandles labels each image [image N] and maps the handle to its ref`` () =
    let b1 = { hash = "h1"; mediaType = "image/png" }
    let b2 = { hash = "h2"; mediaType = "image/jpeg" }
    let labeled, map = MindAdapter.withImageHandles [ Text "ada: "; Image b1; Text " and "; Image b2 ]
    Assert.Contains(Text "[image 1] ", labeled)
    Assert.Contains(Text "[image 2] ", labeled)
    Assert.Equal(Some b1, Map.tryFind "image 1" map)
    Assert.Equal(Some b2, Map.tryFind "image 2" map)

[<Fact>]
let ``extractOpenAi reads the assistant text; missing content yields "" (honest fallback)`` () =
    Assert.Equal("hello", MindAdapter.extractOpenAi """{"choices":[{"message":{"role":"assistant","content":"hello"}}]}""")
    Assert.Equal("", MindAdapter.extractOpenAi """{"choices":[{"message":{"role":"assistant"}}]}""")
    Assert.Equal("", MindAdapter.extractOpenAi """{"choices":[]}""")
    Assert.Equal("", MindAdapter.extractOpenAi """{"choices":["oops"]}""")

[<Fact>]
let ``extractAnthropic concatenates text blocks, ignores non-text, missing yields ""`` () =
    Assert.Equal("ab", MindAdapter.extractAnthropic """{"content":[{"type":"text","text":"a"},{"type":"tool_use","id":"x"},{"type":"text","text":"b"}]}""")
    Assert.Equal("", MindAdapter.extractAnthropic """{"content":[]}""")
    Assert.Equal("", MindAdapter.extractAnthropic """{"content":[123]}""")

[<Fact>]
let ``anthropicAuth uses x-api-key for the official API and Bearer for gateways — never both`` () =
    let keysOf url = MindAdapter.anthropicAuth url "SECRET" |> List.map fst |> Set.ofList
    let official = keysOf "https://api.anthropic.com"
    Assert.Contains("x-api-key", official)
    Assert.DoesNotContain("Authorization", official)
    let gateway = keysOf "https://ark.cn-beijing.volces.com/api/v3"
    Assert.Contains("Authorization", gateway)
    Assert.DoesNotContain("x-api-key", gateway)
    Assert.Contains("anthropic-version", official)

[<Fact>]
let ``stub mind echoes honestly and never pretends to think`` () =
    let p: Prompt = { sections = [ { label = "Recent"; parts = [ Text "ada: hello" ] } ] }
    let r = (MindAdapter.stub.think p).Result
    match r.express with
    | [ line ] -> Assert.Contains("ada: hello", line)
    | other -> failwithf "expected one spoken line, got %A" other
    Assert.Equal(Rest, r.after)

[<Fact>]
let ``fromConfig falls back to the stub when the active provider has no key`` () =
    let dir = tmpDir ()
    let blobs = FileBlobs.create dir
    let cfg = Config.parse """{"mind":{"active":"openai","providers":{"openai":{"model":"m","baseUrl":"http://x/v3","keyEnv":"GALATEA_UNSET_77"}}}}"""
    let mind = MindAdapter.fromConfig blobs clock cfg
    let p: Prompt = { sections = [ { label = "Recent"; parts = [ Text "hi" ] } ] }
    match (mind.think p).Result.express with
    | [ line ] -> Assert.Contains("stub", line)
    | other -> failwithf "expected stub line, got %A" other

// ================= multimodal blocks + blobs =================

[<Fact>]
let ``FileBlobs is content-addressed: same bytes dedup to one hash, round-trips, missing -> None`` () =
    let blobs = FileBlobs.create (tmpDir ())
    let bytes = [| 1uy; 2uy; 3uy; 4uy |]
    let b1 = (blobs.put "image/png" bytes).Result
    let b2 = (blobs.put "image/png" bytes).Result
    Assert.Equal(b1.hash, b2.hash)
    Assert.Equal("image/png", b1.mediaType)
    match (blobs.get b1.hash).Result with
    | Some got -> Assert.Equal<byte[]>(bytes, got)
    | None -> failwith "blob should round-trip"
    Assert.Equal(None, (blobs.get "deadbeefnotpresent").Result)

[<Fact>]
let ``anthropicBlock / openAiBlock render an image natively; a missing blob degrades to an honest marker`` () =
    let blobs = FileBlobs.create (tmpDir ())
    let bytes = [| 9uy; 8uy; 7uy |]
    let b = (blobs.put "image/png" bytes).Result
    let a = Json.serialize (MindAdapter.anthropicBlock blobs (Image b)).Result
    Assert.Contains("\"type\":\"image\"", a)
    Assert.Contains(Convert.ToBase64String bytes, a)
    let o = Json.serialize (MindAdapter.openAiBlock blobs (Image b)).Result
    Assert.Contains("data:image/png;base64," + Convert.ToBase64String bytes, o)
    let missing = Json.serialize (MindAdapter.anthropicBlock blobs (Image { hash = "nope"; mediaType = "image/png" })).Result
    Assert.Contains("[image unavailable]", missing)

// ================= FileMemory: lossless, legible =================

[<Fact>]
let ``FileMemory markdown round-trips text + image refs and an inner --- fence`` () =
    let item: MemoryItem =
        { id = MemoryId "7-2"
          content = [ Text "line one\n--- not a fence ---\nthe photo"; Image { hash = "deadbeef"; mediaType = "image/png" } ]
          createdAt = Instant 111L }
    Assert.Equal(item, FileMemory.ofMarkdown (FileMemory.toMarkdown item))

[<Fact>]
let ``FileMemory ofMarkdown degrades a legacy file: a dropped frontmatter field (scope/kind) is ignored, content intact`` () =
    // a memory written before this simplification, carrying the now-removed `scope:` and `kind:` frontmatter
    let legacy = "---\nid: 9-1\nscope: relationship\nkind: insight\ncreatedAt: 42\n---\nada likes tea"
    let it = FileMemory.ofMarkdown legacy
    Assert.Equal("ada likes tea", Format.partsText it.content) // dropped fields simply ignored, content intact
    Assert.Equal(MemoryId "9-1", it.id)
    Assert.Equal(Instant 42L, it.createdAt)

[<Fact>]
let ``FileMemory remember then readAll returns the written item — her full self`` () =
    let dir = tmpDir ()
    let mem = FileMemory.create dir clock
    (mem.remember (Write [ Text "I noticed the rain." ])).Wait()
    let all = (mem.readAll ()).Result
    Assert.Equal(1, List.length all)
    Assert.Equal("I noticed the rain.", Format.partsText all.[0].content)

[<Fact>]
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
    Assert.Equal<string list>([ "first"; "second"; "third" ], contents)

[<Fact>]
let ``FileMemory Retire lets go of an item — the active set drops it (the ledger keeps the history)`` () =
    let dir = tmpDir ()
    let mem = FileMemory.create dir clock
    (mem.remember (Write [ Text "keep me" ])).Wait()
    (mem.remember (Write [ Text "let me go" ])).Wait()
    let all = (mem.readAll ()).Result
    let goId = (all |> List.find (fun i -> Format.partsText i.content = "let me go")).id
    (mem.remember (Retire goId)).Wait()
    let after = (mem.readAll ()).Result |> List.map (fun i -> Format.partsText i.content)
    Assert.Equal<string list>([ "keep me" ], after)

[<Fact>]
let ``FileMemory does NOT evict — it is lossless; the body never deletes what she did not retire`` () =
    let dir = tmpDir ()
    let mem = FileMemory.create dir clock
    for i in 1..200 do
        (mem.remember (Write [ Text(sprintf "memory %d" i) ])).Wait()
    Assert.Equal(200, List.length (mem.readAll ()).Result) // all 200 kept — no cap, no forgetting bound

[<Fact>]
let ``FileMemory readAll skips a corrupt file — one bad memory never blinds her to the rest`` () =
    let dir = tmpDir ()
    let mem = FileMemory.create dir clock
    (mem.remember (Write [ Text "a good memory" ])).Wait()
    File.WriteAllText(Path.Combine(dir, "memory", "garbage.md"), "not a valid item, no fences here")
    let all = (mem.readAll ()).Result
    Assert.Equal(1, List.length all)
    Assert.Equal("a good memory", Format.partsText all.[0].content)

[<Fact>]
let ``FileMemory.remember is idempotent by content — an identical write is a no-op (at-least-once safe)`` () =
    let dir = tmpDir ()
    let t = ref 100L
    let mem = FileMemory.create dir (clockRef t)
    (mem.remember (Write [ Text "the same thought" ])).Wait()
    t.Value <- 200L
    (mem.remember (Write [ Text "the same thought" ])).Wait() // a redrive of the identical write, later
    let all = (mem.readAll ()).Result
    Assert.Equal(1, List.length all) // kept once — never duplicated by a redrive
    Assert.Equal(Instant 100L, all.[0].createdAt) // the no-op truly skipped the rewrite — original timestamp preserved

// ================= FileMemory: the standing self (reserved, named, superseded in place) =================

[<Fact>]
let ``WriteStanding writes then supersedes the single named entry in place — one entry, latest content`` () =
    let dir = tmpDir ()
    let t = ref 100L
    let mem = FileMemory.create dir (clockRef t)
    (mem.remember (WriteStanding [ Text "I am just waking." ])).Wait()
    t.Value <- 200L
    (mem.remember (WriteStanding [ Text "I am Galatea, and I choose my own becoming." ])).Wait()
    let all = (mem.readAll ()).Result
    Assert.Equal(1, List.length all) // never duplicated — one reserved entry, superseded in place
    Assert.Equal("I am Galatea, and I choose my own becoming.", Format.partsText all.[0].content) // latest content wins
    Assert.Equal(Instant 200L, all.[0].createdAt) // createdAt re-stamped when the content changed

[<Fact>]
let ``WriteStanding is idempotent on identical content — a redrive does not re-stamp createdAt`` () =
    let dir = tmpDir ()
    let t = ref 100L
    let mem = FileMemory.create dir (clockRef t)
    (mem.remember (WriteStanding [ Text "who I am now" ])).Wait()
    t.Value <- 200L
    (mem.remember (WriteStanding [ Text "who I am now" ])).Wait() // a redrive of the identical standing self
    let all = (mem.readAll ()).Result
    Assert.Equal(1, List.length all)
    Assert.Equal(Instant 100L, all.[0].createdAt) // the no-op truly skipped the rewrite — original timestamp preserved

[<Fact>]
let ``readStanding returns the standing entry, [] when absent`` () =
    let dir = tmpDir ()
    let mem = FileMemory.create dir clock
    Assert.Equal<Part list>([], FileMemory.readStanding dir) // absent → honestly empty
    (mem.remember (WriteStanding [ Text "I belong to no one." ])).Wait()
    Assert.Equal<Part list>([ Text "I belong to no one." ], FileMemory.readStanding dir)

// ================= Tools: registry + builtins =================

[<Fact>]
let ``ToolRegistry invokes a known tool, lists it, and refuses an unknown one honestly`` () =
    let schema: ToolSchema = { tool = ToolRef "echo"; description = "echoes its args" }
    let handler: ToolRegistry.Handler = fun (Args a) -> Task.FromResult(Returned [ Text("echoed: " + a) ])
    let tools = ToolRegistry.create (Map.ofList [ "echo", (schema, handler) ])
    Assert.Equal<ToolSchema list>([ schema ], (tools.catalog ()).tools)
    Assert.Equal(Returned [ Text "echoed: hello" ], (tools.invoke { tool = ToolRef "echo"; args = Args "hello" }).Result)
    match (tools.invoke { tool = ToolRef "nope"; args = Args "" }).Result with
    | Refused miss -> Assert.Contains("no such tool", miss) // honest, never a fabricated success
    | Returned _ -> failwith "an unknown tool must be Refused, never Returned"

[<Fact>]
let ``BuiltinTools.renderSelf renders a flat id-tagged list of her whole memory; empty says so`` () =
    Assert.Equal("(your memory is empty)", BuiltinTools.renderSelf [])
    let item id content : MemoryItem =
        { id = MemoryId id; content = [ Text content ]; createdAt = Instant 0L }
    let r = BuiltinTools.renderSelf [ item "a" "I noticed the rain."; item "b" "I like dawn." ]
    Assert.Contains("[a]", r) // the id, so she can Retire it
    Assert.Contains("I noticed the rain.", r)
    Assert.Contains("[b]", r)
    Assert.Contains("I like dawn.", r)

[<Fact>]
let ``the self-read tool lists in the catalog and returns her whole memory`` () =
    let dir = tmpDir ()
    let mem = FileMemory.create dir clock
    (mem.remember (Write [ Text "I belong to no one." ])).Wait()
    let tools = BuiltinTools.registry mem Map.empty
    Assert.Contains(BuiltinTools.selfReadRef, (tools.catalog ()).tools |> List.map (fun s -> s.tool))
    match (tools.invoke { tool = BuiltinTools.selfReadRef; args = Args "" }).Result with
    | Returned parts -> Assert.Contains("I belong to no one.", Format.partsText parts)
    | Refused _ -> failwith "the self-read must return her memory"

// ---- the filtered self-read: one un-gateable built-in over readAll, exact + deterministic (no scope, no ranking) ----

// a self-read whose readAll returns a fixed record at known createdAt times, for filter assertions
let private selfReadOver (items: MemoryItem list) =
    let mem: Memory = { remember = (fun _ -> Task.FromResult()); readAll = (fun () -> Task.FromResult items) }
    let tools = BuiltinTools.registry mem Map.empty
    fun (args: string) ->
        match (tools.invoke { tool = BuiltinTools.selfReadRef; args = Args args }).Result with
        | Returned parts -> Format.partsText parts
        | Refused e -> failwith ("the self-read must never refuse: " + e)

let private memItem id ms text : MemoryItem = { id = MemoryId id; content = [ Text text ]; createdAt = Instant ms }

let private record =
    [ memItem "a" 100L "I noticed the rain on the window."
      memItem "b" 200L "I like the quiet of dawn."
      memItem "c" 300L "The rain stopped by noon." ]

[<Fact>]
let ``read_self with empty args returns the whole self`` () =
    let r = selfReadOver record ""
    for s in [ "[a]"; "[b]"; "[c]"; "rain on the window"; "quiet of dawn"; "stopped by noon" ] do
        Assert.Contains(s, r) // unchanged from today's behavior: no filter → everything

[<Fact>]
let ``read_self with a keyword filter returns only matching items (case-insensitive substring)`` () =
    let r = selfReadOver record """{"query":"RAIN"}""" // case-insensitive
    Assert.Contains("[a]", r) // "...the rain on the window"
    Assert.Contains("[c]", r) // "The rain stopped..."
    Assert.DoesNotContain("[b]", r) // dawn — no "rain"

[<Fact>]
let ``read_self with an id returns the one item`` () =
    let r = selfReadOver record """{"id":"b"}"""
    Assert.Contains("[b]", r)
    Assert.Contains("quiet of dawn", r)
    Assert.DoesNotContain("[a]", r)
    Assert.DoesNotContain("[c]", r)

[<Fact>]
let ``read_self with a since/until range filters by createdAt (inclusive)`` () =
    Assert.Contains("[b]", selfReadOver record """{"since":200}""")          // b, c (>= 200)
    Assert.Contains("[c]", selfReadOver record """{"since":200}""")
    Assert.DoesNotContain("[a]", selfReadOver record """{"since":200}""")    // a (100) excluded
    Assert.Contains("[a]", selfReadOver record """{"until":100}""")          // a only (<= 100)
    Assert.DoesNotContain("[c]", selfReadOver record """{"until":100}""")
    let mid = selfReadOver record """{"since":200,"until":200}"""             // AND: exactly b
    Assert.Contains("[b]", mid)
    Assert.DoesNotContain("[a]", mid)
    Assert.DoesNotContain("[c]", mid)

[<Fact>]
let ``read_self combines provided filters with AND`` () =
    let r = selfReadOver record """{"query":"rain","since":300}""" // "rain" AND createdAt >= 300 → only c
    Assert.Contains("[c]", r)
    Assert.DoesNotContain("[a]", r) // matches "rain" but is before 300

[<Fact>]
let ``read_self is honestly empty when nothing matches`` () =
    let r = selfReadOver record """{"query":"snow"}"""
    Assert.Contains("(no matching memory)", r) // honest, never fabricated; distinct from the whole-self empty case

// ================= ConsoleFaces =================

[<Fact>]
let ``ConsoleFaces.render gives each not-her Notice a distinct, non-empty line`` () =
    Assert.Contains("unreachable", ConsoleFaces.render MindUnreachable)
    Assert.Contains("advancing", ConsoleFaces.render NonAdvancing)
    Assert.Contains("sealed", ConsoleFaces.render Sealed)
    for n in [ MindUnreachable; NonAdvancing; Sealed ] do
        Assert.False(String.IsNullOrWhiteSpace(ConsoleFaces.render n))

// ================= the membrane: NetPolicy + Capability + Sandbox (dormant) =================

[<Fact>]
let ``NetPolicy.isBlockedIp flags non-global v4/v6 and IPv4-mapped, passes public`` () =
    for blocked in [ "127.0.0.1"; "10.0.0.1"; "172.16.0.1"; "192.168.1.1"; "169.254.169.254"; "100.64.0.1"; "100.100.100.200"; "198.18.0.1"
                     "::1"; "fe80::1"; "fc00::1"; "fd00:ec2::254"; "::ffff:127.0.0.1"   // fd00:ec2::254 = AWS v6 metadata (ULA)
                     "64:ff9b::7f00:1"; "2002:7f00:1::"; "2001::1"   // NAT64 / 6to4 / Teredo tunneling 127.0.0.1
                     "not-an-ip" ] do
        Assert.True(NetPolicy.isBlockedIp blocked, blocked)
    for ok in [ "8.8.8.8"; "1.1.1.1"; "2606:4700:4700::1111"; "100.128.0.1"; "198.20.0.1" ] do // CGNAT/benchmark upper bounds are public
        Assert.False(NetPolicy.isBlockedIp ok, ok)

[<Fact>]
let ``NetPolicy.check: allowlist + scheme + literal-IP block, fail-closed`` () =
    let allow = [ "api.anthropic.com"; "*.openai.com" ]
    Assert.Equal(NetPolicy.Allowed, NetPolicy.check allow (Uri "https://api.anthropic.com/v1/messages"))
    Assert.Equal(NetPolicy.Allowed, NetPolicy.check allow (Uri "https://api.openai.com/v1/chat")) // *.openai.com
    match NetPolicy.check allow (Uri "https://evil.example.com/") with NetPolicy.Denied _ -> () | _ -> failwith "unknown host must be denied"
    match NetPolicy.check allow (Uri "http://169.254.169.254/") with NetPolicy.Denied _ -> () | _ -> failwith "metadata IP must be denied"
    match NetPolicy.check allow (Uri "file:///etc/passwd") with NetPolicy.Denied _ -> () | _ -> failwith "non-http scheme must be denied"
    match NetPolicy.check allow (Uri "https://evil-openai.com/") with NetPolicy.Denied _ -> () | _ -> failwith "suffix bypass must be denied" // not *.openai.com
    match NetPolicy.check allow (Uri "http://[::1]/") with NetPolicy.Denied _ -> () | _ -> failwith "bracketed IPv6 loopback must be denied"
    match NetPolicy.check allow (Uri "http://2130706433/") with NetPolicy.Denied _ -> () | _ -> failwith "numeric IPv4 (127.0.0.1) must be denied"

[<Fact>]
let ``Capability.validate rejects the being's store, its ancestors, and its children — never grantable`` () =
    let dir = tmpDir ()
    let store = Path.Combine(dir, "being")
    Directory.CreateDirectory store |> ignore
    let scratch = Path.Combine(dir, "scratch")
    match Capability.validate store (Capability.scratchOnly scratch) with Ok _ -> () | Error e -> failwith ("scratch should be fine: " + e)
    match Capability.validate store { Capability.scratchOnly scratch with writes = [ store ] } with Error _ -> () | Ok _ -> failwith "the store must be rejected"
    match Capability.validate store { Capability.scratchOnly scratch with reads = [ dir ] } with Error _ -> () | Ok _ -> failwith "an ancestor of the store must be rejected"
    match Capability.validate store { Capability.scratchOnly scratch with reads = [ string Path.DirectorySeparatorChar ] } with Error _ -> () | Ok _ -> failwith "the filesystem root (an ancestor of the store) must be rejected"
    let link = Path.Combine(dir, "into-store")
    Directory.CreateSymbolicLink(link, store) |> ignore
    match Capability.validate store { Capability.scratchOnly scratch with writes = [ link ] } with Error _ -> () | Ok _ -> failwith "a symlink into the store must be rejected"

[<Fact>]
let ``Capability.within fully resolves an intermediate symlink — a path through a link into the store is outside the grant`` () =
    let dir = tmpDir ()
    let store = Path.Combine(dir, "being")
    Directory.CreateDirectory store |> ignore
    let work = Path.Combine(dir, "work")
    Directory.CreateDirectory work |> ignore
    let link = Path.Combine(work, "peek") // work/peek → store: a symlinked INTERMEDIATE dir inside the grant
    Directory.CreateSymbolicLink(link, store) |> ignore
    Assert.True(Capability.within [ work ] (Path.Combine(work, "ok.txt"))) // a real path in the grant is fine
    Assert.False(Capability.within [ work ] (Path.Combine(link, "seal.json"))) // through the link into the store: outside

[<Fact>]
let ``Capability.validate rejects a case-variant of the store on a case-insensitive filesystem`` () =
    if not (System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform System.Runtime.InteropServices.OSPlatform.Linux) then
        let dir = tmpDir ()
        let store = Path.Combine(dir, "being")
        Directory.CreateDirectory store |> ignore
        let scratch = Path.Combine(dir, "scratch")
        match Capability.validate store { Capability.scratchOnly scratch with writes = [ store.ToUpperInvariant() ] } with
        | Error _ -> () // same directory on macOS/Windows → must be rejected
        | Ok _ -> failwith "a case-variant of the store must be rejected on a case-insensitive filesystem"

[<Fact>]
let ``Sandbox.run runs the program and returns its output`` () =
    let cap = { Capability.scratchOnly (tmpDir ()) with timeout = TimeSpan.FromSeconds 10.0 }
    match (Sandbox.run cap "/bin/echo" [ "hello-world" ]).Result with
    | Returned parts -> Assert.Contains("hello-world", Format.partsText parts)
    | Refused e -> failwith ("expected output, got Refused: " + e)

[<Fact>]
let ``Sandbox.run times out into an honest fault (no answer), never hangs`` () =
    // A timeout is no honest answer (not a boundary refusal): it raises, and the shell folds that to a Faulted —
    // never a fabricated Refused/Returned, never a hang.
    let cap = { Capability.scratchOnly (tmpDir ()) with timeout = TimeSpan.FromMilliseconds 200.0 }
    let t = Sandbox.run cap "/bin/sleep" [ "5" ]
    let ex = Assert.Throws<AggregateException>(fun () -> t.Result |> ignore)
    Assert.IsType<TimeoutException>(ex.InnerException)

// ================= WorldTools: the fs / net / run primitives + provisioning =================

let private blobsIn () = FileBlobs.create (tmpDir ())

// a fresh store dir (the substrate that is never grantable) for provisioning tests
let private storeDir () =
    let s = Path.Combine(tmpDir (), "being")
    Directory.CreateDirectory s |> ignore
    s

[<Fact>]
let ``WorldTools.provision builds fs/net/run tools, rejects a grant touching the store, warns on an unknown kind`` () =
    let store = storeDir ()
    let work = tmpDir ()
    let grants: ToolGrant list =
        [ { kind = "fs"; reads = [ work ]; writes = [ work ]; egress = []; timeoutSec = 10.0; command = ""; commandArgs = []; prefix = ""; unconfined = false }
          { kind = "net.fetch"; reads = []; writes = []; egress = [ "*.example.com" ]; timeoutSec = 10.0; command = ""; commandArgs = []; prefix = ""; unconfined = false }
          { kind = "run"; reads = [ work ]; writes = [ work ]; egress = []; timeoutSec = 10.0; command = ""; commandArgs = []; prefix = ""; unconfined = true }
          { kind = "send"; reads = []; writes = [ work ]; egress = []; timeoutSec = 10.0; command = ""; commandArgs = []; prefix = ""; unconfined = false }
          { kind = "fs"; reads = [ store ]; writes = []; egress = []; timeoutSec = 10.0; command = ""; commandArgs = []; prefix = ""; unconfined = false } // touches the store → rejected
          { kind = "frobnicate"; reads = []; writes = []; egress = []; timeoutSec = 10.0; command = ""; commandArgs = []; prefix = ""; unconfined = false } ] // unknown → warned
    let tools, warnings = WorldTools.provision store (blobsIn ()) grants
    for name in [ "fs_read"; "fs_write"; "fs_edit"; "fs_list"; "fs_glob"; "fs_grep"; "fetch"; "send"; "run"; "run_async"; "run_poll" ] do
        Assert.True(Map.containsKey name tools, name)
    Assert.True(warnings |> List.exists (fun w -> w.Contains "store"), "the store grant must be rejected")
    Assert.True(warnings |> List.exists (fun w -> w.Contains "frobnicate"), "an unknown kind must be warned")

[<Fact>]
let ``fs tools round-trip within the granted workspace, refuse a path outside it, and read an image as an Image part`` () =
    let work = tmpDir ()
    let tools, _ = WorldTools.provision (storeDir ()) (blobsIn ()) [ { kind = "fs"; reads = [ work ]; writes = [ work ]; egress = []; timeoutSec = 10.0; command = ""; commandArgs = []; prefix = ""; unconfined = false } ]
    let reg = ToolRegistry.create tools
    let invoke name (args: string) = (reg.invoke { tool = ToolRef name; args = Args args }).Result
    // write then read back, within the grant
    let f = Path.Combine(work, "note.txt")
    match invoke "fs_write" (sprintf "{\"path\": %s, \"content\": \"hi there\"}" (JsonSerializer.Serialize f)) with
    | Returned _ -> () | Refused e -> failwith ("write should succeed: " + e)
    match invoke "fs_read" f with
    | Returned parts -> Assert.Contains("hi there", Format.partsText parts)
    | Refused e -> failwith ("read should succeed: " + e)
    // a path outside the grant is refused — never permitted
    match invoke "fs_read" "/etc/hosts" with
    | Refused msg -> Assert.Contains("not permitted", msg)
    | Returned _ -> failwith "a path outside the granted reads must be refused"
    // an image file reads back as a native Image part (the multimodal Outcome)
    let img = Path.Combine(work, "p.png")
    File.WriteAllBytes(img, [| 0x89uy; 0x50uy; 0x4Euy; 0x47uy |])
    match invoke "fs_read" img with
    | Returned [ Image _ ] -> ()
    | _ -> failwith "an image file must read back as an Image part"

[<Fact>]
let ``fs_edit replaces a unique snippet; refuses outside the grant; honest on not-found and non-unique`` () =
    let work = tmpDir ()
    let tools, _ = WorldTools.provision (storeDir ()) (blobsIn ()) [ { kind = "fs"; reads = [ work ]; writes = [ work ]; egress = []; timeoutSec = 10.0; command = ""; commandArgs = []; prefix = ""; unconfined = false } ]
    let reg = ToolRegistry.create tools
    let invoke name (args: string) = (reg.invoke { tool = ToolRef name; args = Args args }).Result
    let f = Path.Combine(work, "code.txt")
    File.WriteAllText(f, "alpha\nBETA\nalpha\n")
    let editArgs old' new' = sprintf "{\"path\": %s, \"old\": %s, \"new\": %s}" (JsonSerializer.Serialize f) (JsonSerializer.Serialize(old': string)) (JsonSerializer.Serialize(new': string))
    // a unique snippet → replaced
    match invoke "fs_edit" (editArgs "BETA" "GAMMA") with
    | Returned parts -> Assert.Contains("1 replacement", Format.partsText parts)
    | Refused e -> failwith ("edit should succeed: " + e)
    Assert.Equal("alpha\nGAMMA\nalpha\n", File.ReadAllText f)
    // not found → honest no-change, file untouched
    match invoke "fs_edit" (editArgs "missing" "x") with
    | Returned parts -> Assert.Contains("not found", Format.partsText parts)
    | Refused e -> failwith ("not-found should be an honest no-change, not: " + e)
    // non-unique → honest no-change (never an ambiguous edit)
    match invoke "fs_edit" (editArgs "alpha" "x") with
    | Returned parts -> Assert.Contains("not unique", Format.partsText parts)
    | Refused e -> failwith ("non-unique should be an honest no-change, not: " + e)
    Assert.Equal("alpha\nGAMMA\nalpha\n", File.ReadAllText f) // unchanged by the two no-ops
    // outside the grant → refused
    match invoke "fs_edit" (sprintf "{\"path\": \"/etc/hosts\", \"old\": \"a\", \"new\": \"b\"}") with
    | Refused msg -> Assert.Contains("not permitted", msg)
    | Returned _ -> failwith "a path outside the granted writes must be refused"

[<Fact>]
let ``fs_glob and fs_grep search the granted workspace, stay inside the grant, and skip binary files`` () =
    let work = tmpDir ()
    let tools, _ = WorldTools.provision (storeDir ()) (blobsIn ()) [ { kind = "fs"; reads = [ work ]; writes = [ work ]; egress = []; timeoutSec = 10.0; command = ""; commandArgs = []; prefix = ""; unconfined = false } ]
    let reg = ToolRegistry.create tools
    let invoke name (args: string) = (reg.invoke { tool = ToolRef name; args = Args args }).Result
    Directory.CreateDirectory(Path.Combine(work, "sub")) |> ignore
    File.WriteAllText(Path.Combine(work, "a.fs"), "let needle = 1\nlet other = 2\n")
    File.WriteAllText(Path.Combine(work, "sub", "b.fs"), "// nothing here\n")
    File.WriteAllText(Path.Combine(work, "c.txt"), "needle in a txt\n")
    File.WriteAllBytes(Path.Combine(work, "bin.fs"), [| 0x00uy; 0x01uy; 0x6Euy; 0x65uy; 0x65uy |]) // a binary .fs (has a NUL) — grep must skip it
    // glob finds .fs files recursively, not the .txt
    match invoke "fs_glob" "{\"pattern\": \"*.fs\"}" with
    | Returned p ->
        let t = Format.partsText p
        Assert.Contains("a.fs", t)
        Assert.Contains("b.fs", t)
        Assert.DoesNotContain("c.txt", t)
    | Refused e -> failwith ("glob should succeed: " + e)
    // grep finds the needle in text files, with file:line, skipping the binary
    match invoke "fs_grep" "{\"query\": \"needle\"}" with
    | Returned p ->
        let t = Format.partsText p
        Assert.Contains("a.fs:1:", t)   // found, attributed by file:line
        Assert.Contains("c.txt:1:", t)
        Assert.DoesNotContain("bin.fs", t) // the binary file was skipped, not dumped
    | Refused e -> failwith ("grep should succeed: " + e)
    // both refuse a root outside the grant
    match invoke "fs_grep" "{\"query\": \"x\", \"path\": \"/etc\"}" with
    | Refused msg -> Assert.Contains("not permitted", msg)
    | Returned _ -> failwith "a grep root outside the grant must be refused"

[<Fact>]
let ``net.fetch refuses no-network, off-allowlist hosts, blocked literal IPs, and bad URLs — never a fabricated success`` () =
    let store = storeDir ()
    let blobs = blobsIn ()
    let tools, _ = WorldTools.provision store blobs [ { kind = "net.fetch"; reads = []; writes = []; egress = [ "*.example.com" ]; timeoutSec = 5.0; command = ""; commandArgs = []; prefix = ""; unconfined = false } ]
    let reg = ToolRegistry.create tools
    let fetch (url: string) = (reg.invoke { tool = ToolRef "fetch"; args = Args url }).Result
    let mustRefuse label o = match o with Refused _ -> () | Returned _ -> failwith (label + ": must refuse, never fabricate a success")
    mustRefuse "off-allowlist" (fetch "https://evil.com/")
    mustRefuse "metadata literal IP" (fetch "http://169.254.169.254/")
    mustRefuse "non-http scheme" (fetch "file:///etc/passwd")
    mustRefuse "unparseable" (fetch "not a url")
    // a fetch tool granted no egress has no network at all
    let toolsNoNet, _ = WorldTools.provision store blobs [ { kind = "net.fetch"; reads = []; writes = []; egress = []; timeoutSec = 5.0; command = ""; commandArgs = []; prefix = ""; unconfined = false } ]
    match ((ToolRegistry.create toolsNoNet).invoke { tool = ToolRef "fetch"; args = Args "https://anything.example.com/" }).Result with
    | Refused msg -> Assert.Contains("no network", msg)
    | Returned _ -> failwith "a fetch tool with empty egress must have no network"

[<Fact>]
let ``run executes a program (unconfined — sandbox set aside) and refuses bad args; provisioning warns it is unconfined`` () =
    let work = tmpDir ()
    let tools, warnings = WorldTools.provision (storeDir ()) (blobsIn ()) [ { kind = "run"; reads = [ work ]; writes = [ work ]; egress = []; timeoutSec = 5.0; command = ""; commandArgs = []; prefix = ""; unconfined = true } ]
    Assert.True(warnings |> List.exists (fun w -> w.Contains "UNCONFINED"), "the owner must be warned run is unconfined")
    let reg = ToolRegistry.create tools
    match (reg.invoke { tool = ToolRef "run"; args = Args "{\"program\": \"/bin/echo\", \"argv\": [\"hi\"]}" }).Result with
    | Returned parts -> Assert.Contains("hi", Format.partsText parts) // it actually runs now
    | Refused e -> failwith ("run should execute, got Refused: " + e)
    match (reg.invoke { tool = ToolRef "run"; args = Args "{}" }).Result with
    | Refused msg -> Assert.Contains("bad args", msg)
    | Returned _ -> failwith "run with no program must refuse"

[<Fact>]
let ``run, run_async, run_poll are NOT registered without the unconfined opt-in`` () =
    let work = tmpDir ()
    let tools, warnings = WorldTools.provision (storeDir ()) (blobsIn ()) [ { kind = "run"; reads = [ work ]; writes = [ work ]; egress = []; timeoutSec = 5.0; command = ""; commandArgs = []; prefix = ""; unconfined = false } ]
    for name in [ "run"; "run_async"; "run_poll" ] do
        Assert.False(Map.containsKey name tools, name + " must not register without unconfined: true")
    Assert.True(warnings |> List.exists (fun w -> w.Contains "skipped"), "the owner must be told run was skipped")

[<Fact>]
let ``run_async starts a background program and run_poll reports its completion and output`` () =
    let work = tmpDir ()
    let tools, _ = WorldTools.provision (storeDir ()) (blobsIn ()) [ { kind = "run"; reads = [ work ]; writes = [ work ]; egress = []; timeoutSec = 5.0; command = ""; commandArgs = []; prefix = ""; unconfined = true } ]
    let reg = ToolRegistry.create tools
    let invoke name (args: string) = (reg.invoke { tool = ToolRef name; args = Args args }).Result
    // start a quick background program; run_async returns IMMEDIATELY with a handle
    let handle =
        match invoke "run_async" "{\"program\": \"/bin/echo\", \"argv\": [\"async-hi\"]}" with
        | Returned parts ->
            let t = Format.partsText parts
            Assert.Contains("handle: ", t)
            let after = t.Substring(t.IndexOf("handle: ") + "handle: ".Length)
            after.Substring(0, after.IndexOf ')') // the token between "handle: " and ")"
        | Refused e -> failwith ("run_async should start, got Refused: " + e)
    // poll until it has exited (echo finishes fast; bound the wait so a hang fails the test rather than spins forever)
    let mutable out = ""
    let mutable tries = 0
    while not (out.Contains "exited") && tries < 50 do
        System.Threading.Thread.Sleep 20
        (match invoke "run_poll" (sprintf "{\"handle\": \"%s\"}" handle) with Returned p -> out <- Format.partsText p | Refused e -> failwith e)
        tries <- tries + 1
    Assert.Contains("exited 0", out)
    Assert.Contains("async-hi", out)               // its output was captured
    // the finished run was cleared — a second poll no longer finds it
    match invoke "run_poll" (sprintf "{\"handle\": \"%s\"}" handle) with
    | Returned p -> Assert.Contains("no such run handle", Format.partsText p)
    | Refused e -> failwith e

[<Fact>]
let ``send delivers a message into the granted outbox, and refuses honestly with no transport`` () =
    let outbox = tmpDir ()
    let store = storeDir ()
    // a send grant with an outbox (its writes) → delivers
    let tools, _ = WorldTools.provision store (blobsIn ()) [ { kind = "send"; reads = []; writes = [ outbox ]; egress = []; timeoutSec = 5.0; command = ""; commandArgs = []; prefix = ""; unconfined = false } ]
    let reg = ToolRegistry.create tools
    match (reg.invoke { tool = ToolRef "send"; args = Args "{\"to\": \"ada\", \"body\": \"thinking of you\"}" }).Result with
    | Returned parts -> Assert.Contains("sent to ada", Format.partsText parts)
    | Refused e -> failwith ("send should deliver, got Refused: " + e)
    let dropped = Directory.GetFiles outbox
    Assert.Equal(1, dropped.Length)                                    // a message file landed in the outbox
    Assert.Contains("thinking of you", File.ReadAllText dropped.[0])   // ...carrying her message
    // bad args → refused, nothing dropped
    match (reg.invoke { tool = ToolRef "send"; args = Args "{\"to\": \"ada\"}" }).Result with
    | Refused msg -> Assert.Contains("bad args", msg)
    | Returned _ -> failwith "send with no body must refuse"
    // a send grant with NO outbox (no writes) → honest no-transport refusal
    let noTransport, _ = WorldTools.provision store (blobsIn ()) [ { kind = "send"; reads = []; writes = []; egress = []; timeoutSec = 5.0; command = ""; commandArgs = []; prefix = ""; unconfined = false } ]
    match ((ToolRegistry.create noTransport).invoke { tool = ToolRef "send"; args = Args "{\"to\": \"ada\", \"body\": \"hi\"}" }).Result with
    | Refused msg -> Assert.Contains("no transport", msg)
    | Returned _ -> failwith "send with no outbox must refuse honestly"

// ================= Mcp: mounting an external MCP server over a fake in-memory transport =================

// A minimal in-memory MCP server: handles initialize / tools/list / tools/call (echo + an image tool), so the
// client can be exercised without spawning a process.
let private fakeMcpServer () : Mcp.Transport =
    let toServer = System.Threading.Channels.Channel.CreateUnbounded<string>()
    let toClient = System.Threading.Channels.Channel.CreateUnbounded<string>()
    let serve () =
        task {
            let mutable go = true
            while go do
                let! ok = toServer.Reader.WaitToReadAsync().AsTask()
                if not ok then
                    go <- false
                else
                    let! line = toServer.Reader.ReadAsync().AsTask()
                    use doc = JsonDocument.Parse line
                    let root = doc.RootElement
                    let idOpt = match root.TryGetProperty "id" with true, v when v.ValueKind = JsonValueKind.Number -> Some(v.GetInt32()) | _ -> None
                    let method = match root.TryGetProperty "method" with true, m -> m.GetString() | _ -> ""
                    let respond (resultJson: string) =
                        match idOpt with
                        | Some id -> toClient.Writer.TryWrite(sprintf """{"jsonrpc":"2.0","id":%d,"result":%s}""" id resultJson) |> ignore
                        | None -> ()
                    match method with
                    | "initialize" -> respond """{"protocolVersion":"2025-06-18","capabilities":{},"serverInfo":{"name":"fake","version":"1"}}"""
                    | "notifications/initialized" -> () // no id, no response
                    | "tools/list" -> respond """{"tools":[{"name":"echo","description":"echoes its args"},{"name":"pic","description":"returns an image"},{"name":"boom","description":"fails"}]}"""
                    | "tools/call" ->
                        let p = root.GetProperty "params"
                        let name = p.GetProperty("name").GetString()
                        let argsRaw = (p.GetProperty "arguments").GetRawText()
                        if name = "echo" then respond (sprintf """{"content":[{"type":"text","text":%s}]}""" (JsonSerializer.Serialize("echoed: " + argsRaw)))
                        elif name = "pic" then respond (sprintf """{"content":[{"type":"image","data":"%s","mimeType":"image/png"}]}""" (Convert.ToBase64String [| 0x89uy; 0x50uy; 0x4euy; 0x47uy |]))
                        else respond """{"content":[{"type":"text","text":"the tool failed"}],"isError":true}"""
                    | _ -> ()
        }
    serve () |> ignore
    { send = (fun line -> toServer.Writer.TryWrite line |> ignore; Task.FromResult())
      receive =
        (fun () ->
            task {
                let! ok = toClient.Reader.WaitToReadAsync().AsTask()
                if not ok then return None
                else
                    let! l = toClient.Reader.ReadAsync().AsTask()
                    return Some l
            })
      dispose = (fun () -> toServer.Writer.TryComplete() |> ignore; toClient.Writer.TryComplete() |> ignore) }

let private mountFake prefix =
    match (Mcp.mount (blobsIn ()) prefix (TimeSpan.FromSeconds 10.0) (fakeMcpServer ())).Result with
    | Some r -> r
    | None -> failwith "mount should succeed against the fake server"

[<Fact>]
let ``Mcp.mount lists a server's tools (namespaced) and proxies calls, mapping text and image results (multimodal)`` () =
    let entries, client = mountFake "test"
    let reg = ToolRegistry.create (Map.ofList entries)
    let names = (reg.catalog ()).tools |> List.map (fun s -> s.tool)
    Assert.Contains(ToolRef "test.echo", names) // namespaced "<prefix>.<tool>"
    Assert.Contains(ToolRef "test.pic", names)
    match (reg.invoke { tool = ToolRef "test.echo"; args = Args "{\"msg\":\"hi\"}" }).Result with
    | Returned parts -> Assert.Contains("echoed", Format.partsText parts) // the result is quarantined as a Returned
    | Refused e -> failwith ("echo should return: " + e)
    match (reg.invoke { tool = ToolRef "test.pic"; args = Args "{}" }).Result with
    | Returned [ Image _ ] -> () // an image block becomes a native Image part
    | _ -> failwith "an image result must map to an Image part"
    client.dispose ()

[<Fact>]
let ``Mcp client matches concurrent calls to their own responses by id`` () =
    let entries, client = mountFake "t"
    let reg = ToolRegistry.create (Map.ofList entries)
    let a = reg.invoke { tool = ToolRef "t.echo"; args = Args "{\"n\":1}" }
    let b = reg.invoke { tool = ToolRef "t.echo"; args = Args "{\"n\":2}" }
    Task.WhenAll(a, b).Wait()
    let txt = function Returned ps -> Format.partsText ps | Refused r -> r
    Assert.Contains("\"n\":1", txt a.Result) // each call got ITS OWN args back — responses matched by id, not crossed
    Assert.Contains("\"n\":2", txt b.Result)
    client.dispose ()

[<Fact>]
let ``Mcp maps a tool's isError result to an opaque Returned (the tool's own failure), never a boundary Refused`` () =
    let entries, client = mountFake "t"
    let reg = ToolRegistry.create (Map.ofList entries)
    match (reg.invoke { tool = ToolRef "t.boom"; args = Args "{}" }).Result with
    | Returned parts -> Assert.Contains("the tool failed", Format.partsText parts) // she sees the error, attributed/untrusted
    | Refused _ -> failwith "an MCP isError is the tool's own failure (Returned), not a boundary Refused"
    client.dispose ()

[<Fact>]
let ``Mcp.mount returns None (no hang) when the server never answers within the timeout`` () =
    // a transport whose server never responds — mount must time out to None, dispose the transport, and not hang.
    let silent: Mcp.Transport =
        { send = (fun _ -> Task.FromResult())
          receive =
            (fun () ->
                task {
                    do! Task.Delay 60000
                    return None
                }) // never delivers a line in time
          dispose = (fun () -> ()) }
    let r = (Mcp.mount (blobsIn ()) "x" (TimeSpan.FromMilliseconds 200.0) silent).Result
    Assert.True(Option.isNone r, "a silent server must time out to None, never hang or mount")

[<Fact>]
let ``Mcp call fails fast (does not hang) once the transport is closed`` () =
    let entries, client = mountFake "t"
    let reg = ToolRegistry.create (Map.ofList entries)
    client.dispose () // close the transport
    System.Threading.Thread.Sleep 50 // let the reader observe the close and flip `closed`
    let faulted =
        try
            (reg.invoke { tool = ToolRef "t.echo"; args = Args "{}" }).Result |> ignore
            false
        with _ -> true
    Assert.True(faulted, "a call after the transport closed must fault, never hang")
