module Galatea.Runtime.Tests

open System
open System.IO
open Xunit
open Galatea.Core
open Galatea.Runtime

// ---- fixtures ----

let now0 = Instant 1000L
let s0 = State.initial now0
let msg text = { source = Person(PersonId "ada"); content = [ Text text ] }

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
let ``a Perceived carrying an image Blob round-trips through the ledger JSON`` () =
    // a multipart Perceived with a Blob ref is journaled and re-folded on recovery, so pin the Image union case.
    let ev =
        Perceived
            { source = Person(PersonId "ada")
              content = [ Image { hash = "abc123"; mediaType = "image/png" }; Text "what is this?" ] }
    Assert.Equal(ev, Json.deserialize<Event>(Json.serialize ev))

[<Fact>]
let ``a rich State round-trips through JSON — DU-keyed pending map included`` () =
    let s =
        { s0 with
            counter = 3
            active = true
            outstanding = 2
            rouse = true
            repeats = 1
            lastIntent =
                Some
                    { express = [ "hi" ]
                      calls = [ { tool = ToolRef "t"; args = Args "a" } ]
                      writes = [ Write(Self, Insight, [ Text "x" ]) ]
                      after = Continue }
            pending = Map.ofList [ (Pending 1, AwaitingThink); (Pending 2, AwaitingInvoke) ] }
    Assert.Equal(s, Json.deserialize<State>(Json.serialize s))

[<Fact>]
let ``each Effect kind round-trips through JSON`` () =
    let effs =
        [ Think(Pending 1)
          Express "hello"
          Invoke(Pending 2, { tool = ToolRef "search"; args = Args "cats" })
          Remember(Write(Relationship, Observation, [ Text "ada likes tea" ]))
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
    let intent = { express = []; calls = []; writes = [ Write(Relationship, Observation, [ Text "ada likes tea" ]) ]; after = Rest }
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
