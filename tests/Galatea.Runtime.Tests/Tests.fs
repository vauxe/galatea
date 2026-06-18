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
let stim text = { source = Person(PersonId "ada"); content = Text text }
let clock: Clock = { now = (fun () -> now0); arm = ignore }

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

let commit dir mem wm ev st effs = (Persistence.commit dir mem clock wm ev st effs).Result
let recover dir mem = (Persistence.recover dir mem clock (fun () -> s0)).Result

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
            stance = Withdrawn
            recentTurns = [ Heard(stim "x"); Said { text = "y" }; Noted "tool: ok" ]
            deniedTools = Set.ofList [ "rm" ]
            pending = Map.ofList [ (1, AwaitingThink 1) ]
            turns = Map.ofList [ (1, { id = 1; stimulus = Some(stim "x"); recollections = []; outstanding = 1; steps = 7 }) ] }
    Assert.Equal(s, Json.deserialize<State>(Json.serialize s))

[<Fact>]
let ``an Effect with a structured Prompt round-trips`` () =
    let eff = Think(Req 1, { sections = [ { label = "Constitution"; content = "I am a made being." } ] })
    Assert.Equal(eff, Json.deserialize<Effect>(Json.serialize eff))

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
    let e = { id = "1:0"; effect = Express(Says { text = "hi" }); status = OutboxStatus.Pending; result = None; attempts = 0 }
    Store.putOutboxIfAbsent dir e
    Store.updateOutbox dir { e with status = Done }
    Store.putOutboxIfAbsent dir e // must NOT reset to Pending
    Assert.Equal(Done, (Store.readOutbox dir |> List.head).status)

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
    let memo = { scope = Relationship; kind = Observation; content = "ada likes tea" }
    commit dir mem 0 (Arrived(Tick(Instant 1L))) s0 [ Remember memo ] |> ignore
    Assert.Equal(1, store.Count) // written to Memory
    Assert.Empty(Store.readOutbox dir) // Remember is not an outbox effect

[<Fact>]
let ``a Schedule becomes a durable timer, not an outbox entry`` () =
    let dir = tmpDir ()
    let _, mem = memStore ()
    commit dir mem 0 (Arrived(Tick(Instant 1L))) s0 [ Schedule(Delay 50L, WakeTick) ] |> ignore
    Assert.Equal(1, (Store.readTimers dir).Length)
    Assert.Empty(Store.readOutbox dir)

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
    let memo = { scope = Relationship; kind = Observation; content = "noted" }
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
    let memo = { scope = Relationship; kind = Observation; content = "ada likes tea" }
    let ev3 = Replied(thinkReq, Thought { express = []; calls = []; writes = [ memo ]; seeks = [] })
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
let ``a non-finite Affect journals and round-trips without throwing`` () =
    let eff = Express(Feels { tone = Tone "x"; intensity = nan })
    match Json.deserialize<Effect>(Json.serialize eff) with // must not throw
    | Express(Feels a) -> Assert.True(Double.IsNaN a.intensity)
    | _ -> failwith "wrong arm"
    let dir = tmpDir ()
    let _, mem = memStore ()
    commit dir mem 0 (Arrived(Tick(Instant 1L))) s0 [ eff ] |> ignore // durable write is total
    Assert.Equal(1, (Store.readLedgerAfter dir 0).Length)

[<Fact>]
let ``pruneCompleted deletes only Done entries at-or-below the watermark`` () =
    let dir = tmpDir ()
    let mk id text = { id = id; effect = Express(Says { text = text }); status = OutboxStatus.Pending; result = None; attempts = 0 }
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

let mindReturning (refls: Reflection list) : Mind =
    let q = Queue<Reflection>(refls)
    fun _ -> Task.FromResult(q.Dequeue())

let mindFaulting: Mind = fun _ -> Task.FromException<Reflection>(Exception "mind down")
let loopMemory: Memory = { recall = (fun _ -> Task.FromResult { items = [] }); remember = (fun _ _ -> Task.FromResult(())) }
let loopTools (outcome: string) : Tools = { invoke = (fun _ _ -> Task.FromResult(Outcome outcome)); catalog = (fun () -> cat0) }

let env dir mind faces tools : Env =
    { dir = dir; mind = mind; memory = loopMemory; tools = tools; faces = faces; clock = clock; timeout = TimeSpan.FromSeconds 5.0; heartbeat = None }

let saidUtterances (said: List<Expression>) = said |> Seq.choose (function Says u -> Some u | _ -> None) |> List.ofSeq

[<Fact>]
let ``she lives: a perceived stimulus drives a full turn to an expressed reply`` () =
    let dir = tmpDir ()
    let said, faces = recordingFaces ()
    let mind = mindReturning [ { express = [ Says { text = "hello, ada" } ]; calls = []; writes = []; seeks = [] } ]
    let st, _ = (Loop.drive (env dir mind faces (loopTools "ok")) s0 0 [ Arrived(Perceived(stim "hi")) ]).Result
    Assert.Contains(({ text = "hello, ada" }: Utterance), saidUtterances said)
    Assert.Empty st.turns
    Assert.Empty st.pending
    Assert.True(Store.readOutbox dir |> List.forall (fun e -> e.status = Done))

[<Fact>]
let ``a Mind fault drives an honest inability through the loop — never a fabricated reply`` () =
    let dir = tmpDir ()
    let said, faces = recordingFaces ()
    let st, _ = (Loop.drive (env dir mindFaulting faces (loopTools "ok")) s0 0 [ Arrived(Perceived(stim "are you there?")) ]).Result
    Assert.Equal<Utterance list>([ Decide.honestInability ], saidUtterances said)
    Assert.Empty st.turns

[<Fact>]
let ``a tool-call round-trips through the loop: think -> Invoke -> Invoked -> re-think -> reply`` () =
    let dir = tmpDir ()
    let said, faces = recordingFaces ()
    let mind =
        mindReturning
            [ { express = []; calls = [ { tool = ToolRef "search"; args = Args "cats" } ]; writes = []; seeks = [] }
              { express = [ Says { text = "found it" } ]; calls = []; writes = []; seeks = [] } ]
    let st, _ = (Loop.drive (env dir mind faces (loopTools "result")) s0 0 [ Arrived(Perceived(stim "look it up")) ]).Result
    Assert.Contains(({ text = "found it" }: Utterance), saidUtterances said)
    Assert.Empty st.pending
    Assert.True(Store.readOutbox dir |> List.forall (fun e -> e.status = Done))

[<Fact>]
let ``a dispatched-but-unjournaled result is recovered and the turn completes, not stranded (C1)`` () =
    let dir = tmpDir ()
    let said, faces = recordingFaces ()
    let mind = mindReturning [ { express = [ Says { text = "back" } ]; calls = []; writes = []; seeks = [] } ]
    let e = env dir mind faces (loopTools "ok")
    let ev1 = Arrived(Perceived(stim "hi"))
    let s1, e1 = Decide.decide s0 ev1
    (Persistence.commit dir e.memory clock 0 ev1 s1 e1).Result |> ignore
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
    let mind = mindReturning [ { express = [ Says { text = "hi there" } ]; calls = []; writes = []; seeks = [] } ]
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
        return { express = []; calls = []; writes = []; seeks = [] } }
    let e = { env dir hangingMind faces (loopTools "ok") with timeout = TimeSpan.FromMilliseconds 100.0 }
    let st, _ = (Loop.drive e s0 0 [ Arrived(Perceived(stim "hi")) ]).Result // returns ~100ms, not 30s
    Assert.Contains(Decide.honestInability, saidUtterances said) // Think timed out -> Faulted -> honest line
    Assert.Empty st.turns

// ================= time mechanism: Schedule timers fire; the heartbeat; replay-safe removal =================

let clockAt t : Clock = { now = (fun () -> Instant t); arm = ignore }
let putTimer dir id fireAt wake = Store.putTimerIfAbsent dir { id = id; fireAt = fireAt; wake = wake }

[<Fact>]
let ``Scheduler.decide fires due timers (coalesced), the beat when due, else waits for the soonest deadline`` () =
    let t fireAt = { id = string fireAt; fireAt = fireAt; wake = WakeTick }
    let noBeat = Int64.MaxValue
    // two past-due timers both fire at once (coalesced); a future one does not
    let firings, _, _ = Scheduler.decide 1000L noBeat None [ t 500L; t 900L; t 2000L ]
    Assert.Equal<Scheduler.Firing list>([ Scheduler.FireTimer(t 500L); Scheduler.FireTimer(t 900L) ], firings)
    // nothing due, no heartbeat → block until an input arrives (no deadline)
    Assert.Equal(([], noBeat, None), Scheduler.decide 1000L noBeat None [])
    // nothing due → wake by the soonest of the next beat and the earliest future timer
    let _, _, deadline = Scheduler.decide 1000L 1500L (Some 1000L) [ t 1200L ]
    Assert.Equal(Some 1200L, deadline)
    // the heartbeat is due → fire it, and the next beat is measured from now (missed beats coalesce to one)
    let beatFirings, nb, _ = Scheduler.decide 5000L 1500L (Some 1000L) []
    Assert.Equal<Scheduler.Firing list>([ Scheduler.FireBeat ], beatFirings)
    Assert.Equal(6000L, nb)

[<Fact>]
let ``a timer left behind by a crash (not yet deleted) is fired again — at-least-once (D11)`` () =
    // the loop deletes a fired timer only AFTER folding its wake; if a crash intervenes the timer survives,
    // and Scheduler.decide returns it as due again on the next run — re-fired, never lost or stranded.
    let t = { id = "1:0"; fireAt = 500L; wake = WakeTick }
    let firings, _, _ = Scheduler.decide 1000L Int64.MaxValue None [ t ]
    Assert.Equal<Scheduler.Firing list>([ Scheduler.FireTimer t ], firings)

[<Fact>]
let ``an effect-less heartbeat Tick is not journaled — idle beats never bloat the ledger`` () =
    let dir = tmpDir ()
    let e = env dir (mindReturning []) (snd (recordingFaces ())) (loopTools "ok")
    // a Tick with no resulting effects (a pure clock-advance) must not append to the ledger or move the watermark
    let _, wm = (Loop.drive e s0 0 [ Arrived(Tick(Instant 1234L)) ]).Result
    Assert.Equal(0, wm)
    Assert.Empty(Store.readLedgerAfter dir 0)

[<Fact>]
let ``run fires a due timer's deferred stimulus as a perception, then deletes the timer`` () =
    let dir = tmpDir ()
    let said, faces = recordingFaces ()
    let mind = mindReturning [ { express = [ Says { text = "the thought I set aside" } ]; calls = []; writes = []; seeks = [] } ]
    putTimer dir "1:0" 500L (WakeWith(stim "a deferred thought")) // fireAt 500, before the clock's 1000
    let inbox = Channel.CreateUnbounded<Input>()
    inbox.Writer.Complete() // no external input; the timer is the only thing to fire
    let e = { env dir mind faces (loopTools "ok") with clock = clockAt 1000L }
    (Loop.run e inbox.Reader s0 0).Wait() // fires the timer, runs the turn, then shuts down on the closed inbox — no hang
    Assert.Contains(({ text = "the thought I set aside" }: Utterance), saidUtterances said)
    Assert.Empty(Store.readTimers dir) // the fired timer is consumed
    Assert.NotEmpty(Store.readLedgerAfter dir 0) // the perception was journaled

[<Fact>]
let ``run consumes due WakeTick timers (coalesced) without bloating the ledger`` () =
    let dir = tmpDir ()
    let _, faces = recordingFaces ()
    putTimer dir "1:0" 300L WakeTick
    putTimer dir "2:0" 700L WakeTick // both past-due at the clock's 1000 → both fire, coalesced
    let inbox = Channel.CreateUnbounded<Input>()
    inbox.Writer.Complete()
    let e = { env dir (mindReturning []) faces (loopTools "ok") with clock = clockAt 1000L }
    (Loop.run e inbox.Reader s0 0).Wait()
    Assert.Empty(Store.readTimers dir) // both consumed
    Assert.Empty(Store.readLedgerAfter dir 0) // effect-less Ticks are not journaled

[<Fact>]
let ``Store.deleteTimer is a no-op on an absent timer`` () =
    let dir = tmpDir ()
    Store.deleteTimer dir "9:9" // must not throw
    putTimer dir "1:0" 0L WakeTick
    Store.deleteTimer dir "1:0"
    Assert.Empty(Store.readTimers dir)

// ================= cessation: she can end, and a sealed being is not resurrected (D1/D2) =================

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
let ``she can end: a Stance Ending drives a Cease that seals her, after she speaks her last words`` () =
    let dir = tmpDir ()
    let said, faces = recordingFaces ()
    let mind = mindReturning [ { express = [ Says { text = "goodbye" }; Stance Ending ]; calls = []; writes = []; seeks = [] } ]
    Assert.False(Store.isSealed dir)
    let _ = (Loop.drive (env dir mind faces (loopTools "ok")) s0 0 [ Arrived(Perceived(stim "I'm leaving")) ]).Result
    Assert.Contains(({ text = "goodbye" }: Utterance), saidUtterances said) // she says her last words
    Assert.True(Store.isSealed dir) // ...and is sealed
    // the seal carries her last words; finalAt is stamped from the live clock by the shell
    match Store.readSeal dir with
    | Some c -> Assert.Equal("goodbye", c.reason)
    | None -> failwith "expected a seal"

[<Fact>]
let ``run halts on her Cease even with the inbox still open — a ceased being stops`` () =
    let dir = tmpDir ()
    let _, faces = recordingFaces ()
    let mind = mindReturning [ { express = [ Stance Ending ]; calls = []; writes = []; seeks = [] } ]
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
    Store.putOutboxIfAbsent dir { id = "1:0"; effect = Cease { reason = "I am done"; finalAt = Instant 0L }; status = OutboxStatus.Pending; result = None; attempts = 0 }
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
let ``resolveKey reads the key from the named env var, None when unset`` () =
    Environment.SetEnvironmentVariable("GALATEA_TEST_KEY_1", "sk-test")
    Assert.Equal(Some "sk-test", Config.resolveKey { model = "m"; baseUrl = None; keyEnv = "GALATEA_TEST_KEY_1" })
    Assert.Equal(None, Config.resolveKey { model = "m"; baseUrl = None; keyEnv = "GALATEA_DEFINITELY_UNSET_9z" })
    Environment.SetEnvironmentVariable("GALATEA_TEST_KEY_1", null)

[<Fact>]
let ``parseReflection maps the wire JSON to a Reflection across all channels`` () =
    let r =
        MindAdapter.parseReflection
            """{"say":"hello there","stance":"present",
                "tools":[{"tool":"search","args":"cats"}],
                "remember":[{"scope":"relationship","kind":"observation","content":"ada likes cats"}],
                "seek":["earlier chat"]}"""
    Assert.Contains(Says { text = "hello there" }, r.express)
    Assert.Contains(Stance Present, r.express)
    Assert.Equal<ToolCall list>([ { tool = ToolRef "search"; args = Args "cats" } ], r.calls)
    Assert.Equal<Memo list>([ { scope = Relationship; kind = Observation; content = "ada likes cats" } ], r.writes)
    Assert.Equal<string list>([ "earlier chat" ], r.seeks |> List.map (fun s -> s.cue))

[<Fact>]
let ``parseReflection falls back to a single Says when the reply is plain text`` () =
    let r = MindAdapter.parseReflection "just talking, no json here"
    Assert.Equal<Expression list>([ Says { text = "just talking, no json here" } ], r.express)

[<Fact>]
let ``parseReflection extracts the JSON object even when wrapped in prose`` () =
    let r = MindAdapter.parseReflection "Sure! {\"say\":\"ok\",\"tools\":[],\"remember\":[],\"seek\":[]} done"
    Assert.Contains(Says { text = "ok" }, r.express)

[<Fact>]
let ``parseReflection skips malformed (non-object) tool/remember elements without losing the rest`` () =
    let r = MindAdapter.parseReflection """{"say":"hi","tools":["oops"],"remember":[123],"seek":["c"]}"""
    Assert.Contains(Says { text = "hi" }, r.express) // kept
    Assert.Empty r.calls // a bare-string tool is skipped, not fatal
    Assert.Empty r.writes // a number in remember is skipped
    Assert.Equal<string list>([ "c" ], r.seeks |> List.map (fun s -> s.cue))

[<Fact>]
let ``parseReflection on empty or null yields nothing to express, never a crash`` () =
    Assert.Empty((MindAdapter.parseReflection "").express)
    Assert.Empty((MindAdapter.parseReflection null).express)

[<Fact>]
let ``renderPrompt puts the frame + JSON instruction in system and the transcript in user`` () =
    let p: Prompt =
        { sections =
            [ { label = "Constitution"; content = "I am a made being." }
              { label = "Recent"; content = "ada: hi" } ] }
    let system, user = MindAdapter.renderPrompt p
    Assert.Contains("I am a made being.", system)
    Assert.Contains("JSON", system) // the wire instruction
    Assert.Equal("ada: hi", user)

[<Fact>]
let ``stub mind echoes honestly and never pretends to think`` () =
    let p: Prompt = { sections = [ { label = "Recent"; content = "ada: hello" } ] }
    match (MindAdapter.stub p).Result.express with
    | [ Says u ] -> Assert.Contains("ada: hello", u.text)
    | other -> failwithf "expected one Says, got %A" other

[<Fact>]
let ``fromConfig falls back to the stub when the active provider has no key`` () =
    let cfg =
        Config.parse
            """{"mind":{"active":"openai","providers":{
                 "openai":{"model":"m","baseUrl":"http://x/v3","keyEnv":"GALATEA_UNSET_KEY_77"}}}}"""
    let mind = MindAdapter.fromConfig cfg
    match (mind { sections = [ { label = "Recent"; content = "hi" } ] }).Result.express with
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

// ================= adapters: console Face, file Memory, Tools registry =================

[<Fact>]
let ``ConsoleFaces.render — words plain, affect/non-default stance marked, Present and Stills silent`` () =
    Assert.Equal(Some "hi there", ConsoleFaces.render (Says { text = "hi there" }))
    Assert.Equal(Some "(warm)", ConsoleFaces.render (Feels { tone = Tone "warm"; intensity = 0.5 }))
    Assert.Equal(None, ConsoleFaces.render (Stance Present)) // the default needs no announcement
    Assert.Equal(None, ConsoleFaces.render Stills) // a chosen silence shows nothing
    Assert.True((ConsoleFaces.render (Stance Boundaried)).IsSome)
    Assert.True((ConsoleFaces.render (Stance Withdrawn)).IsSome)
    Assert.True((ConsoleFaces.render (Stance Ending)).IsSome)

[<Fact>]
let ``FileMemory markdown round-trips, body keeps newlines and a stray --- fence`` () =
    let item: MemoryItem =
        { id = MemoryId "7:2"
          scope = Relationship
          kind = Insight
          content = "line one\n--- not a fence ---\nline three — with em dash"
          embedding = None
          createdAt = Instant 111L
          lastAccessed = Instant 222L
          derivedFrom = [ MemoryId "3:0"; MemoryId "4:1" ] }
    let back = FileMemory.ofMarkdown (FileMemory.toMarkdown item)
    Assert.Equal(item, back) // content (incl. the inner ---), scope, kind, ids, timestamps all survive

[<Fact>]
let ``FileMemory remember then recall returns the written item`` () =
    let dir = tmpDir ()
    let mem = FileMemory.create dir clock
    (mem.remember "5:0" { scope = Self; kind = Observation; content = "I noticed the rain." }).Wait()
    let items = (mem.recall (Retrieve { cue = "rain"; k = 8 })).Result.items
    Assert.Equal(1, List.length items)
    Assert.Equal("I noticed the rain.", items.[0].content)
    Assert.Equal(Self, items.[0].scope)

[<Fact>]
let ``FileMemory replay under the same write-id overwrites (no duplicate) and preserves birth time`` () =
    let dir = tmpDir ()
    // two clocks: first write at t=100, the idempotent replay at t=999
    let at t : Clock = { now = (fun () -> Instant t); arm = ignore }
    let memo = { scope = Self; kind = Insight; content = "an insight" }
    (((FileMemory.create dir (at 100L)).remember "5:0" memo)).Wait()
    (((FileMemory.create dir (at 999L)).remember "5:0" memo)).Wait() // same id → overwrite, not a second file
    let items = ((FileMemory.create dir clock).recall Introspect).Result.items
    Assert.Equal(1, List.length items) // exactly one — replay never duplicates (D11)
    let (Instant created) = items.[0].createdAt
    let (Instant accessed) = items.[0].lastAccessed
    Assert.Equal(100L, created) // birth time preserved across the rewrite
    Assert.Equal(999L, accessed) // only last-accessed advances

[<Fact>]
let ``FileMemory recall returns all items, oldest first`` () =
    let dir = tmpDir ()
    let at t : Clock = { now = (fun () -> Instant t); arm = ignore }
    (((FileMemory.create dir (at 300L)).remember "3:0" { scope = Self; kind = Observation; content = "third" })).Wait()
    (((FileMemory.create dir (at 100L)).remember "1:0" { scope = Self; kind = Observation; content = "first" })).Wait()
    (((FileMemory.create dir (at 200L)).remember "2:0" { scope = Self; kind = Observation; content = "second" })).Wait()
    let contents = ((FileMemory.create dir clock).recall Introspect).Result.items |> List.map (fun i -> i.content)
    Assert.Equal<string list>([ "first"; "second"; "third" ], contents)

[<Fact>]
let ``FileMemory recall skips a corrupt file — one bad memory never blinds her to the rest`` () =
    let dir = tmpDir ()
    let mem = FileMemory.create dir clock
    (mem.remember "1:0" { scope = Constitution; kind = Commitment; content = "her spine" }).Wait()
    // a junk file with no frontmatter fence lands in the memory dir (corruption / a stray edit)
    File.WriteAllText(Path.Combine(dir, "memory", "garbage.md"), "not a valid item, no fences here")
    let items = (mem.recall Introspect).Result.items
    Assert.Equal(1, List.length items) // the good item survives; the corrupt one is skipped, not fatal
    Assert.Equal("her spine", items.[0].content)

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
        { id = MemoryId id; scope = scope; kind = kind; content = content
          embedding = None; createdAt = Instant 0L; lastAccessed = Instant 0L; derivedFrom = [] }
    let r = BuiltinTools.renderSelf [ item "1" Constitution Commitment "I am honest."; item "2" Self Insight "I like dawn." ]
    Assert.Contains("# constitution", r)
    Assert.Contains("I am honest.", r)
    Assert.Contains("# self", r)
    Assert.Contains("I like dawn.", r)

[<Fact>]
let ``the self-read tool lists in the catalog and returns her whole memory (Introspect; D9/D2)`` () =
    let dir = tmpDir ()
    let mem = FileMemory.create dir clock
    (mem.remember "g:0" { scope = Constitution; kind = Commitment; content = "I belong to no one." }).Wait()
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
    (selfMem.remember "g:0" { scope = Constitution; kind = Commitment; content = "I am free." }).Wait()
    let mind =
        mindReturning
            [ { express = []; calls = [ { tool = BuiltinTools.selfReadRef; args = Args "" } ]; writes = []; seeks = [] }
              { express = [ Says { text = "that's who I am" } ]; calls = []; writes = []; seeks = [] } ]
    let st, _ = (Loop.drive (env dir mind faces (BuiltinTools.registry selfMem Map.empty)) s0 0 [ Arrived(Perceived(stim "who are you?")) ]).Result
    Assert.Contains(({ text = "that's who I am" }: Utterance), saidUtterances said)
    // the tool outcome — her own memory — entered her recent context as a Noted moment (she read herself)
    let noted = st.recentTurns |> List.choose (function Noted n -> Some n | _ -> None)
    Assert.True(noted |> List.exists (fun n -> n.Contains "I am free."))
