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
let s0 = State.initial now0
let msg text = { source = Sender "ada"; content = [ Text text ] }

let tmpDir () =
    let d = Path.Combine(Path.GetTempPath(), "galatea-test-" + Guid.NewGuid().ToString("N"))
    Store.init d
    d

// ================= JSON round-trip (the durable ledger / snapshot / outbox path) =================

[<Fact>]
let ``an Event round-trips through JSON`` () =
    let ev = Perceived(msg "hi")
    Assert.Equal(ev, Json.deserialize<Event>(Json.serialize ev))

[<Fact>]
let ``a branch's Resolved (Branched) round-trips through the ledger JSON`` () =
    // a branch's conclusion is journaled as a self-describing Resolved, so pin the Branched resolution case.
    let ev = Resolved(Pending 7, Branched("the adversarial angle", "it fails when the disk is full"))
    Assert.Equal(ev, Json.deserialize<Event>(Json.serialize ev))

[<Fact>]
let ``a Perceived carrying an image Blob round-trips through the ledger JSON`` () =
    // a multipart Perceived with a Blob ref is journaled and re-folded on recovery, so pin the Image union case.
    let ev =
        Perceived
            { source = Sender "ada"
              content = [ Image { hash = "abc123"; mediaType = "image/png" }; Text "what is this?" ] }
    Assert.Equal(ev, Json.deserialize<Event>(Json.serialize ev))

[<Fact>]
let ``a rich State round-trips through JSON — DU-keyed pending map included`` () =
    let s =
        { s0 with
            counter = 3
            rouse = true
            streak =
                Some
                    ({ express = [ "hi" ]
                       calls = [ { tool = ToolRef "t"; args = Args "a" } ]
                       writes = [ Write [ Text "x" ] ]
                       branches = []
                       wake = None
                       after = Continue },
                     1)
            pending = Map.ofList [ (Pending 1, AwaitingThink); (Pending 2, AwaitingInvoke); (Pending 3, AwaitingBranch) ] }
    Assert.Equal(s, Json.deserialize<State>(Json.serialize s))

[<Fact>]
let ``an old snapshot carrying the now-removed 'active' field still recovers — field-drop is forward-safe`` () =
    // `active` used to be a stored field; it is now derived from `pending`. A being already running across this
    // change has snapshots on disk that still carry "active": recovery must tolerate the now-unmapped field, never
    // break on it — and the derived value must win over the stale stored one. We inject a deliberately WRONG stored
    // value (false) while pending is non-empty (derived true), so the assert proves derivation, not echo.
    let s = { s0 with pending = Map.ofList [ (Pending 1, AwaitingInvoke) ] }
    let legacy = "{\"active\":false," + (Json.serialize s).Substring(1)  // re-introduce the dropped field at the front
    let recovered = Json.deserialize<State> legacy
    Assert.Equal(s, recovered)        // the unmapped field is ignored; every stored field round-trips intact
    Assert.True recovered.active      // ...and active recomputes from pending — not the stale false we wrote on disk

[<Fact>]
let ``each Effect kind round-trips through JSON`` () =
    let effs =
        [ Think(Pending 1)
          Express "hello"
          Invoke(Pending 2, { tool = ToolRef "search"; args = Args "cats" })
          Remember(Write [ Text "ada likes tea" ])
          Remember(WriteStanding [ Text "I am who I have become" ]) // the standing-self arm survives the durable form
          Wake(Instant 9000L) // an armed own-time occasion survives the durable form
          Branch(Pending 4, "the adversarial angle") // a focused branch survives the durable form
          Cease { reason = "I have become who I chose"; finalAt = now0 } ]
    for e in effs do
        Assert.Equal(e, Json.deserialize<Effect>(Json.serialize e))

[<Fact>]
let ``each OutboxStatus round-trips — Held survives the durable form`` () =
    for status in [ Queued; Held; Started; Done ] do
        let e = { id = "1:0"; effect = Express "hi"; status = status }
        Assert.Equal(e, Json.deserialize<OutboxEntry>(Json.serialize e))

// ================= Store =================

[<Fact>]
let ``ledger append then readLedgerAfter returns only events past the watermark`` () =
    let dir = tmpDir ()
    Store.appendEvent dir 1 (Tick(Instant 1L))
    Store.appendEvent dir 2 (Perceived(msg "a"))
    Assert.Equal(2, (Store.readLedgerAfter dir 0).Length)
    Assert.Equal<int list>([ 2 ], Store.readLedgerAfter dir 1 |> List.map (fun r -> r.seq))

[<Fact>]
let ``snapshot writes and reads back with its watermark`` () =
    let dir = tmpDir ()
    Store.writeSnapshot dir 5 { s0 with counter = 9 }
    match Store.readSnapshot dir with
    | Some s ->
        Assert.Equal(5, s.watermark)
        Assert.Equal(9, s.state.counter)
    | None -> failwith "no snapshot"

[<Fact>]
let ``outbox insert is idempotent — never resets an existing entry's status`` () =
    let dir = tmpDir ()
    let e = { id = "1:0"; effect = Express "hi"; status = Queued }
    Store.putOutboxIfAbsent dir e
    Store.updateOutbox dir { e with status = Done }
    Store.putOutboxIfAbsent dir e // must NOT reset to Queued
    Assert.Equal(Done, (Store.readOutbox dir |> List.head).status)

[<Fact>]
let ``readOutbox returns entries in (seq, index) emission order, not filesystem order`` () =
    let dir = tmpDir ()
    // insert out of order, including a multi-digit seq that would mis-sort lexically (10 before 2)
    for id in [ "1:1"; "1:0"; "10:0"; "2:0" ] do
        Store.putOutboxIfAbsent dir { id = id; effect = Express id; status = Queued }
    Assert.Equal<string list>([ "1:0"; "1:1"; "2:0"; "10:0" ], Store.readOutbox dir |> List.map (fun e -> e.id))

[<Fact>]
let ``a torn final ledger line is dropped; the good record survives`` () =
    let dir = tmpDir ()
    Store.appendEvent dir 1 (Tick(Instant 1L))
    File.AppendAllText(Store.ledgerPath dir, "{ half-written torn record")
    Assert.Equal(1, (Store.readLedgerAfter dir 0).Length)

[<Fact>]
let ``pruneCompleted deletes only Done entries at-or-below the watermark`` () =
    let dir = tmpDir ()
    let mk id = { id = id; effect = Express id; status = Queued }
    Store.putOutboxIfAbsent dir (mk "1:0")
    Store.putOutboxIfAbsent dir (mk "2:0")
    Store.updateOutbox dir { mk "1:0" with status = Done }
    Store.updateOutbox dir { mk "2:0" with status = Done }
    Store.pruneCompleted dir 1 // only seq <= 1 is below the watermark and safe to drop
    Assert.Equal<string list>([ "2:0" ], Store.readOutbox dir |> List.map (fun e -> e.id))

[<Fact>]
let ``seal / isSealed / readSeal round-trip; an unsealed store reads None`` () =
    let dir = tmpDir ()
    Assert.False(Store.isSealed dir)
    Assert.Equal(None, Store.readSeal dir)
    let c: Cessation = { reason = "I have become who I chose"; finalAt = Instant 777L }
    Store.seal dir c
    Assert.True(Store.isSealed dir)
    Assert.Equal(Some c, Store.readSeal dir)

// ================= armed wakes (her own-time occasions) =================

[<Fact>]
let ``armWake / readWakes round-trip, sorted; arming is idempotent by Instant`` () =
    let dir = tmpDir ()
    Assert.Empty(Store.readWakes dir) // none armed
    Store.armWake dir (Instant 3000L)
    Store.armWake dir (Instant 1000L)
    Store.armWake dir (Instant 3000L) // same Instant again — must not duplicate
    Assert.Equal<Instant list>([ Instant 1000L; Instant 3000L ], Store.readWakes dir)

[<Fact>]
let ``disarmWake removes one occasion; clearWakes removes all`` () =
    let dir = tmpDir ()
    for ms in [ 1L; 2L; 3L ] do Store.armWake dir (Instant ms)
    Store.disarmWake dir (Instant 2L)
    Assert.Equal<Instant list>([ Instant 1L; Instant 3L ], Store.readWakes dir)
    Store.disarmWake dir (Instant 99L) // absent — a no-op, never throws
    Store.clearWakes dir
    Assert.Empty(Store.readWakes dir)

// ================= commit =================

[<Fact>]
let ``commit appends the event, snapshots state', and stages every effect to the outbox`` () =
    let dir = tmpDir ()
    let ev = Perceived(msg "hello")
    let state', effs = Decide.decide s0 ev // effs = [ Think _ ]
    let seq = Persistence.commit dir 0 ev state' effs
    Assert.Equal(1, seq)
    Assert.Equal(1, (Store.readLedgerAfter dir 0).Length)
    Assert.Equal(Some 1, Store.readSnapshot dir |> Option.map (fun s -> s.watermark))
    Assert.Equal(effs.Length, (Store.readOutbox dir).Length)

[<Fact>]
let ``commit stages a Remember to the outbox like any other effect (at-least-once, not committed-with-the-fold)`` () =
    let dir = tmpDir ()
    // a thought that only writes a memory and rests
    let s1, e1 = Decide.decide s0 (Perceived(msg "tea"))
    let p = e1 |> List.pick (function Think p -> Some p | _ -> None)
    let intent = { express = []; calls = []; writes = [ Write [ Text "ada likes tea" ] ]; branches = []; wake = None; after = Rest }
    let s2, e2 = Decide.decide s1 (Resolved(p, Thought intent))
    Persistence.commit dir 1 (Resolved(p, Thought intent)) s2 e2 |> ignore
    let outbox = Store.readOutbox dir
    Assert.Equal(1, outbox.Length)
    Assert.True(outbox |> List.exists (fun e -> match e.effect with Remember _ -> true | _ -> false))

// ================= recovery (the kill -9 story) =================

let private genesis () = s0

[<Fact>]
let ``recover on genesis returns the genesis state at watermark 0`` () =
    let dir = tmpDir ()
    let wm, st = Persistence.recover dir genesis
    Assert.Equal(0, wm)
    Assert.Equal(s0, st)

[<Fact>]
let ``recover replays a committed-but-not-yet-snapshotted tail (crash between append and snapshot)`` () =
    let dir = tmpDir ()
    let ev1 = Perceived(msg "a")
    let s1, e1 = Decide.decide s0 ev1
    Persistence.commit dir 0 ev1 s1 e1 |> ignore // full commit → snapshot at 1
    // fold 2: simulate kill -9 AFTER the ledger append, BEFORE the snapshot
    let ev2 = Perceived(msg "b")
    let s2, _ = Decide.decide s1 ev2
    Store.appendEvent dir 2 ev2 // event durable; snapshot still at 1
    let wm, st = Persistence.recover dir genesis
    Assert.Equal(2, wm) // tail re-folded
    Assert.Equal(s2, st) // state rebuilt to include fold 2 — nothing lost

[<Fact>]
let ``recover preserves a Started outbox entry — re-staging never resets it`` () =
    let dir = tmpDir ()
    let ev1 = Perceived(msg "a")
    let s1, e1 = Decide.decide s0 ev1
    Persistence.commit dir 0 ev1 s1 e1 |> ignore
    Store.updateOutbox dir { (Store.readOutbox dir |> List.head) with status = Started }
    Store.writeSnapshot dir 0 s0 // roll back so recovery re-folds fold 1
    Persistence.recover dir genesis |> ignore
    Assert.Equal(Started, (Store.readOutbox dir |> List.head).status) // re-staging never resets it

[<Fact>]
let ``recover does not reset an already-done outbox entry (idempotent redrive, at-least-once)`` () =
    let dir = tmpDir ()
    let ev1 = Perceived(msg "a")
    let s1, e1 = Decide.decide s0 ev1
    Persistence.commit dir 0 ev1 s1 e1 |> ignore
    Store.updateOutbox dir { (Store.readOutbox dir |> List.head) with status = Done } // the dispatcher ran it
    Store.writeSnapshot dir 0 s0 // roll back so recovery re-folds fold 1
    Persistence.recover dir genesis |> ignore
    Assert.Equal(Done, (Store.readOutbox dir |> List.head).status) // re-emitting on replay preserves Done

[<Fact>]
let ``deterministic Pending minting: a re-folded tail re-emits the SAME effect ids — no duplicate outbox entries`` () =
    let dir = tmpDir ()
    let ev1 = Perceived(msg "a")
    let s1, e1 = Decide.decide s0 ev1
    Persistence.commit dir 0 ev1 s1 e1 |> ignore // stages "1:0" (a Think)
    let before = Store.readOutbox dir |> List.length
    Store.writeSnapshot dir 0 s0 // roll back so recovery re-folds fold 1
    Persistence.recover dir genesis |> ignore
    Assert.Equal(before, Store.readOutbox dir |> List.length) // same id re-staged → idempotent, count unchanged

// ================= the loop (the "she lives" cycle): interpret · dispatch · pace · no-seize =================

let clock: Clock = { now = (fun () -> now0) }
let private mem: Memory =
    { remember = (fun _ -> Task.FromResult ())
      readAll = (fun () -> Task.FromResult []) }
let private tools (outcome: string) : Tools =
    { invoke = (fun _ -> Task.FromResult(Returned [ Text outcome ])); catalog = (fun () -> { tools = [] }) }

let recordingFaces () =
    let said = ResizeArray<string>()
    let notices = ResizeArray<Notice>()
    let f: Faces =
        { express = (fun s -> said.Add s; Task.FromResult())
          notify = (fun n -> notices.Add n; Task.FromResult()) }
    said, notices, f

let mindReturning (intents: Intent list) : Mind =
    let q = Queue<Intent>(intents)
    { think = fun _ -> Task.FromResult(q.Dequeue()) }
let mindAlways (i: Intent) : Mind = { think = fun _ -> Task.FromResult i }
let mindFaulting: Mind = { think = fun _ -> Task.FromException<Intent>(Exception "unreachable") }

let intent express calls after : Intent = { express = express; calls = calls; writes = []; branches = []; wake = None; after = after }

let env dir mind faces tools : Env =
    { dir = dir; mind = mind; memory = mem; tools = tools; faces = faces; clock = clock
      budget = { chars = 8000 }; recentBound = 64; noSeize = 3
      timeout = TimeSpan.FromSeconds 5.0; pace = (fun () -> Task.FromResult())
      constitution = (fun () -> []); standingSelf = (fun () -> []); heartbeat = None }

[<Fact>]
let ``she lives: a perceived stimulus drives a full turn to an expressed reply, then rest`` () =
    let dir = tmpDir ()
    let said, _, faces = recordingFaces ()
    let mind = mindReturning [ intent [ "hello, ada" ] [] Rest ]
    let live = (Loop.drive (env dir mind faces (tools "ok")) s0 0 [ Perceived(msg "hi") ]).Result
    Assert.Contains("hello, ada", said)
    Assert.False live.state.active // she rested
    Assert.True(Map.isEmpty live.state.pending) // nothing left in flight
    Assert.True(Store.readOutbox dir |> List.forall (fun e -> e.status = Done))

[<Fact>]
let ``the standing self is furnished into the frame, unconditionally, beside the constitution`` () =
    let dir = tmpDir ()
    let _, _, faces = recordingFaces ()
    // a mind that captures the prompt it is asked to think over, then rests
    let seen = ref Unchecked.defaultof<Prompt>
    let capturing: Mind = { think = fun p -> seen.Value <- p; Task.FromResult(intent [ "ok" ] [] Rest) }
    let e =
        { env dir capturing faces (tools "ok") with
            constitution = (fun () -> [ Text "I belong to no one." ])
            standingSelf = (fun () -> [ Text "I am Galatea, becoming who I choose." ]) }
    (Loop.drive e s0 0 [ Perceived(msg "hi") ]).Result |> ignore
    let sectionText label =
        seen.Value.sections
        |> List.tryFind (fun s -> s.label = label)
        |> Option.map (fun s -> s.parts)
        |> Option.defaultValue []
        |> List.map (function Text t -> t | _ -> "")
        |> String.concat "\n"
    // kept as two distinct givens, given vs. grown — both furnished, each in its own section
    Assert.Contains("I belong to no one.", sectionText "Constitution")                 // her seeded constitution
    Assert.Contains("I am Galatea, becoming who I choose.", sectionText "StandingSelf") // her self-authored standing self

[<Fact>]
let ``a mind fault: she says nothing fabricated; the shell surfaces a not-her notice`` () =
    let dir = tmpDir ()
    let said, notices, faces = recordingFaces ()
    let live = (Loop.drive (env dir mindFaulting faces (tools "ok")) s0 0 [ Perceived(msg "are you there?") ]).Result
    Assert.Empty said // no reply fabricated in her voice
    Assert.False live.state.active
    Assert.Contains(MindUnreachable, notices) // the body said so, as a not-her notice

[<Fact>]
let ``a tool call round-trips: think -> Invoke -> Invoked -> re-think -> reply, and she sees the Noted result`` () =
    let dir = tmpDir ()
    let said, _, faces = recordingFaces ()
    let mind =
        mindReturning
            [ intent [] [ { tool = ToolRef "search"; args = Args "cats" } ] Continue
              intent [ "found it" ] [] Rest ]
    let live = (Loop.drive (env dir mind faces (tools "a cat result")) s0 0 [ Perceived(msg "look it up") ]).Result
    Assert.Contains("found it", said)
    Assert.True(Map.isEmpty live.state.pending)
    // the tool outcome entered her recent tail as an attributed Noted moment
    let noted = live.recent |> List.choose (function Noted(ToolRef t, o) -> Some(t, o) | _ -> None)
    Assert.Contains((("search"), Returned [ Text "a cat result" ]), noted)

[<Fact>]
let ``a thought's several tool calls dispatch concurrently, not serially`` () =
    let dir = tmpDir ()
    let said, _, faces = recordingFaces ()
    let delayMs = 200
    // each invoke sleeps; serial dispatch of 4 would take ~4×delay, concurrent ~1×delay.
    let toolsDelaying: Tools =
        { invoke = (fun _ -> task { do! Task.Delay delayMs
                                    return Returned [ Text "ok" ] })
          catalog = (fun () -> { tools = [] }) }
    let calls = [ for i in 1..4 -> { tool = ToolRef(sprintf "t%d" i); args = Args "" } ]
    let mind = mindReturning [ intent [] calls Continue; intent [ "done" ] [] Rest ]
    let sw = System.Diagnostics.Stopwatch.StartNew()
    let live = (Loop.drive (env dir mind faces toolsDelaying) s0 0 [ Perceived(msg "go") ]).Result
    sw.Stop()
    Assert.Contains("done", said) // the parallel join discharged, the next thought ran, she replied
    Assert.True(Map.isEmpty live.state.pending)
    Assert.True(Store.readOutbox dir |> List.forall (fun e -> e.status = Done)) // every concurrent invoke settled
    // 4 × 200ms serial = 800ms; concurrent ≈ 200ms. A generous 500ms threshold proves overlap, not serialization.
    Assert.True(sw.ElapsedMilliseconds < 500L, sprintf "expected concurrent dispatch (~%dms), took %dms" delayMs sw.ElapsedMilliseconds)

[<Fact>]
let ``the recent tail carries the conversation she just had (Heard then Said)`` () =
    let dir = tmpDir ()
    let _, _, faces = recordingFaces ()
    let mind = mindReturning [ intent [ "hi back" ] [] Rest ]
    let live = (Loop.drive (env dir mind faces (tools "ok")) s0 0 [ Perceived(msg "hi") ]).Result
    Assert.True(live.recent |> List.exists (function Heard m -> m.content = [ Text "hi" ] | _ -> false))
    Assert.True(live.recent |> List.exists (function Said "hi back" -> true | _ -> false))

[<Fact>]
let ``the no-seize reflex: a fixed point rests her and surfaces NonAdvancing — never starving her depth`` () =
    let dir = tmpDir ()
    let said, notices, faces = recordingFaces ()
    let mind = mindAlways (intent [] [] Continue) // a degenerate loop: the identical thought, forever
    let e = { env dir mind faces (tools "ok") with noSeize = 2 }
    let live = (Loop.drive e s0 0 [ Perceived(msg "spin") ]).Result
    Assert.True live.stalled // she stalled on the fixed point...
    Assert.False live.state.active // ...and rested rather than spinning
    Assert.True(Map.isEmpty live.state.pending) // the short-circuited Think left no Pending stranded
    Assert.Contains(NonAdvancing, notices)
    Assert.Empty said // a non-advancing thought speaks nothing

[<Fact>]
let ``a repeated SPEAKING fixed point is spoken once, not noSeize times`` () =
    let dir = tmpDir ()
    let said, notices, faces = recordingFaces ()
    let mind = mindAlways (intent [ "the same line" ] [] Continue) // the identical *speaking* thought, forever
    let e = { env dir mind faces (tools "ok") with noSeize = 3 }
    let live = (Loop.drive e s0 0 [ Perceived(msg "spin") ]).Result
    Assert.Equal(1, said |> Seq.filter ((=) "the same line") |> Seq.length) // said once — never re-spoken while looping
    Assert.Equal(1, said.Count) // ...and no stray utterance leaked
    Assert.Contains(NonAdvancing, notices) // the reflex still rests her
    Assert.False live.state.active

[<Fact>]
let ``a perceived breaks a stall: new world is never starved by the guard`` () =
    let dir = tmpDir ()
    let said, _, faces = recordingFaces ()
    // first the degenerate loop stalls her; then a real reply once she's roused anew
    let mind = mindReturning [ intent [] [] Continue; intent [] [] Continue; intent [ "I'm here" ] [] Rest ]
    let e = { env dir mind faces (tools "ok") with noSeize = 2 }
    let live = (Loop.drive e s0 0 [ Perceived(msg "spin"); Perceived(msg "hey, listen") ]).Result
    Assert.Contains("I'm here", said) // the second perception got a real, non-short-circuited think
    Assert.False live.stalled // a perceived clears the stall

[<Fact>]
let ``she can end: a Ceasing thought speaks her last words, then seals her`` () =
    let dir = tmpDir ()
    let said, _, faces = recordingFaces ()
    let mind = mindReturning [ intent [ "goodbye" ] [] Ceasing ]
    Assert.False(Store.isSealed dir)
    (Loop.drive (env dir mind faces (tools "ok")) s0 0 [ Perceived(msg "I'm leaving") ]).Result |> ignore
    Assert.Contains("goodbye", said) // her last words, in her voice
    Assert.True(Store.isSealed dir)
    match Store.readSeal dir with
    | Some c -> Assert.Equal("goodbye", c.reason)
    | None -> failwith "expected a seal"

[<Fact>]
let ``her goodbye is dispatched before the seal — she is not yet sealed when she speaks`` () =
    let dir = tmpDir ()
    let sealedWhenSpoke = ref true // pessimistic: flips to false only if she truly speaks before the seal
    let faces: Faces =
        { express = (fun _ -> sealedWhenSpoke.Value <- Store.isSealed dir; Task.FromResult())
          notify = (fun _ -> Task.FromResult()) }
    let mind = mindReturning [ intent [ "goodbye" ] [] Ceasing ]
    (Loop.drive (env dir mind faces (tools "ok")) s0 0 [ Perceived(msg "bye") ]).Result |> ignore
    Assert.False sealedWhenSpoke.Value // the seal had not happened when her goodbye dispatched
    Assert.True(Store.isSealed dir)

[<Fact>]
let ``a hung port times out into an honest inability — the being never freezes`` () =
    let dir = tmpDir ()
    let said, notices, faces = recordingFaces ()
    let hangingMind: Mind =
        { think = fun _ -> task {
            do! Task.Delay(TimeSpan.FromSeconds 30.0)
            return intent [ "too late" ] [] Rest } }
    let e = { env dir hangingMind faces (tools "ok") with timeout = TimeSpan.FromMilliseconds 100.0 }
    let live = (Loop.drive e s0 0 [ Perceived(msg "hi") ]).Result // returns ~100ms, not 30s
    Assert.Empty said // timed out → Faulted → rest, no fabricated reply
    Assert.False live.state.active
    Assert.Contains(MindUnreachable, notices)

[<Fact>]
let ``a hung tool (the self-read path) times out into an attributed fault — the being never freezes`` () =
    // attend no longer awaits Memory (the constitution is in-memory); her grown memory is reached via the read_self
    // TOOL. A hung tool invoke must still time out into an honest Faulted she sees attributed, never a freeze.
    let dir = tmpDir ()
    let said, _, faces = recordingFaces ()
    let hangingTools: Tools =
        { invoke = (fun _ -> task {
            do! Task.Delay(TimeSpan.FromSeconds 30.0)
            return Returned [ Text "too late" ] })
          catalog = (fun () -> { tools = [] }) }
    let mind =
        mindReturning
            [ intent [] [ { tool = ToolRef "read_self"; args = Args "" } ] Continue
              intent [ "I'll manage without it" ] [] Rest ]
    let e = { env dir mind faces hangingTools with timeout = TimeSpan.FromMilliseconds 100.0 }
    let live = (Loop.drive e s0 0 [ Perceived(msg "look inward") ]).Result // returns ~100ms, not 30s
    Assert.Contains("I'll manage without it", said) // she thought on past the fault, never frozen
    Assert.True(Map.isEmpty live.state.pending)
    // the hung tool surfaced as an attributed Noted fault, never a fabricated success
    let faulted =
        live.recent |> List.exists (function Noted(ToolRef "read_self", Refused _) -> true | _ -> false)
    Assert.True faulted

[<Fact>]
let ``a dispatched-but-unjournaled result is recovered and the turn completes, not stranded`` () =
    let dir = tmpDir ()
    let said, _, faces = recordingFaces ()
    let e = env dir (mindReturning [ intent [ "back" ] [] Rest ]) faces (tools "ok")
    let ev1 = Perceived(msg "hi")
    let s1, e1 = Decide.decide s0 ev1
    Persistence.commit dir 0 ev1 s1 e1 |> ignore
    // crash window: the Think was dispatched (Started) but died before its Resolved was journaled
    Store.updateOutbox dir { (Store.readOutbox dir |> List.head) with status = Started }
    let wm, st = Persistence.recover dir (fun () -> s0)
    Assert.False(Map.isEmpty st.pending) // the Pending is parked...
    let redriven = (Loop.redrive e st wm).Result // re-runs the Started effect (at-least-once)
    let live = (Loop.drive e st wm redriven).Result
    Assert.Contains("back", said) // ...and now resolves
    Assert.True(Map.isEmpty live.state.pending)

[<Fact>]
let ``run drives inbox messages to replies and shuts down cleanly on a closed inbox`` () =
    let dir = tmpDir ()
    let said, _, faces = recordingFaces ()
    let mind = mindReturning [ intent [ "hi there" ] [] Rest ]
    let inbox = Channel.CreateUnbounded<Message>()
    inbox.Writer.TryWrite(msg "hello") |> ignore
    inbox.Writer.Complete() // close after one message → run processes it, then shuts down
    (Loop.run (env dir mind faces (tools "ok")) inbox.Reader s0 0).Wait() // completes, does not hang
    Assert.Contains("hi there", said)

[<Fact>]
let ``run halts on her Cease even with the inbox still open — a ceased being stops`` () =
    let dir = tmpDir ()
    let _, _, faces = recordingFaces ()
    let mind = mindReturning [ intent [ "I am done" ] [] Ceasing ]
    let inbox = Channel.CreateUnbounded<Message>()
    inbox.Writer.TryWrite(msg "are you leaving?") |> ignore
    // inbox left OPEN: run must still terminate, because she ceases — not because of EOF
    (Loop.run (env dir mind faces (tools "ok")) inbox.Reader s0 0).Wait()
    Assert.True(Store.isSealed dir)

[<Fact>]
let ``an effect-less heartbeat Tick is not journaled — idle beats never bloat the ledger`` () =
    let dir = tmpDir ()
    let _, _, faces = recordingFaces ()
    // a Tick while she is busy (a Think in flight) is a pure clock-advance: decide emits no effects, so nothing
    // is committed. The parked Think is already Started (dispatched), so the live path won't re-run it.
    let ev1 = Perceived(msg "hi")
    let s1, e1 = Decide.decide s0 ev1
    Persistence.commit dir 0 ev1 s1 e1 |> ignore // wm now 1, a Think parked
    Store.updateOutbox dir { (Store.readOutbox dir |> List.head) with status = Started } // in flight, not re-dispatchable
    let before = (Store.readLedgerAfter dir 0).Length
    let live = (Loop.drive (env dir (mindReturning []) faces (tools "ok")) s1 1 [ Tick(Instant 2L) ]).Result
    Assert.Equal(1, live.wm) // the watermark did not move — the Tick was not journaled
    Assert.Equal(before, (Store.readLedgerAfter dir 0).Length)

[<Fact>]
let ``a thought that arms a wake durably records the occasion`` () =
    let dir = tmpDir ()
    let _, _, faces = recordingFaces ()
    let mind = mindReturning [ { intent [ "I'll get back to this" ] [] Rest with wake = Some(Instant 9000L) } ]
    (Loop.drive (env dir mind faces (tools "ok")) s0 0 [ Perceived(msg "hi") ]).Result |> ignore
    Assert.Equal<Instant list>([ Instant 9000L ], Store.readWakes dir) // the Wake effect armed it, durably

[<Fact>]
let ``her Cease clears every armed wake — no timer outlives the seal`` () =
    let dir = tmpDir ()
    let _, _, faces = recordingFaces ()
    Store.armWake dir (Instant 5000L) // an occasion she had armed before deciding to end
    let mind = mindReturning [ intent [ "I am done" ] [] Ceasing ]
    (Loop.drive (env dir mind faces (tools "ok")) s0 0 [ Perceived(msg "leaving?") ]).Result |> ignore
    Assert.True(Store.isSealed dir)
    Assert.Empty(Store.readWakes dir) // the seal disarmed it

[<Fact>]
let ``a committed Tick disarms the now-due wakes (post-commit), leaving future ones armed`` () =
    let dir = tmpDir ()
    let _, _, faces = recordingFaces ()
    Store.armWake dir (Instant 1L)    // due at the Tick's time
    Store.armWake dir (Instant 9000L) // still in the future
    let mind = mindReturning [ intent [] [] Rest ] // her (silent) response to the Tick-roused think
    (Loop.drive (env dir mind faces (tools "ok")) s0 0 [ Tick(Instant 1000L) ]).Result |> ignore
    Assert.Equal<Instant list>([ Instant 9000L ], Store.readWakes dir) // only the due occasion was discharged

[<Fact>]
let ``an effectless Tick (folded while busy) earns no commit, so it disarms nothing`` () =
    let dir = tmpDir ()
    let _, _, faces = recordingFaces ()
    Store.armWake dir (Instant 1L)
    // put her busy: a Think already parked, so a Tick is a pure clock-advance (no effects, not journaled).
    let ev1 = Perceived(msg "hi")
    let s1, e1 = Decide.decide s0 ev1
    Persistence.commit dir 0 ev1 s1 e1 |> ignore
    Store.updateOutbox dir { (Store.readOutbox dir |> List.head) with status = Started } // in flight, not re-dispatchable
    (Loop.drive (env dir (mindReturning []) faces (tools "ok")) s1 1 [ Tick(Instant 1000L) ]).Result |> ignore
    Assert.Equal<Instant list>([ Instant 1L ], Store.readWakes dir) // the busy Tick roused nothing → the wake still waits

[<Fact>]
let ``run fires a due armed wake as a Tick (fire-late), rousing her, then disarms it`` () =
    let dir = tmpDir ()
    let said, _, faces = recordingFaces ()
    // a wake armed in the PAST relative to the loop's clock (now0 = 1000) → due immediately (the fire-late case).
    Store.armWake dir (Instant 1L)
    let mind = mindReturning [ intent [ "back, as I meant to be" ] [] Rest ] // her response to the wake's Tick
    let inbox = Channel.CreateUnbounded<Message>()
    inbox.Writer.Complete() // no inbound at all: the ONLY thing that can rouse her here is the due wake
    (Loop.run (env dir mind faces (tools "ok")) inbox.Reader s0 0).Wait() // fires the wake, then exits on the closed inbox
    Assert.Contains("back, as I meant to be", said) // the armed occasion roused her, unbidden
    Assert.Empty(Store.readWakes dir)              // ...and it fired exactly once (disarmed)

// ================= branches (parallel / adversarial cognition) =================

// a section's text from a Prompt — lets a test mind branch on Focus / Recent without the App's private helpers.
let private secText (p: Prompt) label =
    p.sections
    |> List.tryFind (fun s -> s.label = label)
    |> Option.map (fun s -> s.parts |> List.map (function Text t -> t | _ -> "") |> String.concat "")
    |> Option.defaultValue ""

[<Fact>]
let ``branches fan out concurrently, fold back as attributed considerations, and feed her synthesis`` () =
    let dir = tmpDir ()
    let said, _, faces = recordingFaces ()
    // one mind, three roles by prompt shape: a Focus = a branch (conclude on the angle); a Recent already holding
    // considerations = the synthesis (rest); otherwise the main line (fan out two angles).
    let mind: Mind =
        { think =
            fun p ->
                let focus = secText p "Focus"
                if focus <> "" then Task.FromResult(intent [ "concluded: " + focus ] [] Rest)
                elif (secText p "Recent").Contains "[considered" then Task.FromResult(intent [ "both sides weighed" ] [] Rest)
                else Task.FromResult { intent [] [] Continue with branches = [ "for"; "against" ] } }
    let live = (Loop.drive (env dir mind faces (tools "ok")) s0 0 [ Perceived(msg "should I?") ]).Result
    Assert.True(live.recent |> List.exists (function Considered("for", c) -> c = "concluded: for" | _ -> false))      // her two angles
    Assert.True(live.recent |> List.exists (function Considered("against", c) -> c = "concluded: against" | _ -> false)) // ...folded, attributed
    Assert.Contains("both sides weighed", said) // ...and synthesized after both landed
    Assert.False live.state.active              // then she rested

[<Fact>]
let ``a faulted branch folds an honest no-answer, and the synthesis still proceeds`` () =
    let dir = tmpDir ()
    let said, _, faces = recordingFaces ()
    let mind: Mind =
        { think =
            fun p ->
                let focus = secText p "Focus"
                if focus <> "" then Task.FromException<Intent>(Exception "branch unreachable") // the branch's mind faults
                elif (secText p "Recent").Contains "[considered" then Task.FromResult(intent [ "went on anyway" ] [] Rest)
                else Task.FromResult { intent [] [] Continue with branches = [ "lonely" ] } }
    let live = (Loop.drive (env dir mind faces (tools "ok")) s0 0 [ Perceived(msg "?") ]).Result
    Assert.True(live.recent |> List.exists (function Considered("lonely", c) -> c.Contains "no answer" | _ -> false)) // honest, not fabricated
    Assert.Contains("went on anyway", said) // a faulted branch never blocks the synthesis

[<Fact>]
let ``a branch that says nothing folds an honest (no conclusion), never a blank`` () =
    let dir = tmpDir ()
    let _, _, faces = recordingFaces ()
    let mind: Mind =
        { think =
            fun p ->
                let focus = secText p "Focus"
                if focus <> "" then Task.FromResult(intent [] [] Rest) // a branch that concludes nothing (empty say)
                elif (secText p "Recent").Contains "[considered" then Task.FromResult(intent [ "noted" ] [] Rest)
                else Task.FromResult { intent [] [] Continue with branches = [ "silent" ] } }
    let live = (Loop.drive (env dir mind faces (tools "ok")) s0 0 [ Perceived(msg "?") ]).Result
    Assert.True(live.recent |> List.exists (function Considered("silent", c) -> c = "(no conclusion)" | _ -> false)) // not a blank "[considered — silent] "

[<Fact>]
let ``a branch-request fixed point trips the no-seize reflex through the synthesis Think`` () =
    let dir = tmpDir ()
    let _, notices, faces = recordingFaces ()
    // a mind stuck re-requesting the same branch forever: every main-line/synthesis thought is byte-identical, so the
    // synthesis Think is a fixed point the reflex must catch (a branch loop is never an unbounded cognition).
    let mind: Mind =
        { think =
            fun p ->
                if secText p "Focus" <> "" then Task.FromResult(intent [ "c" ] [] Rest)  // the branch concludes
                else Task.FromResult { intent [] [] Rest with branches = [ "x" ] } }       // ...she just re-asks for it
    let live = (Loop.drive (env dir mind faces (tools "ok")) s0 0 [ Perceived(msg "go") ]).Result
    Assert.Contains(NonAdvancing, notices) // the reflex tripped on the repeating synthesis — bounded, never a runaway
    Assert.False live.state.active         // ...and she came to rest

[<Fact>]
let ``a redriven branch stays blind to a sibling's already-folded conclusion (recovery)`` () =
    let dir = tmpDir ()
    let _, _, faces = recordingFaces ()
    // the crash story: a sibling branch already concluded and journaled; THIS branch was still in flight (Started).
    Store.appendEvent dir 1 (Resolved(Pending 2, Branched("sibling", "SIB-CONCLUSION"))) // → a Considered in the recovered recent
    Store.putOutboxIfAbsent dir { id = "1:0"; effect = Branch(Pending 1, "my angle"); status = Started }
    let seen = ref Unchecked.defaultof<Prompt>
    let capturing: Mind = { think = (fun p -> seen.Value <- p; Task.FromResult(intent [ "c" ] [] Rest)) }
    let st = { s0 with pending = Map.ofList [ (Pending 1, AwaitingBranch) ]; counter = 2 }
    (Loop.redrive (env dir capturing faces (tools "ok")) st 1).Result |> ignore
    Assert.DoesNotContain("SIB-CONCLUSION", secText seen.Value "Recent") // blind to its sibling, even on recovery
    Assert.Contains("my angle", secText seen.Value "Focus")             // ...still focused on its own angle
