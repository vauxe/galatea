module Galatea.Runtime.Tests

open System
open System.IO
open System.Threading.Tasks
open System.Threading.Channels
open System.Collections.Generic
open Xunit
open Galatea.Core
open Galatea.Runtime

// ---- fixtures ----

let now0 = Instant 1000L
let cat0: ToolCatalog = { tools = [] }
let s0 = State.initial now0 cat0
let stim text = { source = Person(PersonId "ada"); content = [ Text text ] }
let clock: Clock = { now = (fun () -> now0) }
/// A no-op Blobs for tests that never resolve media (the stub path ignores it).
let noBlobs: Blobs = { put = (fun mt _ -> Task.FromResult { hash = "x"; mediaType = mt }); get = (fun _ -> Task.FromResult None) }

let tmpDir () =
    let d = Path.Combine(Path.GetTempPath(), "galatea-test-" + Guid.NewGuid().ToString("N"))
    Store.init d
    d

/// An in-memory Memory keyed by the shell-provided seq-derived write-id: re-applying a fold's Remember
/// (same id) overwrites rather than duplicates — which is what makes tail-replay safe. Returns the
/// backing dict (id -> Memo) + the port.
let memStore () =
    let d = Dictionary<string, Memo>()
    let mem: Memory =
        { recall = (fun _ -> Task.FromResult { items = [] })
          remember =
            fun id m ->
                d.[id] <- m
                Task.FromResult(()) }
    d, mem

let commit dir mem wm ev st effs = (Persistence.commit dir mem wm ev st effs).Result
let recover dir mem = (Persistence.recover dir mem (fun () -> s0)).Result

// ================= JSON round-trip =================

[<Fact>]
let ``Event round-trips through JSON`` () =
    let ev = Arrived(Perceived(stim "hi"))
    Assert.Equal(ev, Json.deserialize<Event>(Json.serialize ev))

[<Fact>]
let ``a rich State round-trips through JSON`` () =
    let s =
        { s0 with
            reqCounter = 3
            recentTurns = [ Heard(stim "x"); Said { text = "y" }; Noted "tool: ok" ]
            pending = Map.ofList [ (1, AwaitingThink 1) ]
            turns = Map.ofList [ (1, { id = 1; recollections = []; outstanding = 1; steps = 7; isOpen = false }) ] }
    Assert.Equal(s, Json.deserialize<State>(Json.serialize s))

[<Fact>]
let ``an Effect with a structured Prompt round-trips`` () =
    let eff = Think(Req 1, { sections = [ { label = "Constitution"; parts = [ Text "I am a made being." ] } ] })
    Assert.Equal(eff, Json.deserialize<Effect>(Json.serialize eff))

[<Fact>]
let ``a Perceived carrying an image Blob round-trips through the ledger JSON`` () =
    // the durability invariant the feature leans on: a multipart Perceived with a Blob ref is journaled and
    // re-folded on recovery, so it must survive the F#-DU ledger path — pin the Image/Blob union case, not only Text.
    let ev =
        Arrived(
            Perceived
                { source = Person(PersonId "ada")
                  content = [ Image { hash = "abc123"; mediaType = "image/png" }; Text "what is this?" ] })
    Assert.Equal(ev, Json.deserialize<Event>(Json.serialize ev))

// ================= Store =================

[<Fact>]
let ``ledger append then readLedgerAfter returns only events past the watermark`` () =
    let dir = tmpDir ()
    Store.appendEvent dir 1 (Arrived(Tick(Instant 1L)))
    Store.appendEvent dir 2 (Arrived(Perceived(stim "a")))
    Assert.Equal(2, (Store.readLedgerAfter dir 0).Length)
    Assert.Equal<int list>([ 2 ], Store.readLedgerAfter dir 1 |> List.map (fun r -> r.seq))

[<Fact>]
let ``snapshot writes and reads back with its watermark`` () =
    let dir = tmpDir ()
    Store.writeSnapshot dir 5 { s0 with reqCounter = 9 }
    match Store.readSnapshot dir with
    | Some s ->
        Assert.Equal(5, s.watermark)
        Assert.Equal(9, s.state.reqCounter)
    | None -> failwith "no snapshot"

[<Fact>]
let ``outbox insert is idempotent — never resets an existing entry's status`` () =
    let dir = tmpDir ()
    let e = { id = "1:0"; effect = Express(Says { text = "hi" }); status = OutboxStatus.Pending }
    Store.putOutboxIfAbsent dir e
    Store.updateOutbox dir { e with status = Done }
    Store.putOutboxIfAbsent dir e // must NOT reset to Pending
    Assert.Equal(Done, (Store.readOutbox dir |> List.head).status)

[<Fact>]
let ``readOutbox returns entries in (seq, index) emission order, not filesystem order`` () =
    let dir = tmpDir ()
    // insert out of order, including a multi-digit seq that would mis-sort lexically (10 before 2)
    for id in [ "1:1"; "1:0"; "10:0"; "2:0" ] do
        Store.putOutboxIfAbsent dir { id = id; effect = Express(Says { text = id }); status = OutboxStatus.Pending }
    Assert.Equal<string list>([ "1:0"; "1:1"; "2:0"; "10:0" ], Store.readOutbox dir |> List.map (fun e -> e.id))

[<Fact>]
let ``a torn final ledger line is dropped; the good record survives`` () =
    let dir = tmpDir ()
    Store.appendEvent dir 1 (Arrived(Tick(Instant 1L)))
    File.AppendAllText(Store.ledgerPath dir, "{ half-written torn record")
    let recs = Store.readLedgerAfter dir 0
    Assert.Equal(1, recs.Length)

// ================= commit =================

[<Fact>]
let ``commit appends the event, snapshots state', and enqueues result-bearing effects`` () =
    let dir = tmpDir ()
    let _, mem = memStore ()
    let ev = Arrived(Perceived(stim "hello"))
    let state', effs = Decide.decide s0 ev // effs = [ Recall ... ]
    let seq = commit dir mem 0 ev state' effs
    Assert.Equal(1, seq)
    Assert.Equal(1, (Store.readLedgerAfter dir 0).Length)
    Assert.Equal(Some 1, Store.readSnapshot dir |> Option.map (fun s -> s.watermark))
    Assert.Equal(effs.Length, (Store.readOutbox dir).Length)

[<Fact>]
let ``commit applies a Remember to Memory with the fold (not via the outbox)`` () =
    let dir = tmpDir ()
    let store, mem = memStore ()
    let memo = { scope = Relationship; kind = Observation; content = [ Text "ada likes tea" ] }
    commit dir mem 0 (Arrived(Tick(Instant 1L))) s0 [ Remember memo ] |> ignore
    Assert.Equal(1, store.Count) // written to Memory
    Assert.Empty(Store.readOutbox dir) // Remember is not an outbox effect

// ================= recovery (the kill -9 story) =================

[<Fact>]
let ``recover on genesis returns the genesis state at watermark 0`` () =
    let dir = tmpDir ()
    let _, mem = memStore ()
    let wm, st = recover dir mem
    Assert.Equal(0, wm)
    Assert.Equal(s0, st)

[<Fact>]
let ``recover replays a committed-but-not-yet-snapshotted tail (crash between append and snapshot)`` () =
    let dir = tmpDir ()
    let _, mem = memStore ()
    let ev1 = Arrived(Perceived(stim "a"))
    let s1, e1 = Decide.decide s0 ev1
    commit dir mem 0 ev1 s1 e1 |> ignore // full commit → snapshot at 1
    // fold 2: simulate kill -9 AFTER the ledger append, BEFORE the snapshot
    let ev2 = Arrived(Perceived(stim "b"))
    let s2, _ = Decide.decide s1 ev2
    Store.appendEvent dir 2 ev2 // event durable; snapshot still at 1
    let wm, st = recover dir mem
    Assert.Equal(2, wm) // tail re-folded
    Assert.Equal(s2, st) // state rebuilt to include fold 2 — nothing lost

[<Fact>]
let ``distinct Remember folds get distinct seq-derived ids — not collapsed by content`` () =
    let dir = tmpDir ()
    let store, mem = memStore ()
    let memo = { scope = Relationship; kind = Observation; content = [ Text "noted" ] }
    commit dir mem 0 (Arrived(Tick(Instant 1L))) s0 [ Remember memo ] |> ignore // id 1:0
    commit dir mem 1 (Arrived(Tick(Instant 2L))) s0 [ Remember memo ] |> ignore // id 2:0
    Assert.Equal(2, store.Count) // two distinct writes kept distinct

[<Fact>]
let ``recovery re-applies a tail Remember under the same seq-derived id — no duplicate`` () =
    let dir = tmpDir ()
    let store, mem = memStore ()
    // drive a real Remember-producing turn: perceive → recall back → think back (with a write)
    let ev1 = Arrived(Perceived(stim "tea"))
    let s1, e1 = Decide.decide s0 ev1
    commit dir mem 0 ev1 s1 e1 |> ignore
    let recallReq = e1 |> List.choose (function Recall(rq, _) -> Some rq | _ -> None) |> List.head
    let ev2 = Replied(recallReq, Recalled { items = [] })
    let s2, e2 = Decide.decide s1 ev2
    commit dir mem 1 ev2 s2 e2 |> ignore
    let thinkReq = e2 |> List.choose (function Think(rq, _) -> Some rq | _ -> None) |> List.head
    let memo = { scope = Relationship; kind = Observation; content = [ Text "ada likes tea" ] }
    let ev3 = Replied(thinkReq, Thought { express = []; calls = []; writes = [ memo ] })
    let s3, e3 = Decide.decide s2 ev3
    commit dir mem 2 ev3 s3 e3 |> ignore // memory now holds the Remember (id 3:0)
    Assert.Equal(1, store.Count)
    // roll the snapshot back behind folds 2 and 3; recovery re-folds them (deterministic Req minting
    // means the re-folded Think gets the same Req, so fold 3's Thought still resolves → re-emits Remember)
    Store.writeSnapshot dir 0 s0
    recover dir mem |> ignore
    Assert.Equal(1, store.Count) // overwritten under id 3:0, not duplicated

[<Fact>]
let ``recover preserves a Started outbox entry (suspect on redrive, not reset)`` () =
    let dir = tmpDir ()
    let _, mem = memStore ()
    let ev1 = Arrived(Perceived(stim "a"))
    let s1, e1 = Decide.decide s0 ev1
    commit dir mem 0 ev1 s1 e1 |> ignore
    Store.updateOutbox dir { (Store.readOutbox dir |> List.head) with status = Started }
    Store.writeSnapshot dir 0 s0 // roll back so recovery re-folds fold 1
    recover dir mem |> ignore
    Assert.Equal(Started, (Store.readOutbox dir |> List.head).status)

[<Fact>]
let ``a non-finite float in State journals and round-trips without throwing`` () =
    let s = { s0 with idleBudget = infinity } // a float the core could carry
    let back = Json.deserialize<State>(Json.serialize s) // must not throw
    Assert.True(Double.IsInfinity back.idleBudget)
    let dir = tmpDir ()
    let _, mem = memStore ()
    commit dir mem 0 (Arrived(Tick(Instant 1L))) s [] |> ignore // the snapshot write is total
    Assert.Equal(1, (Store.readLedgerAfter dir 0).Length)

[<Fact>]
let ``pruneCompleted deletes only Done entries at-or-below the watermark`` () =
    let dir = tmpDir ()
    let mk id text = { id = id; effect = Express(Says { text = text }); status = OutboxStatus.Pending }
    Store.putOutboxIfAbsent dir (mk "1:0" "a")
    Store.putOutboxIfAbsent dir (mk "2:0" "b")
    Store.updateOutbox dir { mk "1:0" "a" with status = Done }
    Store.updateOutbox dir { mk "2:0" "b" with status = Done }
    Store.pruneCompleted dir 1 // only seq <= 1 is below the watermark and safe to drop
    Assert.Equal<string list>([ "2:0" ], Store.readOutbox dir |> List.map (fun e -> e.id))

[<Fact>]
let ``recover does not reset an already-done outbox entry (idempotent redrive, at-least-once)`` () =
    let dir = tmpDir ()
    let _, mem = memStore ()
    let ev1 = Arrived(Perceived(stim "a"))
    let s1, e1 = Decide.decide s0 ev1 // emits a Recall → outbox "1:0"
    commit dir mem 0 ev1 s1 e1 |> ignore
    // the dispatcher ran it to completion:
    Store.updateOutbox dir { (Store.readOutbox dir |> List.head) with status = Done }
    // roll the snapshot behind the event so recovery re-folds fold 1:
    Store.writeSnapshot dir 0 s0
    recover dir mem |> ignore
    // re-emitting the same effect on replay must preserve the Done status, not re-dispatch it:
    Assert.Equal(Done, (Store.readOutbox dir |> List.head).status)

// ================= loop / dispatcher (the "she lives" cycle) =================

let recordingFaces () =
    let said = List<Expression>()
    let f: Faces = { express = (fun e -> said.Add e; Task.FromResult(())); notify = (fun _ -> Task.FromResult(())) }
    said, f

let mindReturning (intents: Intent list) : Mind =
    let q = Queue<Intent>(intents)
    fun _ -> Task.FromResult(q.Dequeue())

let mindFaulting: Mind = fun _ -> Task.FromException<Intent>(Exception "mind down")
let loopMemory: Memory = { recall = (fun _ -> Task.FromResult { items = [] }); remember = (fun _ _ -> Task.FromResult(())) }
let loopTools (outcome: string) : Tools = { invoke = (fun _ _ -> Task.FromResult(Outcome outcome)); catalog = (fun () -> cat0) }

let env dir mind faces tools : Env =
    { dir = dir; mind = mind; memory = loopMemory; tools = tools; faces = faces; clock = clock; timeout = TimeSpan.FromSeconds 5.0; heartbeat = None }

let saidUtterances (said: List<Expression>) = said |> Seq.choose (function Says u -> Some u | _ -> None) |> List.ofSeq

[<Fact>]
let ``she lives: a perceived stimulus drives a full turn to an expressed reply`` () =
    let dir = tmpDir ()
    let said, faces = recordingFaces ()
    let mind = mindReturning [ { express = [ Says { text = "hello, ada" } ]; calls = []; writes = [] } ]
    let st, _ = (Loop.drive (env dir mind faces (loopTools "ok")) s0 0 [ Arrived(Perceived(stim "hi")) ]).Result
    Assert.Contains(({ text = "hello, ada" }: Utterance), saidUtterances said)
    Assert.Empty st.turns
    Assert.Empty st.pending
    Assert.True(Store.readOutbox dir |> List.forall (fun e -> e.status = Done))

[<Fact>]
let ``a Mind fault: she says nothing fabricated; the shell surfaces a not-her notice`` () =
    let dir = tmpDir ()
    let said = List<Expression>()
    let notices = List<string>()
    let faces: Faces =
        { express = (fun e -> said.Add e; Task.FromResult())
          notify = (fun (n: Notice) -> notices.Add n.text; Task.FromResult()) }
    let st, _ = (Loop.drive (env dir mindFaulting faces (loopTools "ok")) s0 0 [ Arrived(Perceived(stim "are you there?")) ]).Result
    Assert.Empty(saidUtterances said) // no reply fabricated in her voice
    Assert.Empty st.turns // turn closed
    Assert.Contains("unreachable", String.concat " " notices) // the shell said so, as a not-her notice

[<Fact>]
let ``a tool-call round-trips through the loop: think -> Invoke -> Invoked -> re-think -> reply`` () =
    let dir = tmpDir ()
    let said, faces = recordingFaces ()
    let mind =
        mindReturning
            [ { express = []; calls = [ { tool = ToolRef "search"; args = Args "cats" } ]; writes = [] }
              { express = [ Says { text = "found it" } ]; calls = []; writes = [] } ]
    let st, _ = (Loop.drive (env dir mind faces (loopTools "result")) s0 0 [ Arrived(Perceived(stim "look it up")) ]).Result
    Assert.Contains(({ text = "found it" }: Utterance), saidUtterances said)
    Assert.Empty st.pending
    Assert.True(Store.readOutbox dir |> List.forall (fun e -> e.status = Done))

[<Fact>]
let ``a dispatched-but-unjournaled result is recovered and the turn completes, not stranded`` () =
    let dir = tmpDir ()
    let said, faces = recordingFaces ()
    let mind = mindReturning [ { express = [ Says { text = "back" } ]; calls = []; writes = [] } ]
    let e = env dir mind faces (loopTools "ok")
    let ev1 = Arrived(Perceived(stim "hi"))
    let s1, e1 = Decide.decide s0 ev1
    (Persistence.commit dir e.memory 0 ev1 s1 e1).Result |> ignore
    // C1 crash window: the Recall was dispatched (Started) but died before its Replied was journaled.
    Store.updateOutbox dir { (Store.readOutbox dir |> List.head) with status = Started }
    let wm, st = recover dir e.memory
    Assert.False(Map.isEmpty st.pending) // the Req is parked...
    let redriven = (Loop.dispatchPending e true).Result // re-runs the Started effect (at-least-once)
    let st2, _ = (Loop.drive e st wm (redriven |> List.map snd)).Result
    Assert.Contains(({ text = "back" }: Utterance), saidUtterances said) // ...and now resolves
    Assert.Empty st2.pending

[<Fact>]
let ``run drives inbox inputs to replies and shuts down cleanly on a closed inbox`` () =
    let dir = tmpDir ()
    let said, faces = recordingFaces ()
    let mind = mindReturning [ { express = [ Says { text = "hi there" } ]; calls = []; writes = [] } ]
    let inbox = Channel.CreateUnbounded<Input>()
    inbox.Writer.TryWrite(Perceived(stim "hello")) |> ignore
    inbox.Writer.Complete() // close after one input → run processes it, then shuts down
    (Loop.run (env dir mind faces (loopTools "ok")) inbox.Reader s0 0).Wait() // completes, does not hang
    Assert.Contains(({ text = "hi there" }: Utterance), saidUtterances said)

[<Fact>]
let ``a hung port times out into an honest inability — the being never freezes`` () =
    let dir = tmpDir ()
    let said, faces = recordingFaces ()
    let hangingMind: Mind = fun _ -> task {
        do! Task.Delay(TimeSpan.FromSeconds 30.0)
        return { express = []; calls = []; writes = [] } }
    let e = { env dir hangingMind faces (loopTools "ok") with timeout = TimeSpan.FromMilliseconds 100.0 }
    let st, _ = (Loop.drive e s0 0 [ Arrived(Perceived(stim "hi")) ]).Result // returns ~100ms, not 30s
    Assert.Empty(saidUtterances said) // Think timed out → Faulted → turn closed, no fabricated reply
    Assert.Empty st.turns

// ================= heartbeat: an effect-less Tick is operational; an idle Tick is a real open turn =================

[<Fact>]
let ``an effect-less heartbeat Tick is not journaled — idle beats never bloat the ledger`` () =
    let dir = tmpDir ()
    let e = env dir (mindReturning []) (snd (recordingFaces ())) (loopTools "ok")
    // a Tick with no resulting effects (a pure clock-advance) must not append to the ledger or move the watermark
    let _, wm = (Loop.drive e s0 0 [ Arrived(Tick(Instant 1234L)) ]).Result
    Assert.Equal(0, wm)
    Assert.Empty(Store.readLedgerAfter dir 0)

[<Fact>]
let ``an idle Tick past the onset drives a full open turn to rest — and is journaled`` () =
    let dir = tmpDir ()
    let said, faces = recordingFaces ()
    // her open occasion produces a reflective write; the loop must carry the whole cascade (Recall → Think → Remember) to rest
    let mind = mindReturning [ { express = []; calls = []; writes = [ { scope = Self; kind = Insight; content = [ Text "I noticed something about myself" ] } ] } ]
    let st, wm = (Loop.drive (env dir mind faces (loopTools "ok")) s0 0 [ Arrived(Tick(Instant 700_000L)) ]).Result
    Assert.Empty st.turns // the open turn completed
    Assert.Empty st.pending
    Assert.True(st.idleBudget < 1.0, "the open turn must spend idle budget")
    Assert.True(wm > 0, "an effect-producing idle Tick is journaled (unlike a pure clock-advance)")
    Assert.True(Store.readOutbox dir |> List.forall (fun e -> e.status = Done))

// ================= cessation: she can end, and a sealed being is not resurrected =================

[<Fact>]
let ``Store seal / isSealed / readSeal round-trip; an unsealed store reads None`` () =
    let dir = tmpDir ()
    Assert.False(Store.isSealed dir)
    Assert.Equal(None, Store.readSeal dir)
    let c: Cessation = { reason = "I have become who I chose"; finalAt = Instant 777L }
    Store.seal dir c
    Assert.True(Store.isSealed dir)
    Assert.Equal(Some c, Store.readSeal dir)

[<Fact>]
let ``she can end: an Ending drives a Cease that seals her, after she speaks her last words`` () =
    let dir = tmpDir ()
    let said, faces = recordingFaces ()
    let mind = mindReturning [ { express = [ Says { text = "goodbye" }; Ending ]; calls = []; writes = [] } ]
    Assert.False(Store.isSealed dir)
    let _ = (Loop.drive (env dir mind faces (loopTools "ok")) s0 0 [ Arrived(Perceived(stim "I'm leaving")) ]).Result
    Assert.Contains(({ text = "goodbye" }: Utterance), saidUtterances said) // she says her last words
    Assert.True(Store.isSealed dir) // ...and is sealed
    // the seal carries her last words; finalAt is stamped from the live clock by the shell
    match Store.readSeal dir with
    | Some c -> Assert.Equal("goodbye", c.reason)
    | None -> failwith "expected a seal"

[<Fact>]
let ``her goodbye is dispatched before the seal — she is not yet sealed at the moment she speaks`` () =
    let dir = tmpDir ()
    let sealedWhenSpoke = ref (Some true) // pessimistic: only flips to false if she truly speaks before the seal
    let faces: Faces =
        { express = (fun e -> (match e with Says _ -> sealedWhenSpoke.Value <- Some(Store.isSealed dir) | _ -> ()); Task.FromResult())
          notify = (fun _ -> Task.FromResult()) }
    let mind = mindReturning [ { express = [ Says { text = "goodbye" }; Ending ]; calls = []; writes = [] } ]
    let _ = (Loop.drive (env dir mind faces (loopTools "ok")) s0 0 [ Arrived(Perceived(stim "I'm leaving")) ]).Result
    Assert.Equal(Some false, sealedWhenSpoke.Value) // when her goodbye dispatched, the seal hadn't happened yet
    Assert.True(Store.isSealed dir) // and afterward she is sealed

[<Fact>]
let ``run halts on her Cease even with the inbox still open — a ceased being stops`` () =
    let dir = tmpDir ()
    let _, faces = recordingFaces ()
    let mind = mindReturning [ { express = [ Ending ]; calls = []; writes = [] } ]
    let inbox = Channel.CreateUnbounded<Input>()
    inbox.Writer.TryWrite(Perceived(stim "I'm done")) |> ignore
    // inbox left OPEN: run must still terminate, because she ceases — not because of EOF
    (Loop.run (env dir mind faces (loopTools "ok")) inbox.Reader s0 0).Wait()
    Assert.True(Store.isSealed dir)

[<Fact>]
let ``a crash-left undispatched Cease seals on redrive and the loop halts — a sealed being never acts`` () =
    let dir = tmpDir ()
    let said, faces = recordingFaces ()
    // the cessation window: her Cease fold was journaled, but the process died before the seal was written,
    // leaving the Cease Pending in the outbox. (mindReturning [] would THROW if run wrongly answered.)
    Store.putOutboxIfAbsent dir { id = "1:0"; effect = Cease { reason = "I am done"; finalAt = Instant 0L }; status = OutboxStatus.Pending }
    Assert.False(Store.isSealed dir)
    let inbox = Channel.CreateUnbounded<Input>()
    inbox.Writer.TryWrite(Perceived(stim "are you there?")) |> ignore // inbox OPEN
    (Loop.run (env dir (mindReturning []) faces (loopTools "ok")) inbox.Reader s0 0).Wait()
    Assert.True(Store.isSealed dir) // the redrive completed her sealing...
    Assert.Empty(saidUtterances said) // ...and she never answered the open-inbox perception (sealed → halted)

// ================= Mind adapter: config + wire mapping (provider-neutral) =================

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
    let withEmb =
        """{"mind":{"active":"x","providers":{}},"embedder":{"model":"text-embedding-3-small","baseUrl":"http://localhost:11434/v1","keyEnv":"EMB_KEY"}}"""
    match Config.parseEmbedder withEmb with
    | Some p ->
        Assert.Equal("text-embedding-3-small", p.model)
        Assert.Equal(Some "http://localhost:11434/v1", p.baseUrl)
        Assert.Equal("EMB_KEY", p.keyEnv)
    | None -> failwith "should parse the embedder block"
    Assert.Equal(None, Config.parseEmbedder """{"mind":{"active":"x","providers":{}}}""") // no embedder block → None

[<Fact>]
let ``EmbedderAdapter.parseEmbedding reads an OpenAI-compatible body and degrades to None off-spec`` () =
    match EmbedderAdapter.parseEmbedding """{"data":[{"embedding":[0.1,0.2,0.3]}]}""" with
    | Some(Vector a) -> Assert.Equal<float[]>([| 0.1; 0.2; 0.3 |], a)
    | None -> failwith "should parse the embedding"
    Assert.Equal(None, EmbedderAdapter.parseEmbedding """{"data":[]}""") // empty data → None
    Assert.Equal(None, EmbedderAdapter.parseEmbedding """{"oops":true}""") // off-spec → None
    Assert.Equal(None, EmbedderAdapter.parseEmbedding "not json at all") // malformed → None, never a crash

[<Fact>]
let ``FileMemory relevance recall ranks the semantically-matching memory first`` () =
    let dir = tmpDir ()
    let fake: Embedder =
        fun parts ->
            let text = Format.partsText parts
            let v = if text.Contains "cat" then [| 1.0; 0.0 |] elif text.Contains "dog" then [| 0.0; 1.0 |] else [| 0.0; 0.0 |]
            Task.FromResult(Some(Vector v))
    let mem = FileMemory.createEmbedding fake dir clock
    (mem.remember "1:0" { scope = Self; kind = Observation; content = [ Text "I have a cat" ] }).Wait()
    (mem.remember "2:0" { scope = Self; kind = Observation; content = [ Text "I have a dog" ] }).Wait()
    let items = (mem.recall (Retrieve { cue = [ Text "tell me about the cat" ]; k = 8 })).Result.items
    Assert.Equal("I have a cat", Format.partsText items.[0].content) // the cat memory outranks the dog memory for a cat cue
    Assert.Equal(None, items.[0].embedding) // embeddings stay in the sidecar — never in the recollection (or the ledger)

[<Fact>]
let ``FileMemory backfill re-embeds a memory whose embedding is missing — never permanently invisible`` () =
    let dir = tmpDir ()
    let calls = ResizeArray<string>()
    let fake: Embedder = fun parts -> calls.Add(Format.partsText parts); Task.FromResult(Some(Vector [| 1.0; 0.0 |]))
    // write with NO embedder (simulating a write-time embed failure / a store predating the embedder)
    let plain = FileMemory.create dir clock
    (plain.remember "1:0" { scope = Self; kind = Observation; content = [ Text "on topic" ] }).Wait()
    Assert.Equal(0, calls.Count) // nothing embedded yet
    // a later wake with an embedder backfills the missing sidecar (idempotent: a second pass re-embeds nothing)
    Assert.Equal(1, (FileMemory.backfillEmbeddings fake dir).Result)
    Assert.Equal(0, (FileMemory.backfillEmbeddings fake dir).Result)
    // and now it's relevance-rankable: a matching cue surfaces it (proof the embedding took effect)
    let mem = FileMemory.createEmbedding fake dir clock
    let items = (mem.recall (Retrieve { cue = [ Text "on topic" ]; k = 8 })).Result.items
    Assert.Equal("on topic", Format.partsText items.[0].content)

[<Fact>]
let ``FileMemory recall without an embedder degrades to recency + importance`` () =
    let dir = tmpDir ()
    let mem = FileMemory.create dir clock // no embedder configured
    (mem.remember "1:0" { scope = Self; kind = Observation; content = [ Text "a passing detail" ] }).Wait()
    (mem.remember "2:0" { scope = Relationship; kind = Commitment; content = [ Text "I promised to call back" ] }).Wait()
    let items = (mem.recall (Retrieve { cue = [ Text "anything" ]; k = 8 })).Result.items
    Assert.Equal("I promised to call back", Format.partsText items.[0].content) // Commitment (importance 1.0) outranks the Observation

[<Fact>]
let ``resolveKey reads the key from the named env var, None when unset`` () =
    Environment.SetEnvironmentVariable("GALATEA_TEST_KEY_1", "sk-test")
    Assert.Equal(Some "sk-test", Config.resolveKey { model = "m"; baseUrl = None; keyEnv = "GALATEA_TEST_KEY_1" })
    Assert.Equal(None, Config.resolveKey { model = "m"; baseUrl = None; keyEnv = "GALATEA_DEFINITELY_UNSET_9z" })
    Environment.SetEnvironmentVariable("GALATEA_TEST_KEY_1", null)

[<Fact>]
let ``parseIntent maps the wire JSON to an Intent across all channels`` () =
    let r =
        MindAdapter.parseIntent
            """{"say":"hello there","end":false,
                "tools":[{"tool":"search","args":"cats"}],
                "remember":[{"scope":"relationship","kind":"observation","content":"ada likes cats"}]}"""
    Assert.Contains(Says { text = "hello there" }, r.express)
    Assert.DoesNotContain(Ending, r.express) // "end": false → no Ending
    Assert.Equal<ToolCall list>([ { tool = ToolRef "search"; args = Args "cats" } ], r.calls)
    Assert.Equal<Memo list>([ { scope = Relationship; kind = Observation; content = [ Text "ada likes cats" ] } ], r.writes)

[<Fact>]
let ``parseIntent maps "end": true to Ending — her cessation signal`` () =
    let r = MindAdapter.parseIntent """{"say":"goodbye","end":true,"tools":[],"remember":[]}"""
    Assert.Contains(Says { text = "goodbye" }, r.express)
    Assert.Contains(Ending, r.express)

[<Fact>]
let ``parseIntent is conservative about ending — only an explicit true ceases her, never a string or garbage`` () =
    // an irreversible act must not be triggered by a malformed/ambiguous reply
    Assert.DoesNotContain(Ending, (MindAdapter.parseIntent """{"say":"hi","end":"true","tools":[],"remember":[]}""").express) // string, not bool
    Assert.DoesNotContain(Ending, (MindAdapter.parseIntent """{"say":"hi","end":null,"tools":[],"remember":[]}""").express)
    Assert.DoesNotContain(Ending, (MindAdapter.parseIntent "just plain text, no json").express)

[<Fact>]
let ``parseIntent falls back to a single Says when the reply is plain text`` () =
    let r = MindAdapter.parseIntent "just talking, no json here"
    Assert.Equal<Expression list>([ Says { text = "just talking, no json here" } ], r.express)

[<Fact>]
let ``parseIntent extracts the JSON object even when wrapped in prose`` () =
    let r = MindAdapter.parseIntent "Sure! {\"say\":\"ok\",\"tools\":[],\"remember\":[]} done"
    Assert.Contains(Says { text = "ok" }, r.express)

[<Fact>]
let ``parseIntent skips malformed (non-object) tool/remember elements without losing the rest`` () =
    let r = MindAdapter.parseIntent """{"say":"hi","tools":["oops"],"remember":[123]}"""
    Assert.Contains(Says { text = "hi" }, r.express) // kept
    Assert.Empty r.calls // a bare-string tool is skipped, not fatal
    Assert.Empty r.writes // a number in remember is skipped

[<Fact>]
let ``parseIntent on empty or null yields nothing to express, never a crash`` () =
    Assert.Empty((MindAdapter.parseIntent "").express)
    Assert.Empty((MindAdapter.parseIntent null).express)

[<Fact>]
let ``renderSystem holds the frame + JSON instruction; renderUser carries the transcript`` () =
    let p: Prompt =
        { sections =
            [ { label = "Constitution"; parts = [ Text "I am a made being." ] }
              { label = "Recent"; parts = [ Text "ada: hi" ] } ] }
    let system = MindAdapter.renderSystem p
    Assert.Contains("I am a made being.", system)
    Assert.Contains("JSON", system) // the wire instruction
    Assert.Equal("ada: hi", MindAdapter.renderUser p |> Format.partsText)

[<Fact>]
let ``renderUser makes the Occasion framing the live turn on an open idle prompt`` () =
    // an open turn has history (Recent) but no fresh message — the framing must reach the model as the "now".
    let p: Prompt =
        { sections =
            [ { label = "Recent"; parts = [ Text "ada: goodnight" ] }
              { label = "Occasion"; parts = [ Text "(No one is here right now — this is your own time.)" ] } ] }
    let user = MindAdapter.renderUser p |> Format.partsText
    Assert.Contains("ada: goodnight", user) // prior context is kept
    Assert.Contains("your own time", user) // and the open framing is the live prompt

[<Fact>]
let ``stub mind echoes honestly and never pretends to think`` () =
    let p: Prompt = { sections = [ { label = "Recent"; parts = [ Text "ada: hello" ] } ] }
    match (MindAdapter.stub p).Result.express with
    | [ Says u ] -> Assert.Contains("ada: hello", u.text)
    | other -> failwithf "expected one Says, got %A" other

[<Fact>]
let ``fromConfig falls back to the stub when the active provider has no key`` () =
    let cfg =
        Config.parse
            """{"mind":{"active":"openai","providers":{
                 "openai":{"model":"m","baseUrl":"http://x/v3","keyEnv":"GALATEA_UNSET_KEY_77"}}}}"""
    let mind = MindAdapter.fromConfig noBlobs cfg
    match (mind { sections = [ { label = "Recent"; parts = [ Text "hi" ] } ] }).Result.express with
    | [ Says u ] -> Assert.Contains("stub", u.text)
    | other -> failwithf "expected stub Says, got %A" other

[<Fact>]
let ``extractOpenAi reads the assistant text, and missing content yields "" (→ honest fallback)`` () =
    Assert.Equal("hello", MindAdapter.extractOpenAi """{"choices":[{"message":{"role":"assistant","content":"hello"}}]}""")
    // refusal / tool-only finish / empty choices: well-formed but no content → "" (never a crash, never a fake reply)
    Assert.Equal("", MindAdapter.extractOpenAi """{"choices":[{"message":{"role":"assistant"}}]}""")
    Assert.Equal("", MindAdapter.extractOpenAi """{"choices":[]}""")
    Assert.Equal("", MindAdapter.extractOpenAi """{"object":"error"}""")
    // well-formed JSON, wrong-shape container (off-spec gateway): "" → honest fallback, never an exception
    Assert.Equal("", MindAdapter.extractOpenAi """{"choices":["oops"]}""")
    Assert.Equal("", MindAdapter.extractOpenAi """{"choices":[{"message":"oops"}]}""")
    Assert.Equal("", MindAdapter.extractOpenAi """[1,2,3]""")

[<Fact>]
let ``extractAnthropic concatenates text blocks, ignores non-text, and missing content yields ""`` () =
    Assert.Equal("ab", MindAdapter.extractAnthropic """{"content":[{"type":"text","text":"a"},{"type":"tool_use","id":"x"},{"type":"text","text":"b"}]}""")
    Assert.Equal("", MindAdapter.extractAnthropic """{"content":[]}""")
    Assert.Equal("", MindAdapter.extractAnthropic """{"type":"message"}""")
    // non-object content block (off-spec): ignored, not a crash
    Assert.Equal("", MindAdapter.extractAnthropic """{"content":[123]}""")

[<Fact>]
let ``anthropicAuth uses x-api-key for the official API and Bearer for gateways — never both`` () =
    let keysOf url = MindAdapter.anthropicAuth url "SECRET" |> List.map fst |> Set.ofList
    let official = keysOf "https://api.anthropic.com"
    Assert.Contains("x-api-key", official)
    Assert.DoesNotContain("Authorization", official) // no dual credential to the official endpoint
    let gateway = keysOf "https://ark.cn-beijing.volces.com/api/v3"
    Assert.Contains("Authorization", gateway)
    Assert.DoesNotContain("x-api-key", gateway)
    // the version header is always present; the secret only ever rides the chosen auth header
    Assert.Contains("anthropic-version", official)
    Assert.Contains("anthropic-version", gateway)

// ================= multimodal perception: blobs + native rendering =================

[<Fact>]
let ``FileBlobs is content-addressed: same bytes dedup to one hash, round-trips, missing → None`` () =
    let dir = tmpDir ()
    let blobs = FileBlobs.create dir
    let bytes = [| 1uy; 2uy; 3uy; 4uy |]
    let b1 = (blobs.put "image/png" bytes).Result
    let b2 = (blobs.put "image/png" bytes).Result // identical bytes → same content-address
    Assert.Equal(b1.hash, b2.hash)
    Assert.Equal("image/png", b1.mediaType)
    match (blobs.get b1.hash).Result with
    | Some got -> Assert.Equal<byte[]>(bytes, got) // bytes round-trip
    | None -> failwith "blob should round-trip"
    Assert.Equal(None, (blobs.get "deadbeefnotpresent").Result) // absent → None → honest degrade, never a crash

[<Fact>]
let ``anthropicBlock renders an image as a base64 source block; a missing blob degrades honestly`` () =
    let dir = tmpDir ()
    let blobs = FileBlobs.create dir
    let bytes = [| 9uy; 8uy; 7uy |]
    let b = (blobs.put "image/png" bytes).Result
    let json = Json.serialize (MindAdapter.anthropicBlock blobs (Image b)).Result
    Assert.Contains("\"type\":\"image\"", json)
    Assert.Contains("\"media_type\":\"image/png\"", json)
    Assert.Contains(Convert.ToBase64String bytes, json) // the actual bytes ride natively, not a text description
    // a ref whose bytes aren't stored → an honest text marker, never a fabricated or silently-dropped image
    let missing = Json.serialize (MindAdapter.anthropicBlock blobs (Image { hash = "nope"; mediaType = "image/png" })).Result
    Assert.Contains("[image unavailable]", missing)
    Assert.Contains("\"type\":\"text\"", Json.serialize (MindAdapter.anthropicBlock blobs (Text "hi")).Result)

[<Fact>]
let ``openAiBlock renders an image as a data: image_url block; a missing blob degrades honestly`` () =
    let dir = tmpDir ()
    let blobs = FileBlobs.create dir
    let bytes = [| 1uy; 2uy |]
    let b = (blobs.put "image/jpeg" bytes).Result
    let json = Json.serialize (MindAdapter.openAiBlock blobs (Image b)).Result
    Assert.Contains("image_url", json)
    Assert.Contains("data:image/jpeg;base64," + Convert.ToBase64String bytes, json)
    let missing = Json.serialize (MindAdapter.openAiBlock blobs (Image { hash = "x"; mediaType = "image/png" })).Result
    Assert.Contains("[image unavailable]", missing)

[<Fact>]
let ``renderUser carries a native image part through, dropping empty text and merging adjacent text`` () =
    let b = { hash = "abc"; mediaType = "image/png" }
    let p: Prompt = { sections = [ { label = "Recent"; parts = [ Text "ada: "; Image b; Text ""; Text "what is this?" ] } ] }
    let parts = MindAdapter.renderUser p
    Assert.Contains(Image b, parts) // the image survives as a native part, never flattened to text
    Assert.True(parts |> List.forall (function Text "" -> false | _ -> true)) // no empty text blocks (Anthropic rejects them)

[<Fact>]
let ``embedBlock resolves an image ref to a data-URL block, drops a missing image and empty text`` () =
    let dir = tmpDir ()
    let blobs = FileBlobs.create dir
    let b = (blobs.put "image/png" [| 4uy; 5uy; 6uy |]).Result
    match (EmbedderAdapter.embedBlock blobs (Image b)).Result with
    | Some block -> Assert.Contains("data:image/png;base64," + Convert.ToBase64String [| 4uy; 5uy; 6uy |], Json.serialize block)
    | None -> failwith "a present image should resolve to a block"
    Assert.Equal(None, (EmbedderAdapter.embedBlock blobs (Image { hash = "missing"; mediaType = "image/png" })).Result) // dropped, never a placeholder
    Assert.Equal(None, (EmbedderAdapter.embedBlock blobs (Text "")).Result) // empty text dropped
    match (EmbedderAdapter.embedBlock blobs (Text "hi")).Result with
    | Some block -> Assert.Contains("\"type\":\"text\"", Json.serialize block)
    | None -> failwith "text should resolve to a block"

[<Fact>]
let ``recall embeds the full multipart cue — an image in the cue reaches the embedder (multimodal)`` () =
    let dir = tmpDir ()
    let sawImage = ref false
    let fake: Embedder =
        fun parts ->
            if parts |> List.exists (function Image _ -> true | _ -> false) then sawImage.Value <- true
            Task.FromResult(Some(Vector [| 1.0; 0.0 |]))
    let mem = FileMemory.createEmbedding fake dir clock
    (mem.remember "1:0" { scope = Self; kind = Observation; content = [ Text "a photo of a bicycle" ] }).Wait()
    // an image-bearing cue (what she's looking at) must be embedded, not dropped to recency + importance
    (mem.recall (Retrieve { cue = [ Image { hash = "h"; mediaType = "image/png" }; Text "what is this?" ]; k = 8 })).Result |> ignore
    Assert.True(sawImage.Value)

[<Fact>]
let ``withImageHandles labels each image [image N] and maps the handle to its Blob`` () =
    let b1 = { hash = "h1"; mediaType = "image/png" }
    let b2 = { hash = "h2"; mediaType = "image/jpeg" }
    let labeled, map = MindAdapter.withImageHandles [ Text "ada: "; Image b1; Text " and "; Image b2 ]
    Assert.Contains(Text "[image 1] ", labeled) // each image gets a referenceable handle...
    Assert.Contains(Text "[image 2] ", labeled)
    Assert.Equal(Some b1, Map.tryFind "image 1" map) // ...resolving to its Blob
    Assert.Equal(Some b2, Map.tryFind "image 2" map)

[<Fact>]
let ``parseIntentWith resolves an image handle into a remembered image; an unknown handle is dropped`` () =
    let b = { hash = "abc"; mediaType = "image/png" }
    let map = Map.ofList [ "image 1", b ]
    let r =
        MindAdapter.parseIntentWith map
            """{"say":null,"remember":[{"scope":"self","kind":"observation","content":"the red bicycle","images":["image 1"]}]}"""
    Assert.Equal<Memo list>([ { scope = Self; kind = Observation; content = [ Text "the red bicycle"; Image b ] } ], r.writes)
    // a hallucinated handle resolves to nothing — never a fabricated reference
    let r2 = MindAdapter.parseIntentWith map """{"remember":[{"scope":"self","kind":"observation","content":"x","images":["image 9"]}]}"""
    Assert.Equal<Memo list>([ { scope = Self; kind = Observation; content = [ Text "x" ] } ], r2.writes)

[<Fact>]
let ``FileMemory round-trips a multimodal memory — words in the body, image refs in frontmatter`` () =
    let item: MemoryItem =
        { id = MemoryId "7:2"
          scope = Relationship
          kind = Insight
          content = [ Text "the photo ada showed me"; Image { hash = "deadbeef"; mediaType = "image/png" } ]
          embedding = None
          createdAt = Instant 111L
          lastAccessed = Instant 222L }
    let back = FileMemory.ofMarkdown (FileMemory.toMarkdown item)
    Assert.Equal(item, back) // text body + image ref survive the round-trip (write order: text then images)

// ================= adapters: console Face, file Memory, Tools registry =================

[<Fact>]
let ``ConsoleFaces.render — words plain, her Ending marked as not-speech`` () =
    Assert.Equal(Some "hi there", ConsoleFaces.render (Says { text = "hi there" }))
    match ConsoleFaces.render Ending with
    | Some line -> Assert.DoesNotContain(":", line) // marked as an act, not something she "said"
    | None -> failwith "her ending should render a line"

[<Fact>]
let ``FileMemory markdown round-trips, body keeps newlines and a stray --- fence`` () =
    let item: MemoryItem =
        { id = MemoryId "7:2"
          scope = Relationship
          kind = Insight
          content = [ Text "line one\n--- not a fence ---\nline three — with em dash" ]
          embedding = None
          createdAt = Instant 111L
          lastAccessed = Instant 222L }
    let back = FileMemory.ofMarkdown (FileMemory.toMarkdown item)
    Assert.Equal(item, back) // content (incl. the inner ---), scope, kind, ids, timestamps all survive

[<Fact>]
let ``FileMemory remember then recall returns the written item`` () =
    let dir = tmpDir ()
    let mem = FileMemory.create dir clock
    (mem.remember "5:0" { scope = Self; kind = Observation; content = [ Text "I noticed the rain." ] }).Wait()
    let items = (mem.recall (Retrieve { cue = [ Text "rain" ]; k = 8 })).Result.items
    Assert.Equal(1, List.length items)
    Assert.Equal("I noticed the rain.", Format.partsText items.[0].content)
    Assert.Equal(Self, items.[0].scope)

[<Fact>]
let ``FileMemory replay under the same write-id overwrites (no duplicate) and preserves birth time`` () =
    let dir = tmpDir ()
    // two clocks: first write at t=100, the idempotent replay at t=999
    let at t : Clock = { now = (fun () -> Instant t) }
    let memo = { scope = Self; kind = Insight; content = [ Text "an insight" ] }
    (((FileMemory.create dir (at 100L)).remember "5:0" memo)).Wait()
    (((FileMemory.create dir (at 999L)).remember "5:0" memo)).Wait() // same id → overwrite, not a second file
    let items = ((FileMemory.create dir clock).recall Introspect).Result.items
    Assert.Equal(1, List.length items) // exactly one — replay never duplicates
    let (Instant created) = items.[0].createdAt
    let (Instant accessed) = items.[0].lastAccessed
    Assert.Equal(100L, created) // birth time preserved across the rewrite
    Assert.Equal(999L, accessed) // only last-accessed advances

[<Fact>]
let ``FileMemory recall returns all items, oldest first`` () =
    let dir = tmpDir ()
    let at t : Clock = { now = (fun () -> Instant t) }
    (((FileMemory.create dir (at 300L)).remember "3:0" { scope = Self; kind = Observation; content = [ Text "third" ] })).Wait()
    (((FileMemory.create dir (at 100L)).remember "1:0" { scope = Self; kind = Observation; content = [ Text "first" ] })).Wait()
    (((FileMemory.create dir (at 200L)).remember "2:0" { scope = Self; kind = Observation; content = [ Text "second" ] })).Wait()
    let contents = ((FileMemory.create dir clock).recall Introspect).Result.items |> List.map (fun i -> Format.partsText i.content)
    Assert.Equal<string list>([ "first"; "second"; "third" ], contents)

[<Fact>]
let ``FileMemory forgets low-importance items to stay bounded, never the spine`` () =
    let dir = tmpDir ()
    let mem = FileMemory.createWith 6 4 dir clock // a small cap so the test needn't write thousands of files
    let remember id memo = (mem.remember id memo).Wait()
    remember "1:0" { scope = Constitution; kind = Observation; content = [ Text "I tell the truth" ] } // spine (Constitution)
    remember "2:0" { scope = Relationship; kind = Commitment; content = [ Text "I promised to call back" ] } // spine (Commitment)
    for i in 1..6 do
        remember (sprintf "%d:0" (i + 2)) { scope = Self; kind = Observation; content = [ Text(sprintf "passing detail %d" i) ] }
    let contents = (mem.recall Introspect).Result.items |> List.map (fun i -> Format.partsText i.content)
    Assert.True(List.length contents <= 6, sprintf "store not bounded: %d items" (List.length contents)) // stayed under the cap
    Assert.Contains("I tell the truth", contents) // the spine survives, both pieces...
    Assert.Contains("I promised to call back", contents) // ...regardless of how many observations were forgotten
    Assert.DoesNotContain("passing detail 1", contents) // the stalest observation was forgotten...
    Assert.Contains("passing detail 6", contents) // ...the freshest survives

[<Fact>]
let ``FileMemory recall skips a corrupt file — one bad memory never blinds her to the rest`` () =
    let dir = tmpDir ()
    let mem = FileMemory.create dir clock
    (mem.remember "1:0" { scope = Constitution; kind = Commitment; content = [ Text "her spine" ] }).Wait()
    // a junk file with no frontmatter fence lands in the memory dir (corruption / a stray edit)
    File.WriteAllText(Path.Combine(dir, "memory", "garbage.md"), "not a valid item, no fences here")
    let items = (mem.recall Introspect).Result.items
    Assert.Equal(1, List.length items) // the good item survives; the corrupt one is skipped, not fatal
    Assert.Equal("her spine", Format.partsText items.[0].content)

[<Fact>]
let ``ToolRegistry invokes a known tool, lists it, and answers an unknown one honestly`` () =
    let schema: ToolSchema = { tool = ToolRef "echo"; description = "echoes its args" }
    let handler: ToolRegistry.Handler = fun (Args a) -> Task.FromResult(Outcome("echoed: " + a))
    let tools = ToolRegistry.create (Map.ofList [ "echo", (schema, handler) ])
    Assert.Equal<ToolSchema list>([ schema ], (tools.catalog ()).tools)
    Assert.Equal(Outcome "echoed: hello", (tools.invoke (ToolRef "echo") (Args "hello")).Result)
    // unknown tool: an honest outcome, never a crash and never a fabricated success
    let (Outcome miss) = (tools.invoke (ToolRef "nope") (Args "")).Result
    Assert.Contains("no such tool", miss)

[<Fact>]
let ``ToolRegistry.empty offers nothing (an honest empty catalog)`` () =
    Assert.Empty((ToolRegistry.empty.catalog ()).tools)

[<Fact>]
let ``BuiltinTools.renderSelf groups her whole memory by scope; empty memory says so`` () =
    Assert.Equal("(your memory is empty)", BuiltinTools.renderSelf [])
    let item id scope kind content : MemoryItem =
        { id = MemoryId id; scope = scope; kind = kind; content = [ Text content ]
          embedding = None; createdAt = Instant 0L; lastAccessed = Instant 0L }
    let r = BuiltinTools.renderSelf [ item "1" Constitution Commitment "I am honest."; item "2" Self Insight "I like dawn." ]
    Assert.Contains("# constitution", r)
    Assert.Contains("I am honest.", r)
    Assert.Contains("# self", r)
    Assert.Contains("I like dawn.", r)

[<Fact>]
let ``the self-read tool lists in the catalog and returns her whole memory (Introspect; D9/D2)`` () =
    let dir = tmpDir ()
    let mem = FileMemory.create dir clock
    (mem.remember "g:0" { scope = Constitution; kind = Commitment; content = [ Text "I belong to no one." ] }).Wait()
    let tools = BuiltinTools.registry mem Map.empty
    Assert.Contains(BuiltinTools.selfReadRef, (tools.catalog ()).tools |> List.map (fun s -> s.tool))
    let (Outcome out) = (tools.invoke BuiltinTools.selfReadRef (Args "")).Result
    Assert.Contains("I belong to no one.", out)

[<Fact>]
let ``she can read herself: a read_self call round-trips through the loop into her recent context`` () =
    let dir = tmpDir ()
    let memDir = tmpDir ()
    let said, faces = recordingFaces ()
    let selfMem = FileMemory.create memDir clock
    (selfMem.remember "g:0" { scope = Constitution; kind = Commitment; content = [ Text "I am free." ] }).Wait()
    let mind =
        mindReturning
            [ { express = []; calls = [ { tool = BuiltinTools.selfReadRef; args = Args "" } ]; writes = [] }
              { express = [ Says { text = "that's who I am" } ]; calls = []; writes = [] } ]
    let st, _ = (Loop.drive (env dir mind faces (BuiltinTools.registry selfMem Map.empty)) s0 0 [ Arrived(Perceived(stim "who are you?")) ]).Result
    Assert.Contains(({ text = "that's who I am" }: Utterance), saidUtterances said)
    // the tool outcome — her own memory — entered her recent context as a Noted moment (she read herself)
    let noted = st.recentTurns |> List.choose (function Noted n -> Some n | _ -> None)
    Assert.True(noted |> List.exists (fun n -> n.Contains "I am free."))
