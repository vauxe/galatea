module Galatea.Runtime.Tests

open Expecto
open Galatea.TestSupport

open System
open System.IO
open System.Threading.Tasks
open System.Threading.Channels
open System.Collections.Generic
open Galatea.Core
open Galatea.Runtime

// ---- fixtures ----

let now0 = Instant 1000L
let s0 = State.initial
let msg text = { source = Sender "ada"; content = [ Text text ] }

let tmpDir () =
    let d = Path.Combine(Path.GetTempPath(), "galatea-test-" + Guid.NewGuid().ToString("N"))
    Store.init d
    d

// ================= JSON round-trip (the durable ledger / snapshot / outbox path) =================

let ``an Event round-trips through JSON`` () =
    let ev = Perceived(msg "hi")
    Expect.equal (Json.deserialize<Event>(Json.serialize ev)) (ev) "should be equal"

let ``a Resolved Invoked round-trips through JSON carrying its ToolRef (self-attributed result)`` () =
    let ev = Resolved(Pending 5, Invoked(ToolRef "search", Returned [ Text "hit" ]))
    Expect.equal (Json.deserialize<Event>(Json.serialize ev)) (ev) "should be equal"
    let faulted = Resolved(Pending 6, Faulted "mind unreachable") // a MIND fault still carries no tool
    Expect.equal (Json.deserialize<Event>(Json.serialize faulted)) (faulted) "should be equal"

let ``a pre-change 1-field Invoked still loads — migrated to a generic tool attribution`` () =
    // reproduce a legacy ledger line (Invoked carried only the Outcome, no ToolRef) by serializing the current shape
    // and dropping the ToolRef field — robust to the exact JSON encoding.
    let node = System.Text.Json.Nodes.JsonNode.Parse(Json.serialize (Resolved(Pending 5, Invoked(ToolRef "search", Returned [ Text "hit" ]))))
    node.["Fields"].[1].["Fields"].AsArray().RemoveAt 0 // Resolved.Fields=[Pending, Resolution]; Invoked.Fields=[ToolRef, Outcome] → drop ToolRef
    match Json.deserialize<Event>(node.ToJsonString()) with
    | Resolved(Pending 5, Invoked(ToolRef t, Returned [ Text "hit" ])) -> Expect.equal (t) ("tool") "should be equal" // migrated to the generic attribution
    | other -> failwithf "expected a migrated Invoked, got %A" other

let ``a Perceived carrying an image Blob round-trips through the ledger JSON`` () =
    // a multipart Perceived with a Blob ref is journaled and re-folded on recovery, so pin the Image union case.
    let ev =
        Perceived
            { source = Sender "ada"
              content = [ Image { hash = "abc123"; mediaType = "image/png" }; Text "what is this?" ] }
    Expect.equal (Json.deserialize<Event>(Json.serialize ev)) (ev) "should be equal"

let ``a rich State round-trips through JSON — DU-keyed pending map included`` () =
    let s =
        { s0 with
            minted = 3
            rouse = true
            fixedPoint =
                Some
                    ({ express = [ "hi" ]
                       calls = [ { tool = ToolRef "t"; args = Args "a" } ]
                       writes = [ Write [ Text "x" ] ]
                       after = Continue },
                     1)
            pending = Map.ofList [ (Pending 1, AwaitingThink); (Pending 2, AwaitingInvoke) ] }
    Expect.equal (Json.deserialize<State>(Json.serialize s)) (s) "should be equal"

let ``an old snapshot carrying the now-removed 'active' field still recovers — field-drop is forward-safe`` () =
    // `active` used to be a stored field; it is now derived from `pending`. A being already running across this
    // change has snapshots on disk that still carry "active": recovery must tolerate the now-unmapped field, never
    // break on it — and the derived value must win over the stale stored one. We inject a deliberately WRONG stored
    // value (false) while pending is non-empty (derived true), so the assert proves derivation, not echo.
    let s = { s0 with pending = Map.ofList [ (Pending 1, AwaitingInvoke) ] }
    let legacy = "{\"active\":false," + (Json.serialize s).Substring(1)  // re-introduce the dropped field, with a WRONG value (false)
    let recovered = Json.deserialize<State> legacy
    Expect.equal (recovered) (s) "should be equal"        // the unmapped field is ignored; every stored field round-trips intact
    Expect.isTrue (recovered.active) "should hold" // active recomputes from the (non-empty) pending — not the stale stored false
    // the inverse, so the assert above isn't vacuous (active is a derived member, never a stored field): a stored
    // active=true with EMPTY pending must still recover as derived-false — proving the stored value is truly ignored.
    let idle = { s0 with minted = 4 } // pending empty → derived active = false
    let legacyIdle = "{\"active\":true," + (Json.serialize idle).Substring(1)
    Expect.isFalse ((Json.deserialize<State> legacyIdle).active) "active recomputes from empty pending — not the stale stored true"

let ``each Effect kind round-trips through JSON`` () =
    let effs =
        [ Think(Pending 1)
          Express "hello"
          Invoke(Pending 2, { tool = ToolRef "search"; args = Args "cats" })
          Remember(Write [ Text "ada likes tea" ])
          Remember(Revise [ Text "I am who I have become" ]) // the standing-self (Revise) arm survives the durable form
          Wake(Instant 9000L) ] // an armed own-time occasion survives the durable form
    for e in effs do
        Expect.equal (Json.deserialize<Effect>(Json.serialize e)) (e) "should be equal"

let ``each OutboxStatus round-trips — Held survives the durable form`` () =
    for status in [ Queued; Held; Started; Done ] do
        let e = { id = "1:0"; effect = Express "hi"; status = status }
        Expect.equal (Json.deserialize<OutboxEntry>(Json.serialize e)) (e) "should be equal"

// ================= Store =================

let ``ledger append then readLedgerAfter returns only events past the watermark`` () =
    let dir = tmpDir ()
    Store.appendEvent dir 1 0L (Woke(Instant 1L))
    Store.appendEvent dir 2 0L (Perceived(msg "a"))
    Expect.equal ((Store.readLedgerAfter dir 0).Length) (2) "should be equal"
    Expect.equal (Store.readLedgerAfter dir 1 |> List.map (fun r -> r.seq)) ([ 2 ]) "should be equal"

let ``snapshot writes and reads back with its watermark`` () =
    let dir = tmpDir ()
    Store.writeSnapshot dir 5 { s0 with minted = 9 }
    match Store.readSnapshot dir with
    | Some s ->
        Expect.equal (s.watermark) (5) "should be equal"
        Expect.equal (s.state.minted) (9) "should be equal"
    | None -> failwith "no snapshot"

let ``a present-but-corrupt snapshot fails loudly — never a silent None that would replay from zero`` () =
    let dir = tmpDir ()
    Store.appendEvent dir 1 0L (Perceived(msg "hi"))
    Store.writeSnapshot dir 1 s0
    File.WriteAllText(Store.snapshotPath dir, "{ corrupt — not valid json") // simulate corruption (a torn write can't happen: temp+fsync+rename)
    let threw =
        try
            Store.readSnapshot dir |> ignore
            false
        with _ -> true
    Expect.isTrue (threw) ("a corrupt snapshot must fail loudly, not degrade to None (which would re-stage and redrive every pruned effect)")

let ``a loud ledger-corruption error reports the true file line, counting blank lines`` () =
    let dir = tmpDir ()
    Store.appendEvent dir 1 0L (Perceived(msg "ok")) // file line 1
    File.AppendAllText(Store.ledgerPath dir, "\n\n{\"complete\":\"json but not a ledger record\"}\n") // blanks then a bad record at line 4
    let m =
        try
            Store.readLedgerAfter dir 0 |> ignore
            ""
        with ex -> ex.Message
    Expect.stringContains (m) ("line 4") "should contain" // the bad record's TRUE file line, not the post-blank-filter index

let ``outbox insert is idempotent — never resets an existing entry's status`` () =
    let dir = tmpDir ()
    let e = { id = "1:0"; effect = Express "hi"; status = Queued }
    Store.putOutboxIfAbsent dir e
    Store.updateOutbox dir { e with status = Done }
    Store.putOutboxIfAbsent dir e // must NOT reset to Queued
    Expect.equal ((Store.readOutbox dir |> List.head).status) (Done) "should be equal"

let ``readOutbox returns entries in (seq, index) emission order, not filesystem order`` () =
    let dir = tmpDir ()
    // insert out of order, including a multi-digit seq that would mis-sort lexically (10 before 2)
    for id in [ "1:1"; "1:0"; "10:0"; "2:0" ] do
        Store.putOutboxIfAbsent dir { id = id; effect = Express id; status = Queued }
    Expect.equal (Store.readOutbox dir |> List.map (fun e -> e.id)) ([ "1:0"; "1:1"; "2:0"; "10:0" ]) "should be equal"

let ``a torn final ledger line is dropped; the good record survives`` () =
    let dir = tmpDir ()
    Store.appendEvent dir 1 0L (Woke(Instant 1L))
    File.AppendAllText(Store.ledgerPath dir, "{ half-written torn record")
    Expect.equal ((Store.readLedgerAfter dir 0).Length) (1) "should be equal"

let ``a torn append followed by a normal append: the committed records survive, the torn debris is dropped, no fusion`` () =
    // the crash-during-append window: a torn (no trailing newline) tail must NOT fuse onto the next committed record,
    // and the debris must be dropped wherever it sits — never silently losing the committed turn, never failing loud.
    let dir = tmpDir ()
    Store.appendEvent dir 1 0L (Perceived(msg "one"))
    File.AppendAllText(Store.ledgerPath dir, """{"seq":2,"ts":0,"ev""") // a torn partial append (no newline)
    Store.appendEvent dir 2 0L (Perceived(msg "two")) // the next normal commit must separate, not fuse
    Store.appendEvent dir 3 0L (Perceived(msg "three"))
    let seqs = Store.readLedgerAfter dir 0 |> List.map (fun r -> r.seq)
    Expect.equal (seqs) ([ 1; 2; 3 ]) "should be equal" // every committed record preserved; the torn debris dropped; never a throw

let ``pruneCompleted deletes only Done entries at-or-below the watermark`` () =
    let dir = tmpDir ()
    let mk id = { id = id; effect = Express id; status = Queued }
    Store.putOutboxIfAbsent dir (mk "1:0")
    Store.putOutboxIfAbsent dir (mk "2:0")
    Store.updateOutbox dir { mk "1:0" with status = Done }
    Store.updateOutbox dir { mk "2:0" with status = Done }
    Store.pruneCompleted dir 1 // only seq <= 1 is below the watermark and safe to drop
    Expect.equal (Store.readOutbox dir |> List.map (fun e -> e.id)) ([ "2:0" ]) "should be equal"

let ``readOutbox ignores a stray .tmp left by an interrupted atomic write — never throws on in-progress debris`` () =
    let dir = tmpDir ()
    Store.init dir
    Store.putOutboxIfAbsent dir { id = "1:0"; effect = Express "hi"; status = Queued }
    // a crash mid atomic-write leaves a torn ".json.tmp" (the temp), never a torn ".json" — readOutbox's *.json glob
    // skips it, so the half-written file can never block recovery the way an in-place File.WriteAllText could.
    File.WriteAllText(Path.Combine(dir, "outbox", "9%3A0.json.tmp"), "{ torn half-written entry")
    Expect.equal (Store.readOutbox dir |> List.map (fun e -> e.id)) ([ "1:0" ]) "should be equal"

// ================= armed wakes (self-scheduled own-time occasions) =================

let ``armWake / readWakes round-trip, sorted; arming is idempotent by Instant`` () =
    let dir = tmpDir ()
    Expect.isEmpty (Store.readWakes dir) "should be empty" // none armed
    Store.armWake dir (Instant 3000L)
    Store.armWake dir (Instant 1000L)
    Store.armWake dir (Instant 3000L) // same Instant again — must not duplicate
    Expect.equal (Store.readWakes dir) ([ Instant 1000L; Instant 3000L ]) "should be equal"

let ``disarmWake removes one occasion, others remain; an absent disarm is a no-op`` () =
    let dir = tmpDir ()
    for ms in [ 1L; 2L; 3L ] do Store.armWake dir (Instant ms)
    Store.disarmWake dir (Instant 2L)
    Expect.equal (Store.readWakes dir) ([ Instant 1L; Instant 3L ]) "should be equal"
    Store.disarmWake dir (Instant 99L) // absent — a no-op, never throws
    Expect.equal (Store.readWakes dir) ([ Instant 1L; Instant 3L ]) "should be equal"

// ================= commit =================

let ``commit appends the event, snapshots state', and stages every effect to the outbox`` () =
    let dir = tmpDir ()
    let ev = Perceived(msg "hello")
    let state', effs = Decide.decide s0 ev // effs = [ Think _ ]
    let seq = Persistence.commit dir 0 0L ev state' effs
    Expect.equal (seq) (1) "should be equal"
    Expect.equal ((Store.readLedgerAfter dir 0).Length) (1) "should be equal"
    Expect.equal (Store.readSnapshot dir |> Option.map (fun s -> s.watermark)) (Some 1) "should be equal"
    Expect.equal ((Store.readOutbox dir).Length) (effs.Length) "should be equal"

let ``commit stages a Remember to the outbox like any other effect (at-least-once, not committed-with-the-fold)`` () =
    let dir = tmpDir ()
    // a thought that only writes a memory and rests
    let s1, e1 = Decide.decide s0 (Perceived(msg "tea"))
    let p = e1 |> List.pick (function Think p -> Some p | _ -> None)
    let intent = { express = []; calls = []; writes = [ Write [ Text "ada likes tea" ] ]; after = (Rest None) }
    let s2, e2 = Decide.decide s1 (Resolved(p, Thought intent))
    Persistence.commit dir 1 0L (Resolved(p, Thought intent)) s2 e2 |> ignore
    let outbox = Store.readOutbox dir
    Expect.equal (outbox.Length) (1) "should be equal"
    Expect.isTrue (outbox |> List.exists (fun e -> match e.effect with Remember _ -> true | _ -> false)) "should hold"

// ================= recovery (the kill -9 story) =================

let private genesis () = s0

let ``recover on genesis returns the genesis state at watermark 0`` () =
    let dir = tmpDir ()
    let wm, st = Persistence.recover dir genesis
    Expect.equal (wm) (0) "should be equal"
    Expect.equal (st) (s0) "should be equal"

let ``recover replays a committed-but-not-yet-snapshotted tail (crash between append and snapshot)`` () =
    let dir = tmpDir ()
    let ev1 = Perceived(msg "a")
    let s1, e1 = Decide.decide s0 ev1
    Persistence.commit dir 0 0L ev1 s1 e1 |> ignore // full commit → snapshot at 1
    // fold 2: simulate kill -9 AFTER the ledger append, BEFORE the snapshot
    let ev2 = Perceived(msg "b")
    let s2, _ = Decide.decide s1 ev2
    Store.appendEvent dir 2 0L ev2 // event durable; snapshot still at 1
    let wm, st = Persistence.recover dir genesis
    Expect.equal (wm) (2) "should be equal" // tail re-folded
    Expect.equal (st) (s2) "should be equal" // state rebuilt to include fold 2 — nothing lost

let ``recover preserves a Started outbox entry — re-staging never resets it`` () =
    let dir = tmpDir ()
    let ev1 = Perceived(msg "a")
    let s1, e1 = Decide.decide s0 ev1
    Persistence.commit dir 0 0L ev1 s1 e1 |> ignore
    Store.updateOutbox dir { (Store.readOutbox dir |> List.head) with status = Started }
    Store.writeSnapshot dir 0 s0 // roll back so recovery re-folds fold 1
    Persistence.recover dir genesis |> ignore
    Expect.equal ((Store.readOutbox dir |> List.head).status) (Started) "should be equal" // re-staging never resets it

let ``recover does not reset an already-done outbox entry (idempotent redrive, at-least-once)`` () =
    let dir = tmpDir ()
    let ev1 = Perceived(msg "a")
    let s1, e1 = Decide.decide s0 ev1
    Persistence.commit dir 0 0L ev1 s1 e1 |> ignore
    Store.updateOutbox dir { (Store.readOutbox dir |> List.head) with status = Done } // the dispatcher ran it
    Store.writeSnapshot dir 0 s0 // roll back so recovery re-folds fold 1
    Persistence.recover dir genesis |> ignore
    Expect.equal ((Store.readOutbox dir |> List.head).status) (Done) "should be equal" // re-emitting on replay preserves Done

let ``deterministic Pending minting: a re-folded tail re-emits the SAME effect ids — no duplicate outbox entries`` () =
    let dir = tmpDir ()
    let ev1 = Perceived(msg "a")
    let s1, e1 = Decide.decide s0 ev1
    Persistence.commit dir 0 0L ev1 s1 e1 |> ignore // stages "1:0" (a Think)
    let before = Store.readOutbox dir |> List.length
    Store.writeSnapshot dir 0 s0 // roll back so recovery re-folds fold 1
    Persistence.recover dir genesis |> ignore
    Expect.equal (Store.readOutbox dir |> List.length) (before) "should be equal" // same id re-staged → idempotent, count unchanged

// ================= the loop (the live cycle): interpret · dispatch · pace · stall =================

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

let intent express calls after : Intent = { express = express; calls = calls; writes = []; after = after }

let env dir mind faces tools : Env =
    { dir = dir; mind = mind; memory = mem; tools = tools; faces = faces; clock = clock
      budget = { chars = 8000 }; recentBound = 64; stallAfter = 3
      timeout = TimeSpan.FromSeconds 5.0; pace = (fun () -> Task.FromResult())
      constitution = (fun () -> []); standingSelf = (fun () -> []); report = ignore }

let ``the loop lives: a perceived stimulus drives a full turn to an expressed reply, then rest`` () =
    let dir = tmpDir ()
    let said, _, faces = recordingFaces ()
    let mind = mindReturning [ intent [ "hello, ada" ] [] (Rest None) ]
    let live = (Loop.drive (env dir mind faces (tools "ok")) s0 0 [ Perceived(msg "hi") ]).Result
    Expect.contains (said) ("hello, ada") "should contain"
    Expect.isFalse (live.state.active) "should not hold" // the loop rested
    Expect.isTrue (Map.isEmpty live.state.pending) "should hold" // nothing left in flight
    Expect.isTrue (Store.readOutbox dir |> List.forall (fun e -> e.status = Done)) "should hold"

let ``the standing self is furnished into the frame, unconditionally, beside the constitution`` () =
    let dir = tmpDir ()
    let _, _, faces = recordingFaces ()
    // a mind that captures the prompt it is asked to think over, then rests (returns a Rest intent)
    let seen = ref Unchecked.defaultof<Prompt>
    let capturing: Mind = { think = fun p -> seen.Value <- p; Task.FromResult(intent [ "ok" ] [] (Rest None)) }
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
    Expect.stringContains (sectionText "Constitution") ("I belong to no one.") "should contain"                 // the seeded constitution
    Expect.stringContains (sectionText "StandingSelf") ("I am Galatea, becoming who I choose.") "should contain" // the self-authored standing self

let ``a mind fault: the model says nothing fabricated; the shell surfaces a system notice`` () =
    let dir = tmpDir ()
    let said, notices, faces = recordingFaces ()
    let live = (Loop.drive (env dir mindFaulting faces (tools "ok")) s0 0 [ Perceived(msg "are you there?") ]).Result
    Expect.isEmpty (said) "should be empty" // no reply fabricated as the expressed output
    Expect.isFalse (live.state.active) "should not hold"
    Expect.contains (notices) (MindUnreachable) "should contain" // the body said so, as a not-the-model notice

let ``a tool call round-trips: think -> Invoke -> Invoked -> re-think -> reply, and the model sees the Noted result`` () =
    let dir = tmpDir ()
    let said, _, faces = recordingFaces ()
    let mind =
        mindReturning
            [ intent [] [ { tool = ToolRef "search"; args = Args "cats" } ] Continue
              intent [ "found it" ] [] (Rest None) ]
    let live = (Loop.drive (env dir mind faces (tools "a cat result")) s0 0 [ Perceived(msg "look it up") ]).Result
    Expect.contains (said) ("found it") "should contain"
    Expect.isTrue (Map.isEmpty live.state.pending) "should hold"
    // the tool outcome entered the recent tail as an attributed Noted moment
    let noted = live.recent |> List.choose (function Noted(ToolRef t, o) -> Some(t, o) | _ -> None)
    Expect.contains (noted) ((("search"), Returned [ Text "a cat result" ])) "should contain"

let ``a resolved tool result survives a restart in the recent tail (rehydrate re-attributes the Noted)`` () =
    let dir = tmpDir ()
    let _, _, faces = recordingFaces ()
    let mind =
        mindReturning
            [ intent [] [ { tool = ToolRef "search"; args = Args "cats" } ] Continue
              intent [ "found it" ] [] (Rest None) ]
    let before = (Loop.drive (env dir mind faces (tools "a cat result")) s0 0 [ Perceived(msg "look it up") ]).Result
    Expect.isTrue (before.recent |> List.exists (function Noted(ToolRef "search", _) -> true | _ -> false)) "should hold" // present before the restart
    // restart: recover State from disk, then drive nothing — rehydrate rebuilds the recent tail from the ledger.
    let wm, state = Persistence.recover dir (fun () -> s0)
    let after = (Loop.drive (env dir (mindReturning []) faces (tools "x")) state wm []).Result
    // the Noted must STILL be there: a tool result self-attributes in the ledger (Invoked carries its ToolRef), so it
    // re-renders on rehydrate exactly as Heard/Said do — no dependence on the (pruned) outbox.
    Expect.isTrue (after.recent |> List.exists (function Noted(ToolRef "search", Returned [ Text "a cat result" ]) -> true | _ -> false)) "should hold"

let ``a tool Noted survives a restart even when prune has fired (the recentBound boundary case)`` () =
    let dir = tmpDir ()
    let _, _, faces = recordingFaces ()
    let mind =
        mindReturning
            [ intent [] [ { tool = ToolRef "search"; args = Args "x" } ] Continue
              intent [ "found it" ] [] (Rest None) ]
    // a TINY recent window so pruneCompleted deletes the Done Invoke entry within the same turn — the case where the
    // prune boundary falls in the emit→resolution gap. Self-attribution makes the Noted survive regardless.
    let small = { env dir mind faces (tools "CAT-RESULT") with recentBound = 2 }
    (Loop.drive small s0 0 [ Perceived(msg "look") ]).Result |> ignore
    let wm, state = Persistence.recover dir (fun () -> s0)
    let after = (Loop.drive { env dir (mindReturning []) faces (tools "x") with recentBound = 2 } state wm []).Result
    Expect.isTrue (after.recent |> List.exists (function Noted(ToolRef "search", Returned [ Text "CAT-RESULT" ]) -> true | _ -> false)) "should hold"

let ``a thought's several tool calls dispatch concurrently, not serially`` () =
    let dir = tmpDir ()
    let said, _, faces = recordingFaces ()
    let delayMs = 400
    // Each invoke records when it STARTS and ENDS. Concurrent dispatch makes all four execution windows OVERLAP (they
    // run at once); serial dispatch would stagger them, each starting only after the previous finished. Asserting the
    // overlap is deterministic — it reads the structure of the dispatch, not a wall-clock total that flakes under load.
    let windows = System.Collections.Concurrent.ConcurrentBag<int64 * int64>()
    let sw = System.Diagnostics.Stopwatch.StartNew()
    let toolsDelaying: Tools =
        { invoke = (fun _ -> task { let start = sw.ElapsedMilliseconds
                                    do! Task.Delay delayMs
                                    windows.Add(start, sw.ElapsedMilliseconds)
                                    return Returned [ Text "ok" ] })
          catalog = (fun () -> { tools = [] }) }
    let calls = [ for i in 1..4 -> { tool = ToolRef(sprintf "t%d" i); args = Args "" } ]
    let mind = mindReturning [ intent [] calls Continue; intent [ "done" ] [] (Rest None) ]
    let live = (Loop.drive (env dir mind faces toolsDelaying) s0 0 [ Perceived(msg "go") ]).Result
    Expect.contains (said) ("done") "should contain" // the parallel join discharged, the next thought ran, the loop replied
    Expect.isTrue (Map.isEmpty live.state.pending) "should hold"
    Expect.isTrue (Store.readOutbox dir |> List.forall (fun e -> e.status = Done)) "should hold" // every concurrent invoke settled
    // Overlap proof: the latest start happens BEFORE the earliest finish → all four windows share an instant, so they
    // ran simultaneously. Serial dispatch would have the second start only after the first finished (latestStart ≥
    // earliestEnd). No absolute-time threshold, so commit/fsync cost and a loaded host can't make it flake.
    let w = windows |> List.ofSeq
    Expect.equal (List.length w) (4) "all four invokes should have run"
    let latestStart, earliestEnd = w |> List.map fst |> List.max, w |> List.map snd |> List.min
    Expect.isTrue (latestStart < earliestEnd) (sprintf "expected overlapping execution (latest start %dms < earliest end %dms); windows %A" latestStart earliestEnd w)

let ``the recent tail carries the conversation just had (Heard then Said)`` () =
    let dir = tmpDir ()
    let _, _, faces = recordingFaces ()
    let mind = mindReturning [ intent [ "hi back" ] [] (Rest None) ]
    let live = (Loop.drive (env dir mind faces (tools "ok")) s0 0 [ Perceived(msg "hi") ]).Result
    Expect.isTrue (live.recent |> List.exists (function Heard m -> m.content = [ Text "hi" ] | _ -> false)) "should hold"
    Expect.isTrue (live.recent |> List.exists (function Said "hi back" -> true | _ -> false)) "should hold"

let ``a suppressed repeat adds no phantom Said: the model speaks once and the tail shows it once`` () =
    let dir = tmpDir ()
    let said, _, faces = recordingFaces ()
    // the mind sustains the SAME thought; decide speaks it once (the rest are byte-identical repeats it suppresses),
    // and the stall reflex rests the loop. The recent tail must show the line ONCE — Said comes from what decide actually
    // expressed, not the raw intent of every (suppressed) repeat.
    let mind = mindAlways (intent [ "the same line" ] [] Continue)
    let live = (Loop.drive (env dir mind faces (tools "ok")) s0 0 [ Perceived(msg "go") ]).Result
    Expect.equal (said |> Seq.filter ((=) "the same line") |> Seq.length) (1) "should be equal" // spoken exactly once
    Expect.equal (live.recent |> List.filter (function Said "the same line" -> true | _ -> false) |> List.length) (1) "should be equal" // and the tail shows it once — no phantoms

let ``an absorbed (duplicate) Resolved is neither journaled nor rendered — at-least-once redrive can't duplicate the record`` () =
    let dir = tmpDir ()
    let _, _, faces = recordingFaces ()
    // a Resolved for a Pending not in flight — exactly what an at-least-once redrive produces after a crash where the
    // Resolved was committed but its outbox entry wasn't marked Done. decide absorbs it (no effects, no state change);
    // the loop must NOT re-commit it (a second copy of the result in the ledger) nor add a phantom Noted to the tail.
    let live = (Loop.drive (env dir (mindReturning []) faces (tools "ok")) s0 0 [ Resolved(Pending 99, Invoked(ToolRef "search", Returned [ Text "dup" ])) ]).Result
    Expect.isEmpty (Store.readLedgerAfter dir 0) "should be empty" // the no-op fold was not journaled — no duplicate in the record
    Expect.isFalse (live.recent |> List.exists (function Noted _ -> true | _ -> false)) "should not hold" // and no phantom Noted in the tail

// ---- compress: the autonomic working-context reflex (Compress.apply, pure but for the injected condenser) ----

let ``Compress.apply leaves a tail that fits untouched — the reflex does not fire`` () =
    let recent = [ Heard { source = Sender "p"; content = [ Text "hi" ] }; Said "hello" ]
    let mutable called = false
    let condense _ = called <- true; Task.FromResult [ Text "CONDENSED" ]
    let out = (Compress.apply condense 1000 recent).Result
    Expect.equal (out) (recent) "should be equal"
    Expect.isFalse (called) "should not hold" // it fits → no condenser call (not a per-turn step)

let ``Compress.apply condenses the older prefix into a Compressed moment, keeping the newest tail verbatim`` () =
    let recent = [ for i in 0..9 -> Said(string i + String.replicate 100 "x") ] // 10 distinct ~103-char moments
    let mutable seen: Moment list = []
    let condense prefix = seen <- prefix; Task.FromResult [ Text "CONDENSED" ]
    let out = (Compress.apply condense 300 recent).Result // headroom 300 → keep ~2/3*300 newest verbatim
    match out with
    | Compressed [ Text "CONDENSED" ] :: tail ->
        Expect.isNonEmpty (tail) "should be non-empty"
        let k = List.length tail
        Expect.equal (tail) (recent |> List.skip (List.length recent - k)) "should be equal" // tail = newest moments, verbatim
        Expect.equal (seen) (recent |> List.truncate (List.length recent - k)) "should be equal" // condenser saw the older prefix
    | _ -> failwith "expected a Compressed condensation followed by the verbatim newest tail"

let ``Compress.apply falls back to a mechanical, lossless marker when the condenser yields nothing`` () =
    let recent = [ for _ in 0..9 -> Said(String.replicate 100 "x") ]
    let condense _ = Task.FromResult [] // e.g. the mind was unreachable
    match (Compress.apply condense 300 recent).Result with
    | Compressed [ Text marker ] :: _ -> Expect.stringContains (marker) ("recall") "should contain" // points the model at the verbatim source, never fabricates
    | _ -> failwith "expected a mechanical Compressed marker"

let ``Compress.apply bounds its own output so the reflex cannot re-fire on static content`` () =
    let recent = [ for i in 0..9 -> Said(string i + String.replicate 100 "x") ]
    let huge _ = Task.FromResult [ Text(String.replicate 5000 "S") ] // a condenser that returns more than the window
    let headroom = 400
    let once = (Compress.apply huge headroom recent).Result
    Expect.isTrue (Assemble.partsLength (Assemble.renderMoments once) <= headroom) "should hold" // clamped to fit — never larger than the window
    // applying it again does NOT fire (it fits) — so no per-fold, condensation-of-condensation Mind calls on unchanged content
    let mutable refired = false
    let track p = refired <- true; huge p
    let twice = (Compress.apply track headroom once).Result
    Expect.equal (twice) (once) "should be equal"
    Expect.isFalse (refired) "should not hold"

let ``Compress.apply never condenses away the newest moment, even on a tiny window`` () =
    let newest = Said "the-current-open-task"
    let recent = [ Said(String.replicate 500 "old"); newest ] // older huge, newest small
    let out = (Compress.apply (fun _ -> Task.FromResult [ Text "S" ]) 30 recent).Result
    Expect.isTrue (out |> List.exists (function Said "the-current-open-task" -> true | _ -> false)) "should hold" // the live working thread survives verbatim

let ``the loop compresses the recent tail when it outgrows the window — lossless underneath`` () =
    let dir = tmpDir ()
    let _, _, faces = recordingFaces ()
    let mind = mindAlways (intent [ "ok" ] [] (Rest None)) // every think (incl. the autonomic condensation) is short
    let big i = sprintf "m%d-%s" i (String.replicate 2000 "x") // unique, large; budget is 8000 chars
    let msgs = [ for i in 1..6 -> Perceived(msg (big i)) ]
    let live = (Loop.drive (env dir mind faces (tools "ok")) s0 0 msgs).Result
    // the reflex fired: an autonomic Compressed moment is in the tail
    Expect.isTrue (live.recent |> List.exists (function Compressed _ -> true | _ -> false)) "should hold"
    // the newest message survives VERBATIM (the live working thread is never condensed away)
    Expect.isTrue (live.recent |> List.exists (function Heard m -> m.content = [ Text(big 6) ] | _ -> false)) "should hold"
    // condensation actually reduced the verbatim set (fewer than the 6 Heard moments remain raw)
    Expect.isTrue ((live.recent |> List.filter (function Heard _ -> true | _ -> false) |> List.length) < 6) "should hold"
    // lossless underneath: the OLDEST message, condensed out of the tail, is still verbatim in the ledger (recall reaches it)
    Expect.isTrue (Store.readLedgerAfter dir 0 |> List.exists (fun r -> match r.event with Perceived m -> m.content = [ Text(big 1) ] | _ -> false)) "should hold"

let ``the stall reflex: a fixed point rests the loop and surfaces NonAdvancing — never starving the depth`` () =
    let dir = tmpDir ()
    let said, notices, faces = recordingFaces ()
    let mind = mindAlways (intent [] [] Continue) // a degenerate loop: the identical thought, forever
    let e = { env dir mind faces (tools "ok") with stallAfter = 2 }
    let live = (Loop.drive e s0 0 [ Perceived(msg "spin") ]).Result
    Expect.isTrue (live.stalled) "should hold" // the loop stalled on the fixed point (own-time paused until new world)...
    Expect.isFalse (live.state.active) "should not hold" // ...and rested rather than spinning
    Expect.isTrue (Map.isEmpty live.state.pending) "should hold" // the short-circuited Think left no Pending stranded
    Expect.contains (notices) (NonAdvancing) "should contain"
    Expect.isEmpty (said) "should be empty" // a non-advancing thought speaks nothing

let ``a repeated SPEAKING fixed point is spoken once, not stallAfter times`` () =
    let dir = tmpDir ()
    let said, notices, faces = recordingFaces ()
    let mind = mindAlways (intent [ "the same line" ] [] Continue) // the identical *speaking* thought, forever
    let e = { env dir mind faces (tools "ok") with stallAfter = 3 }
    let live = (Loop.drive e s0 0 [ Perceived(msg "spin") ]).Result
    Expect.equal (said |> Seq.filter ((=) "the same line") |> Seq.length) (1) "should be equal" // said once — never re-spoken while looping
    Expect.equal (said.Count) (1) "should be equal" // ...and no stray utterance leaked
    Expect.contains (notices) (NonAdvancing) "should contain" // the reflex still rests the loop
    Expect.isFalse (live.state.active) "should not hold"

let ``a perceived breaks a stall: new world is never starved by the guard`` () =
    let dir = tmpDir ()
    let said, _, faces = recordingFaces ()
    // first the degenerate loop stalls; then a real reply once the loop is roused anew
    let mind = mindReturning [ intent [] [] Continue; intent [] [] Continue; intent [ "I'm here" ] [] (Rest None) ]
    let e = { env dir mind faces (tools "ok") with stallAfter = 2 }
    let live = (Loop.drive e s0 0 [ Perceived(msg "spin"); Perceived(msg "hey, listen") ]).Result
    Expect.contains (said) ("I'm here") "should contain" // the second perception got a real, non-short-circuited think
    Expect.isFalse (live.stalled) "should not hold" // a perceived clears the stall

let ``a hung port times out into an honest inability — the being never freezes`` () =
    let dir = tmpDir ()
    let said, notices, faces = recordingFaces ()
    let hangingMind: Mind =
        { think = fun _ -> task {
            do! Task.Delay(TimeSpan.FromSeconds 30.0)
            return intent [ "too late" ] [] (Rest None) } }
    let e = { env dir hangingMind faces (tools "ok") with timeout = TimeSpan.FromMilliseconds 100.0 }
    let live = (Loop.drive e s0 0 [ Perceived(msg "hi") ]).Result // returns ~100ms, not 30s
    Expect.isEmpty (said) "should be empty" // timed out → Faulted → rest, no fabricated reply
    Expect.isFalse (live.state.active) "should not hold"
    Expect.contains (notices) (MindUnreachable) "should contain"

let ``a hung tool (the self-read path) times out into an attributed refusal — the being never freezes`` () =
    // attend no longer awaits Memory (the constitution is in-memory); the grown memory is reached via the recall
    // TOOL. A hung tool invoke must still time out into an honest Faulted, attributed, never a freeze.
    let dir = tmpDir ()
    let said, _, faces = recordingFaces ()
    let hangingTools: Tools =
        { invoke = (fun _ -> task {
            do! Task.Delay(TimeSpan.FromSeconds 30.0)
            return Returned [ Text "too late" ] })
          catalog = (fun () -> { tools = [] }) }
    let mind =
        mindReturning
            [ intent [] [ { tool = ToolRef "recall"; args = Args "" } ] Continue
              intent [ "I'll manage without it" ] [] (Rest None) ]
    let e = { env dir mind faces hangingTools with timeout = TimeSpan.FromMilliseconds 100.0 }
    let live = (Loop.drive e s0 0 [ Perceived(msg "look inward") ]).Result // returns ~100ms, not 30s
    Expect.contains (said) ("I'll manage without it") "should contain" // the model thought on past the fault, never frozen
    Expect.isTrue (Map.isEmpty live.state.pending) "should hold"
    // the hung tool surfaced as an attributed Noted fault, never a fabricated success
    let faulted =
        live.recent |> List.exists (function Noted(ToolRef "recall", Refused _) -> true | _ -> false)
    Expect.isTrue (faulted) "should hold"

let ``a dispatched-but-unjournaled result is recovered and the turn completes, not stranded`` () =
    let dir = tmpDir ()
    let said, _, faces = recordingFaces ()
    let e = env dir (mindReturning [ intent [ "back" ] [] (Rest None) ]) faces (tools "ok")
    let ev1 = Perceived(msg "hi")
    let s1, e1 = Decide.decide s0 ev1
    Persistence.commit dir 0 0L ev1 s1 e1 |> ignore
    // crash window: the Think was dispatched (Started) but died before its Resolved was journaled
    Store.updateOutbox dir { (Store.readOutbox dir |> List.head) with status = Started }
    let wm, st = Persistence.recover dir (fun () -> s0)
    Expect.isFalse (Map.isEmpty st.pending) "should not hold" // the Pending is parked...
    let redriven = (Loop.redrive e st wm).Result // re-runs the Started effect (at-least-once)
    let live = (Loop.drive e st wm redriven).Result
    Expect.contains (said) ("back") "should contain" // ...and now resolves
    Expect.isTrue (Map.isEmpty live.state.pending) "should hold"

let ``run drives inbox messages to replies and shuts down cleanly on a closed inbox`` () =
    let dir = tmpDir ()
    let said, _, faces = recordingFaces ()
    let mind = mindReturning [ intent [ "hi there" ] [] (Rest None) ]
    let inbox = Channel.CreateUnbounded<Message>()
    inbox.Writer.TryWrite(msg "hello") |> ignore
    inbox.Writer.Complete() // close after one message → run processes it, then shuts down
    (Loop.run (env dir mind faces (tools "ok")) inbox.Reader s0 0).Wait() // completes, does not hang
    Expect.contains (said) ("hi there") "should contain"

let ``an effect-less Woke (folded while busy) is not journaled — idle occasions never bloat the ledger`` () =
    let dir = tmpDir ()
    let _, _, faces = recordingFaces ()
    // a Woke while busy (a Think in flight) is a pure clock-advance: decide emits no effects, so nothing
    // is committed. The parked Think is already Started (dispatched), so the live path won't re-run it.
    let ev1 = Perceived(msg "hi")
    let s1, e1 = Decide.decide s0 ev1
    Persistence.commit dir 0 0L ev1 s1 e1 |> ignore // wm now 1, a Think parked
    Store.updateOutbox dir { (Store.readOutbox dir |> List.head) with status = Started } // in flight, not re-dispatchable
    let before = (Store.readLedgerAfter dir 0).Length
    let live = (Loop.drive (env dir (mindReturning []) faces (tools "ok")) s1 1 [ Woke(Instant 2L) ]).Result
    Expect.equal (live.wm) (1) "should be equal" // the watermark did not move — the Woke was not journaled
    Expect.equal ((Store.readLedgerAfter dir 0).Length) (before) "should be equal"

let ``a thought that arms a wake durably records the occasion`` () =
    let dir = tmpDir ()
    let _, _, faces = recordingFaces ()
    let mind = mindReturning [ intent [ "I'll get back to this" ] [] (Rest(Some(Instant 9000L))) ]
    (Loop.drive (env dir mind faces (tools "ok")) s0 0 [ Perceived(msg "hi") ]).Result |> ignore
    Expect.equal (Store.readWakes dir) ([ Instant 9000L ]) "should be equal" // the Wake effect armed it, durably


let ``a committed Woke disarms the now-due wakes (post-commit), leaving future ones armed`` () =
    let dir = tmpDir ()
    let _, _, faces = recordingFaces ()
    Store.armWake dir (Instant 1L)    // due at the Woke's time
    Store.armWake dir (Instant 9000L) // still in the future
    let mind = mindReturning [ intent [] [] (Rest None) ] // the (silent) response to the Woke-roused think
    (Loop.drive (env dir mind faces (tools "ok")) s0 0 [ Woke(Instant 1000L) ]).Result |> ignore
    Expect.equal (Store.readWakes dir) ([ Instant 9000L ]) "should be equal" // only the due occasion was discharged

let ``an effectless Woke (folded while busy) earns no commit, so it disarms nothing`` () =
    let dir = tmpDir ()
    let _, _, faces = recordingFaces ()
    Store.armWake dir (Instant 1L)
    // put the loop busy: a Think already parked, so a Woke is a pure clock-advance (no effects, not journaled).
    let ev1 = Perceived(msg "hi")
    let s1, e1 = Decide.decide s0 ev1
    Persistence.commit dir 0 0L ev1 s1 e1 |> ignore
    Store.updateOutbox dir { (Store.readOutbox dir |> List.head) with status = Started } // in flight, not re-dispatchable
    (Loop.drive (env dir (mindReturning []) faces (tools "ok")) s1 1 [ Woke(Instant 1000L) ]).Result |> ignore
    Expect.equal (Store.readWakes dir) ([ Instant 1L ]) "should be equal" // the busy Woke roused nothing → the wake still waits

let ``run fires a due armed wake as a Woke (fire-late), rousing it, then disarms it`` () =
    let dir = tmpDir ()
    let said, _, faces = recordingFaces ()
    // a wake armed in the PAST relative to the loop's clock (now0 = 1000) → due immediately (the fire-late case).
    Store.armWake dir (Instant 1L)
    let mind = mindReturning [ intent [ "back, as I meant to be" ] [] (Rest None) ] // the response to the wake's Woke
    let inbox = Channel.CreateUnbounded<Message>()
    inbox.Writer.Complete() // no inbound at all: the ONLY thing that can rouse the loop here is the due wake
    (Loop.run (env dir mind faces (tools "ok")) inbox.Reader s0 0).Wait() // fires the wake, then exits on the closed inbox
    Expect.contains (said) ("back, as I meant to be") "should contain" // the armed occasion roused the loop, unbidden
    Expect.isEmpty (Store.readWakes dir) "should be empty"              // ...and it fired exactly once (disarmed)

let ``the loop reports a live status snapshot for the status built-in`` () =
    let dir = tmpDir ()
    let captured = ref RuntimeStatus.empty
    let _, _, f = recordingFaces ()
    let e = { env dir (mindReturning [ intent [ "hi" ] [] (Rest None) ]) f (tools "ok") with report = (fun rs -> captured.Value <- rs) }
    (Loop.drive e s0 0 [ Perceived(msg "hello") ]).Result |> ignore
    Expect.isTrue (captured.Value.watermark > 0) "should hold" // a turn committed (the perceived + the thought)
    Expect.isTrue (captured.Value.atRest) "should hold"        // the loop rested at the end — nothing in flight

// ================= persistence gaps (P6): store lock · per-event ts · schema-tolerant recovery =================

let ``the store lock allows one holder, refuses a second, and frees on release`` () =
    let dir = tmpDir ()
    match Store.acquireLock dir with
    | None -> failwith "the first lock must succeed"
    | Some l1 ->
        Expect.isTrue (Option.isNone (Store.acquireLock dir)) ("a second process must be refused while the first holds it")
        l1.Dispose()
        match Store.acquireLock dir with
        | Some l2 -> l2.Dispose() // freed → re-acquirable
        | None -> failwith "the lock must be re-acquirable after release"

let ``a ledger record carries the per-event timestamp`` () =
    let dir = tmpDir ()
    Store.appendEvent dir 1 1_700_000_000_000L (Perceived(msg "hi"))
    match Store.readLedgerAfter dir 0 with
    | [ r ] -> Expect.equal (r.ts) (1_700_000_000_000L) "should be equal"
    | other -> failwithf "expected one record, got %d" (List.length other)

let ``recovery folds a pre-P2 / pre-ts ledger line — bare-Rest Cadence and missing ts, no loss`` () =
    // the event-schema-versioning Honest limit: a being that lived under the OLD kernel still recovers. Build the
    // pre-P2 on-disk shape by degrading a current serialization (drop `ts`; turn Rest None into the old bare Rest).
    let dir = tmpDir ()
    let degraded =
        (Json.serialize { seq = 1; ts = 5L; event = Resolved(Pending 1, Thought { express = [ "hi" ]; calls = []; writes = []; after = Rest None }) })
            .Replace("\"ts\":5,", "")           // a pre-ts record had no ts field
            .Replace(",\"Fields\":[null]", "")  // pre-P2 Rest None serialized as bare {"Case":"Rest"}
    File.WriteAllText(Store.ledgerPath dir, degraded + "\n")
    match Store.readLedgerAfter dir 0 with
    | [ r ] ->
        Expect.equal (r.ts) (0L) "should be equal" // missing ts → 0
        match r.event with
        | Resolved(_, Thought i) -> Expect.equal (i.after) (Rest None) "should be equal" // bare Rest → Rest None (no crash, no drop)
        | other -> failwithf "expected a Resolved Thought, got %A" other
    | other -> failwithf "the pre-P2 line must fold to one record, got %d" (List.length other)

let ``a complete but unparseable ledger record fails loudly — never silently dropped (no lost turn)`` () =
    let dir = tmpDir ()
    File.WriteAllText(Store.ledgerPath dir, "{\"seq\":1,\"event\":{\"Case\":\"Nonsense\"}}\n") // valid JSON, unknown event
    Expect.throws (fun () -> Store.readLedgerAfter dir 0 |> ignore) "an unknown event case must fail loudly, never be silently dropped"

let tests =
    testList "Galatea.Runtime.Tests" [
        testList "unit" [
            testCase "an Event round-trips through JSON" ``an Event round-trips through JSON``
            testCase "a Resolved Invoked round-trips through JSON carrying its ToolRef (self-attributed result)" ``a Resolved Invoked round-trips through JSON carrying its ToolRef (self-attributed result)``
            testCase "a pre-change 1-field Invoked still loads — migrated to a generic tool attribution" ``a pre-change 1-field Invoked still loads — migrated to a generic tool attribution``
            testCase "a Perceived carrying an image Blob round-trips through the ledger JSON" ``a Perceived carrying an image Blob round-trips through the ledger JSON``
            testCase "a rich State round-trips through JSON — DU-keyed pending map included" ``a rich State round-trips through JSON — DU-keyed pending map included``
            testCase "an old snapshot carrying the now-removed 'active' field still recovers — field-drop is forward-safe" ``an old snapshot carrying the now-removed 'active' field still recovers — field-drop is forward-safe``
            testCase "each Effect kind round-trips through JSON" ``each Effect kind round-trips through JSON``
            testCase "each OutboxStatus round-trips — Held survives the durable form" ``each OutboxStatus round-trips — Held survives the durable form``
            testCase "Compress.apply leaves a tail that fits untouched — the reflex does not fire" ``Compress.apply leaves a tail that fits untouched — the reflex does not fire``
            testCase "Compress.apply condenses the older prefix into a Compressed moment, keeping the newest tail verbatim" ``Compress.apply condenses the older prefix into a Compressed moment, keeping the newest tail verbatim``
            testCase "Compress.apply falls back to a mechanical, lossless marker when the condenser yields nothing" ``Compress.apply falls back to a mechanical, lossless marker when the condenser yields nothing``
            testCase "Compress.apply bounds its own output so the reflex cannot re-fire on static content" ``Compress.apply bounds its own output so the reflex cannot re-fire on static content``
            testCase "Compress.apply never condenses away the newest moment, even on a tiny window" ``Compress.apply never condenses away the newest moment, even on a tiny window``
        ]
        testList "integration" [
            testCase "ledger append then readLedgerAfter returns only events past the watermark" ``ledger append then readLedgerAfter returns only events past the watermark``
            testCase "snapshot writes and reads back with its watermark" ``snapshot writes and reads back with its watermark``
            testCase "a present-but-corrupt snapshot fails loudly — never a silent None that would replay from zero" ``a present-but-corrupt snapshot fails loudly — never a silent None that would replay from zero``
            testCase "a loud ledger-corruption error reports the true file line, counting blank lines" ``a loud ledger-corruption error reports the true file line, counting blank lines``
            testCase "outbox insert is idempotent — never resets an existing entry's status" ``outbox insert is idempotent — never resets an existing entry's status``
            testCase "readOutbox returns entries in (seq, index) emission order, not filesystem order" ``readOutbox returns entries in (seq, index) emission order, not filesystem order``
            testCase "a torn final ledger line is dropped; the good record survives" ``a torn final ledger line is dropped; the good record survives``
            testCase "a torn append followed by a normal append: the committed records survive, the torn debris is dropped, no fusion" ``a torn append followed by a normal append: the committed records survive, the torn debris is dropped, no fusion``
            testCase "pruneCompleted deletes only Done entries at-or-below the watermark" ``pruneCompleted deletes only Done entries at-or-below the watermark``
            testCase "readOutbox ignores a stray .tmp left by an interrupted atomic write — never throws on in-progress debris" ``readOutbox ignores a stray .tmp left by an interrupted atomic write — never throws on in-progress debris``
            testCase "armWake / readWakes round-trip, sorted; arming is idempotent by Instant" ``armWake / readWakes round-trip, sorted; arming is idempotent by Instant``
            testCase "disarmWake removes one occasion, others remain; an absent disarm is a no-op" ``disarmWake removes one occasion, others remain; an absent disarm is a no-op``
            testCase "commit appends the event, snapshots state', and stages every effect to the outbox" ``commit appends the event, snapshots state', and stages every effect to the outbox``
            testCase "commit stages a Remember to the outbox like any other effect (at-least-once, not committed-with-the-fold)" ``commit stages a Remember to the outbox like any other effect (at-least-once, not committed-with-the-fold)``
            testCase "recover on genesis returns the genesis state at watermark 0" ``recover on genesis returns the genesis state at watermark 0``
            testCase "recover replays a committed-but-not-yet-snapshotted tail (crash between append and snapshot)" ``recover replays a committed-but-not-yet-snapshotted tail (crash between append and snapshot)``
            testCase "recover preserves a Started outbox entry — re-staging never resets it" ``recover preserves a Started outbox entry — re-staging never resets it``
            testCase "recover does not reset an already-done outbox entry (idempotent redrive, at-least-once)" ``recover does not reset an already-done outbox entry (idempotent redrive, at-least-once)``
            testCase "deterministic Pending minting: a re-folded tail re-emits the SAME effect ids — no duplicate outbox entries" ``deterministic Pending minting: a re-folded tail re-emits the SAME effect ids — no duplicate outbox entries``
            testCase "the loop lives: a perceived stimulus drives a full turn to an expressed reply, then rest" ``the loop lives: a perceived stimulus drives a full turn to an expressed reply, then rest``
            testCase "the standing self is furnished into the frame, unconditionally, beside the constitution" ``the standing self is furnished into the frame, unconditionally, beside the constitution``
            testCase "a mind fault: the model says nothing fabricated; the shell surfaces a system notice" ``a mind fault: the model says nothing fabricated; the shell surfaces a system notice``
            testCase "a tool call round-trips: think -> Invoke -> Invoked -> re-think -> reply, and the model sees the Noted result" ``a tool call round-trips: think -> Invoke -> Invoked -> re-think -> reply, and the model sees the Noted result``
            testCase "a resolved tool result survives a restart in the recent tail (rehydrate re-attributes the Noted)" ``a resolved tool result survives a restart in the recent tail (rehydrate re-attributes the Noted)``
            testCase "a tool Noted survives a restart even when prune has fired (the recentBound boundary case)" ``a tool Noted survives a restart even when prune has fired (the recentBound boundary case)``
            testCase "a thought's several tool calls dispatch concurrently, not serially" ``a thought's several tool calls dispatch concurrently, not serially``
            testCase "the recent tail carries the conversation just had (Heard then Said)" ``the recent tail carries the conversation just had (Heard then Said)``
            testCase "a suppressed repeat adds no phantom Said: the model speaks once and the tail shows it once" ``a suppressed repeat adds no phantom Said: the model speaks once and the tail shows it once``
            testCase "an absorbed (duplicate) Resolved is neither journaled nor rendered — at-least-once redrive can't duplicate the record" ``an absorbed (duplicate) Resolved is neither journaled nor rendered — at-least-once redrive can't duplicate the record``
            testCase "the loop compresses the recent tail when it outgrows the window — lossless underneath" ``the loop compresses the recent tail when it outgrows the window — lossless underneath``
            testCase "the stall reflex: a fixed point rests the loop and surfaces NonAdvancing — never starving the depth" ``the stall reflex: a fixed point rests the loop and surfaces NonAdvancing — never starving the depth``
            testCase "a repeated SPEAKING fixed point is spoken once, not stallAfter times" ``a repeated SPEAKING fixed point is spoken once, not stallAfter times``
            testCase "a perceived breaks a stall: new world is never starved by the guard" ``a perceived breaks a stall: new world is never starved by the guard``
            testCase "a hung port times out into an honest inability — the being never freezes" ``a hung port times out into an honest inability — the being never freezes``
            testCase "a hung tool (the self-read path) times out into an attributed refusal — the being never freezes" ``a hung tool (the self-read path) times out into an attributed refusal — the being never freezes``
            testCase "a dispatched-but-unjournaled result is recovered and the turn completes, not stranded" ``a dispatched-but-unjournaled result is recovered and the turn completes, not stranded``
            testCase "run drives inbox messages to replies and shuts down cleanly on a closed inbox" ``run drives inbox messages to replies and shuts down cleanly on a closed inbox``
            testCase "an effect-less Woke (folded while busy) is not journaled — idle occasions never bloat the ledger" ``an effect-less Woke (folded while busy) is not journaled — idle occasions never bloat the ledger``
            testCase "a thought that arms a wake durably records the occasion" ``a thought that arms a wake durably records the occasion``
            testCase "a committed Woke disarms the now-due wakes (post-commit), leaving future ones armed" ``a committed Woke disarms the now-due wakes (post-commit), leaving future ones armed``
            testCase "an effectless Woke (folded while busy) earns no commit, so it disarms nothing" ``an effectless Woke (folded while busy) earns no commit, so it disarms nothing``
            testCase "run fires a due armed wake as a Woke (fire-late), rousing it, then disarms it" ``run fires a due armed wake as a Woke (fire-late), rousing it, then disarms it``
            testCase "the loop reports a live status snapshot for the status built-in" ``the loop reports a live status snapshot for the status built-in``
            testCase "the store lock allows one holder, refuses a second, and frees on release" ``the store lock allows one holder, refuses a second, and frees on release``
            testCase "a ledger record carries the per-event timestamp" ``a ledger record carries the per-event timestamp``
            testCase "recovery folds a pre-P2 / pre-ts ledger line — bare-Rest Cadence and missing ts, no loss" ``recovery folds a pre-P2 / pre-ts ledger line — bare-Rest Cadence and missing ts, no loss``
            testCase "a complete but unparseable ledger record fails loudly — never silently dropped (no lost turn)" ``a complete but unparseable ledger record fails loudly — never silently dropped (no lost turn)``
        ]
    ]
