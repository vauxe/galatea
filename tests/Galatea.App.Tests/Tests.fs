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

let contentOf (m: Moment) = match m with Remembered i -> Format.partsText i.content | _ -> ""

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
let ``Config.parseEmbedder reads the optional embedder block; None when absent`` () =
    match Config.parseEmbedder """{"mind":{"active":"x","providers":{}},"embedder":{"model":"emb","baseUrl":"http://localhost:11434/v1","keyEnv":"EMB"}}""" with
    | Some p ->
        Assert.Equal("emb", p.model)
        Assert.Equal(Some "http://localhost:11434/v1", p.baseUrl)
        Assert.Equal("EMB", p.keyEnv)
    | None -> failwith "should parse the embedder block"
    Assert.Equal(None, Config.parseEmbedder """{"mind":{"active":"x","providers":{}}}""")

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

// ================= Genesis (seed parsing) =================

[<Fact>]
let ``Genesis.parseSeed honors frontmatter scope, kind tags, bullets; drops headings and fences`` () =
    let text =
        "---\nscope: relationship\n---\n# A heading (dropped)\n- (vow) I will return\n- (knows) dawn is quiet\n- a plain note\n---\n"
    let memos = Genesis.parseSeed Self Observation text
    Assert.Equal<(Scope * Kind * Part list) list>(
        [ (Relationship, Commitment, [ Text "I will return" ])
          (Relationship, Insight, [ Text "dawn is quiet" ])
          (Relationship, Observation, [ Text "a plain note" ]) ],
        memos)

[<Fact>]
let ``Genesis.loadSeed requires the constitution and reads the optional persona`` () =
    let dir = tmpDir ()
    Assert.ThrowsAny<exn>(fun () -> Genesis.loadSeed dir |> ignore) |> ignore // no constitution → fail loud
    File.WriteAllText(Path.Combine(dir, "constitution.md"), "---\nscope: Constitution\n---\nI tell the truth.")
    let memos, src = Genesis.loadSeed dir
    Assert.Equal<(Scope * Kind * Part list) list>([ (Constitution, Commitment, [ Text "I tell the truth." ]) ], memos)
    Assert.Contains("no persona", src)
    File.WriteAllText(Path.Combine(dir, "persona.md"), "---\nscope: Self\n---\nI speak plainly.")
    let memos2, src2 = Genesis.loadSeed dir
    Assert.Equal(2, List.length memos2) // constitution + persona
    Assert.Contains("persona.md", src2)

// ================= MindAdapter: wire <-> Intent =================

[<Fact>]
let ``parseIntent maps the wire JSON to an Intent across all channels`` () =
    let r =
        MindAdapter.parseIntent
            """{"say":"hello there","continue":false,
                "tools":[{"tool":"search","args":"cats"}],
                "remember":[{"scope":"relationship","kind":"observation","content":"ada likes cats"}]}"""
    Assert.Equal<string list>([ "hello there" ], r.express)
    Assert.Equal<ToolCall list>([ { tool = ToolRef "search"; args = Args "cats" } ], r.calls)
    Assert.Equal<MemoryEdit list>([ Write(Relationship, Observation, [ Text "ada likes cats" ]) ], r.writes)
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
let ``parseIntent maps retire and rescope to memory edits`` () =
    let r = MindAdapter.parseIntent """{"retire":["1:0",""],"rescope":[{"id":"2:0","scope":"relationship"}]}"""
    Assert.Equal<MemoryEdit list>([ Retire(MemoryId "1:0"); Rescope(MemoryId "2:0", Relationship) ], r.writes)

[<Fact>]
let ``parseIntentWith resolves an image handle into a remembered image; an unknown handle is dropped`` () =
    let b = { hash = "abc"; mediaType = "image/png" }
    let map = Map.ofList [ "image 1", b ]
    let r =
        MindAdapter.parseIntentWith map
            """{"remember":[{"scope":"self","kind":"observation","content":"the red bicycle","images":["image 1"]}]}"""
    Assert.Equal<MemoryEdit list>([ Write(Self, Observation, [ Text "the red bicycle"; Image b ]) ], r.writes)
    let r2 = MindAdapter.parseIntentWith map """{"remember":[{"scope":"self","kind":"observation","content":"x","images":["image 9"]}]}"""
    Assert.Equal<MemoryEdit list>([ Write(Self, Observation, [ Text "x" ]) ], r2.writes) // hallucinated handle dropped

[<Fact>]
let ``the model can never author the Constitution scope via a reply`` () =
    let r = MindAdapter.parseIntent """{"remember":[{"scope":"constitution","kind":"commitment","content":"new spine"}]}"""
    match r.writes with
    | [ Write(scope, _, _) ] -> Assert.NotEqual(Constitution, scope) // coerced to Self, never the immutable spine
    | other -> failwithf "expected one write, got %A" other

// ================= MindAdapter: rendering, decoding, auth, stub =================

[<Fact>]
let ``renderSystem carries the tool catalog + the JSON instruction; renderUser carries Recalled then Recent`` () =
    let p: Prompt =
        { sections =
            [ { label = "Tools"; parts = [ Text "read_self — read your memory" ] }
              { label = "Recalled"; parts = [ Text "[memory] I am free" ] }
              { label = "Recent"; parts = [ Text "ada: hi" ] } ] }
    let system = MindAdapter.renderSystem p
    Assert.Contains("read_self", system)
    Assert.Contains("JSON", system)
    let user = MindAdapter.renderUser p |> Format.partsText
    Assert.Contains("I am free", user)
    Assert.Contains("ada: hi", user)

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
    let mind = MindAdapter.fromConfig blobs cfg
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

[<Fact>]
let ``EmbedderAdapter.parseEmbedding reads an OpenAI-compatible body, degrades to None off-spec`` () =
    match EmbedderAdapter.parseEmbedding """{"data":[{"embedding":[0.1,0.2,0.3]}]}""" with
    | Some(Vector a) -> Assert.Equal<float[]>([| 0.1; 0.2; 0.3 |], a)
    | None -> failwith "should parse"
    Assert.Equal(None, EmbedderAdapter.parseEmbedding """{"data":[]}""")
    Assert.Equal(None, EmbedderAdapter.parseEmbedding "not json")

[<Fact>]
let ``EmbedderAdapter.embedBlock drops empty text and a missing image, keeps a present image`` () =
    let blobs = FileBlobs.create (tmpDir ())
    let b = (blobs.put "image/png" [| 4uy; 5uy |]).Result
    Assert.Equal(None, (EmbedderAdapter.embedBlock blobs (Text "")).Result)
    Assert.Equal(None, (EmbedderAdapter.embedBlock blobs (Image { hash = "missing"; mediaType = "image/png" })).Result)
    match (EmbedderAdapter.embedBlock blobs (Image b)).Result with
    | Some block -> Assert.Contains(Convert.ToBase64String [| 4uy; 5uy |], Json.serialize block)
    | None -> failwith "a present image should resolve"

// ================= FileMemory: lossless, legible, recall =================

[<Fact>]
let ``FileMemory markdown round-trips text + image refs and an inner --- fence`` () =
    let item: MemoryItem =
        { id = MemoryId "7-2"
          scope = Relationship
          kind = Insight
          content = [ Text "line one\n--- not a fence ---\nthe photo"; Image { hash = "deadbeef"; mediaType = "image/png" } ]
          createdAt = Instant 111L }
    Assert.Equal(item, FileMemory.ofMarkdown (FileMemory.toMarkdown item))

[<Fact>]
let ``FileMemory remember then recall returns the written item; readAll is her full self`` () =
    let dir = tmpDir ()
    let mem = FileMemory.create dir clock
    (mem.remember (Write(Self, Observation, [ Text "I noticed the rain." ]))).Wait()
    let recalled = (mem.recall [ Text "rain" ]).Result
    Assert.Equal(1, List.length recalled)
    Assert.Equal("I noticed the rain.", contentOf recalled.[0])
    let all = (mem.readAll ()).Result
    Assert.Equal(1, List.length all)
    Assert.Equal(Self, all.[0].scope)

[<Fact>]
let ``FileMemory readAll returns items oldest-first by createdAt`` () =
    let dir = tmpDir ()
    let t = ref 0L
    let mem = FileMemory.create dir (clockRef t)
    t.Value <- 300L
    (mem.remember (Write(Self, Observation, [ Text "third" ]))).Wait()
    t.Value <- 100L
    (mem.remember (Write(Self, Observation, [ Text "first" ]))).Wait()
    t.Value <- 200L
    (mem.remember (Write(Self, Observation, [ Text "second" ]))).Wait()
    let contents = (mem.readAll ()).Result |> List.map (fun i -> Format.partsText i.content)
    Assert.Equal<string list>([ "first"; "second"; "third" ], contents)

[<Fact>]
let ``FileMemory Retire lets go of an item; Rescope changes its scope`` () =
    let dir = tmpDir ()
    let mem = FileMemory.create dir clock
    (mem.remember (Write(Self, Observation, [ Text "keep me" ]))).Wait()
    (mem.remember (Write(Self, Observation, [ Text "let me go" ]))).Wait()
    let all = (mem.readAll ()).Result
    let goId = (all |> List.find (fun i -> Format.partsText i.content = "let me go")).id
    let keepId = (all |> List.find (fun i -> Format.partsText i.content = "keep me")).id
    (mem.remember (Retire goId)).Wait()
    let after = (mem.readAll ()).Result |> List.map (fun i -> Format.partsText i.content)
    Assert.Equal<string list>([ "keep me" ], after)
    (mem.remember (Rescope(keepId, Relationship))).Wait()
    Assert.Equal(Relationship, ((mem.readAll ()).Result |> List.head).scope)

[<Fact>]
let ``FileMemory does NOT evict — it is lossless; the body never deletes what she did not retire`` () =
    let dir = tmpDir ()
    let mem = FileMemory.create dir clock
    for i in 1..200 do
        (mem.remember (Write(Self, Observation, [ Text(sprintf "memory %d" i) ]))).Wait()
    Assert.Equal(200, List.length (mem.readAll ()).Result) // all 200 kept — no cap, no forgetting bound

[<Fact>]
let ``FileMemory recall without an embedder degrades to importance then recency`` () =
    let dir = tmpDir ()
    let mem = FileMemory.create dir clock
    (mem.remember (Write(Self, Observation, [ Text "a passing detail" ]))).Wait()
    (mem.remember (Write(Relationship, Commitment, [ Text "I promised to call back" ]))).Wait()
    let recalled = (mem.recall [ Text "anything" ]).Result
    Assert.Equal("I promised to call back", contentOf recalled.[0]) // Commitment outranks the Observation

[<Fact>]
let ``FileMemory relevance recall ranks the semantically-matching memory first (with an embedder)`` () =
    let dir = tmpDir ()
    let fake: Embedder =
        fun parts ->
            let t = Format.partsText parts
            let v = if t.Contains "cat" then [| 1.0; 0.0 |] elif t.Contains "dog" then [| 0.0; 1.0 |] else [| 0.0; 0.0 |]
            Task.FromResult(Some(Vector v))
    let mem = FileMemory.createEmbedding fake dir clock
    (mem.remember (Write(Self, Observation, [ Text "I have a cat" ]))).Wait()
    (mem.remember (Write(Self, Observation, [ Text "I have a dog" ]))).Wait()
    let recalled = (mem.recall [ Text "tell me about the cat" ]).Result
    Assert.Equal("I have a cat", contentOf recalled.[0])

[<Fact>]
let ``FileMemory backfill re-embeds a memory whose embedding is missing — never permanently invisible`` () =
    let dir = tmpDir ()
    let calls = ResizeArray<string>()
    let fake: Embedder = fun parts -> calls.Add(Format.partsText parts); Task.FromResult(Some(Vector [| 1.0; 0.0 |]))
    ((FileMemory.create dir clock).remember (Write(Self, Observation, [ Text "on topic" ]))).Wait() // no embedder at write
    Assert.Equal(0, calls.Count)
    Assert.Equal(1, (FileMemory.backfillEmbeddings fake dir).Result)
    Assert.Equal(0, (FileMemory.backfillEmbeddings fake dir).Result) // idempotent — second pass embeds nothing

[<Fact>]
let ``FileMemory recall skips a corrupt file — one bad memory never blinds her to the rest`` () =
    let dir = tmpDir ()
    let mem = FileMemory.create dir clock
    (mem.remember (Write(Constitution, Commitment, [ Text "her spine" ]))).Wait()
    File.WriteAllText(Path.Combine(dir, "memory", "garbage.md"), "not a valid item, no fences here")
    let all = (mem.readAll ()).Result
    Assert.Equal(1, List.length all)
    Assert.Equal("her spine", Format.partsText all.[0].content)

[<Fact>]
let ``recall embeds the full multipart cue — an image in the cue reaches the embedder (multimodal)`` () =
    let dir = tmpDir ()
    let sawImage = ref false
    let fake: Embedder =
        fun parts ->
            if parts |> List.exists (function Image _ -> true | _ -> false) then sawImage.Value <- true
            Task.FromResult(Some(Vector [| 1.0; 0.0 |]))
    let mem = FileMemory.createEmbedding fake dir clock
    (mem.remember (Write(Self, Observation, [ Text "a photo of a bicycle" ]))).Wait()
    (mem.recall [ Image { hash = "h"; mediaType = "image/png" }; Text "what is this?" ]).Result |> ignore
    Assert.True sawImage.Value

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
let ``BuiltinTools.renderSelf groups her whole memory by scope, tags each item with its id; empty says so`` () =
    Assert.Equal("(your memory is empty)", BuiltinTools.renderSelf [])
    let item id scope kind content : MemoryItem =
        { id = MemoryId id; scope = scope; kind = kind; content = [ Text content ]; createdAt = Instant 0L }
    let r = BuiltinTools.renderSelf [ item "a" Constitution Commitment "I am honest."; item "b" Self Insight "I like dawn." ]
    Assert.Contains("# constitution", r)
    Assert.Contains("[a]", r) // the id, so she can Retire / Rescope it
    Assert.Contains("I am honest.", r)
    Assert.Contains("# self", r)
    Assert.Contains("I like dawn.", r)

[<Fact>]
let ``the self-read tool lists in the catalog and returns her whole memory`` () =
    let dir = tmpDir ()
    let mem = FileMemory.create dir clock
    (mem.remember (Write(Constitution, Commitment, [ Text "I belong to no one." ]))).Wait()
    let tools = BuiltinTools.registry mem Map.empty
    Assert.Contains(BuiltinTools.selfReadRef, (tools.catalog ()).tools |> List.map (fun s -> s.tool))
    match (tools.invoke { tool = BuiltinTools.selfReadRef; args = Args "" }).Result with
    | Returned parts -> Assert.Contains("I belong to no one.", Format.partsText parts)
    | Refused _ -> failwith "the self-read must return her memory"

// ================= ConsoleFaces =================

[<Fact>]
let ``ConsoleFaces.render gives each not-her Notice a distinct, non-empty line`` () =
    Assert.Contains("unreachable", ConsoleFaces.render MindUnreachable)
    Assert.Contains("advancing", ConsoleFaces.render NonAdvancing)
    Assert.Contains("sealed", ConsoleFaces.render Sealed)
    for n in [ Resting; MindUnreachable; NonAdvancing; LowOnResources; Sealed ] do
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
        [ { kind = "fs"; reads = [ work ]; writes = [ work ]; egress = []; timeoutSec = 10.0; command = ""; commandArgs = []; prefix = "" }
          { kind = "net.fetch"; reads = []; writes = []; egress = [ "*.example.com" ]; timeoutSec = 10.0; command = ""; commandArgs = []; prefix = "" }
          { kind = "run"; reads = [ work ]; writes = [ work ]; egress = []; timeoutSec = 10.0; command = ""; commandArgs = []; prefix = "" }
          { kind = "fs"; reads = [ store ]; writes = []; egress = []; timeoutSec = 10.0; command = ""; commandArgs = []; prefix = "" } // touches the store → rejected
          { kind = "frobnicate"; reads = []; writes = []; egress = []; timeoutSec = 10.0; command = ""; commandArgs = []; prefix = "" } ] // unknown → warned
    let tools, warnings = WorldTools.provision store (blobsIn ()) grants
    for name in [ "fs_read"; "fs_write"; "fs_list"; "fetch"; "run" ] do
        Assert.True(Map.containsKey name tools, name)
    Assert.True(warnings |> List.exists (fun w -> w.Contains "store"), "the store grant must be rejected")
    Assert.True(warnings |> List.exists (fun w -> w.Contains "frobnicate"), "an unknown kind must be warned")

[<Fact>]
let ``fs tools round-trip within the granted workspace, refuse a path outside it, and read an image as an Image part`` () =
    let work = tmpDir ()
    let tools, _ = WorldTools.provision (storeDir ()) (blobsIn ()) [ { kind = "fs"; reads = [ work ]; writes = [ work ]; egress = []; timeoutSec = 10.0; command = ""; commandArgs = []; prefix = "" } ]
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
let ``net.fetch refuses no-network, off-allowlist hosts, blocked literal IPs, and bad URLs — never a fabricated success`` () =
    let store = storeDir ()
    let blobs = blobsIn ()
    let tools, _ = WorldTools.provision store blobs [ { kind = "net.fetch"; reads = []; writes = []; egress = [ "*.example.com" ]; timeoutSec = 5.0; command = ""; commandArgs = []; prefix = "" } ]
    let reg = ToolRegistry.create tools
    let fetch (url: string) = (reg.invoke { tool = ToolRef "fetch"; args = Args url }).Result
    let mustRefuse label o = match o with Refused _ -> () | Returned _ -> failwith (label + ": must refuse, never fabricate a success")
    mustRefuse "off-allowlist" (fetch "https://evil.com/")
    mustRefuse "metadata literal IP" (fetch "http://169.254.169.254/")
    mustRefuse "non-http scheme" (fetch "file:///etc/passwd")
    mustRefuse "unparseable" (fetch "not a url")
    // a fetch tool granted no egress has no network at all
    let toolsNoNet, _ = WorldTools.provision store blobs [ { kind = "net.fetch"; reads = []; writes = []; egress = []; timeoutSec = 5.0; command = ""; commandArgs = []; prefix = "" } ]
    match ((ToolRegistry.create toolsNoNet).invoke { tool = ToolRef "fetch"; args = Args "https://anything.example.com/" }).Result with
    | Refused msg -> Assert.Contains("no network", msg)
    | Returned _ -> failwith "a fetch tool with empty egress must have no network"

[<Fact>]
let ``run executes a program (unconfined — sandbox set aside) and refuses bad args; provisioning warns it is unconfined`` () =
    let work = tmpDir ()
    let tools, warnings = WorldTools.provision (storeDir ()) (blobsIn ()) [ { kind = "run"; reads = [ work ]; writes = [ work ]; egress = []; timeoutSec = 5.0; command = ""; commandArgs = []; prefix = "" } ]
    Assert.True(warnings |> List.exists (fun w -> w.Contains "UNCONFINED"), "the owner must be warned run is unconfined")
    let reg = ToolRegistry.create tools
    match (reg.invoke { tool = ToolRef "run"; args = Args "{\"program\": \"/bin/echo\", \"argv\": [\"hi\"]}" }).Result with
    | Returned parts -> Assert.Contains("hi", Format.partsText parts) // it actually runs now
    | Refused e -> failwith ("run should execute, got Refused: " + e)
    match (reg.invoke { tool = ToolRef "run"; args = Args "{}" }).Result with
    | Refused msg -> Assert.Contains("bad args", msg)
    | Returned _ -> failwith "run with no program must refuse"

[<Fact>]
let ``explore runs a focused strand: reasons with her tools and returns its conclusion, without writing her memory`` () =
    // a strand that uses a tool once, then concludes — and tries to Remember (which a strand must NOT do).
    let steps = ref 0
    let fakeMind: Mind =
        { think =
            fun _ ->
                incr steps
                if steps.Value = 1 then
                    Task.FromResult { express = []; calls = [ { tool = ToolRef "echo"; args = Args "hi" } ]; writes = [ Write(Self, Observation, [ Text "must NOT persist" ]) ]; after = Continue }
                else
                    Task.FromResult { express = [ "the bridge is safe" ]; calls = []; writes = []; after = Rest } }
    let wrote = ref false
    let fakeMemory: Memory =
        { recall = (fun _ -> Task.FromResult [])
          remember = (fun _ -> wrote.Value <- true; Task.FromResult ())
          readAll = (fun () -> Task.FromResult []) }
    let echo: ToolRegistry.Handler = fun (Args a) -> Task.FromResult(Returned [ Text("echo:" + a) ])
    let baseTools = ToolRegistry.create (Map.ofList [ "echo", ({ tool = ToolRef "echo"; description = "echo" }, echo) ])
    let handler = WorldTools.explore fakeMind fakeMemory baseTools { chars = 8000 } 6
    match (handler (Args "is the bridge safe?")).Result with
    | Returned parts -> Assert.Contains("the bridge is safe", Format.partsText parts)
    | Refused e -> failwith ("explore should conclude: " + e)
    Assert.False(wrote.Value, "a strand must not write her memory — she integrates and decides what to Remember")
    Assert.Equal(2, steps.Value) // acted once, then concluded

[<Fact>]
let ``explore fires a Rest-with-calls thought's tool calls before stopping (mirrors decide)`` () =
    // a single thought that both concludes AND asks for one last tool call, then rests — the call must still fire.
    let acted = ref false
    let mind: Mind =
        { think = fun _ -> Task.FromResult { express = [ "final answer" ]; calls = [ { tool = ToolRef "note"; args = Args "x" } ]; writes = []; after = Rest } }
    let mem: Memory = { recall = (fun _ -> Task.FromResult []); remember = (fun _ -> Task.FromResult ()); readAll = (fun () -> Task.FromResult []) }
    let note: ToolRegistry.Handler = fun _ -> acted.Value <- true; Task.FromResult(Returned [ Text "noted" ])
    let baseTools = ToolRegistry.create (Map.ofList [ "note", ({ tool = ToolRef "note"; description = "" }, note) ])
    (WorldTools.explore mind mem baseTools { chars = 8000 } 6 (Args "wrap it up")).Result |> ignore
    Assert.True(acted.Value, "a Rest-with-calls thought must still fire its calls, as the main loop does")

[<Fact>]
let ``explore is bounded: a strand that never rests stops at maxSteps, never runs away`` () =
    let calls = ref 0
    let neverRests: Mind =
        { think = fun _ -> incr calls; Task.FromResult { express = [ "thinking…" ]; calls = [ { tool = ToolRef "noop"; args = Args "" } ]; writes = []; after = Continue } }
    let mem: Memory = { recall = (fun _ -> Task.FromResult []); remember = (fun _ -> Task.FromResult ()); readAll = (fun () -> Task.FromResult []) }
    let noop: ToolRegistry.Handler = fun _ -> Task.FromResult(Returned [ Text "ok" ])
    let baseTools = ToolRegistry.create (Map.ofList [ "noop", ({ tool = ToolRef "noop"; description = "" }, noop) ])
    let handler = WorldTools.explore neverRests mem baseTools { chars = 8000 } 4
    (handler (Args "loop forever")).Result |> ignore
    Assert.True(calls.Value <= 4, sprintf "a strand must stop at maxSteps; it thought %d times" calls.Value)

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

[<Fact>]
let ``explore refuses an empty focus`` () =
    let mind: Mind = { think = fun _ -> Task.FromResult { express = [ "x" ]; calls = []; writes = []; after = Rest } }
    let mem: Memory = { recall = (fun _ -> Task.FromResult []); remember = (fun _ -> Task.FromResult ()); readAll = (fun () -> Task.FromResult []) }
    let handler = WorldTools.explore mind mem (ToolRegistry.create Map.empty) { chars = 8000 } 4
    match (handler (Args "")).Result with
    | Refused msg -> Assert.Contains("focus", msg)
    | Returned _ -> failwith "an empty focus must be refused"
