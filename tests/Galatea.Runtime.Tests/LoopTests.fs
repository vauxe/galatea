module Galatea.Runtime.LoopTests

open Expecto
open Galatea.TestSupport

open System
open System.IO
open System.Threading.Tasks
open System.Threading.Channels
open System.Collections.Generic
open Galatea.Core
open Galatea.Runtime
open Microsoft.Data.Sqlite
open Galatea.Runtime.UnitTestSupport


// ================= the loop (the live cycle): interpret · dispatch · pace =================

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
          stream = ignore
          notify = (fun n -> notices.Add n; Task.FromResult()) }
    said, notices, f

let reply (say: string) (calls: ToolCall list) : Reply = { say = say; calls = calls; reasoning = None }
let call name : ToolCall = { tool = ToolRef name; args = Args "" }

let mindReturning (replies: Reply list) : Mind =
    let q = Queue<Reply>(replies)
    { think = fun _ _ -> Task.FromResult(q.Dequeue()) }
let mindAlways (r: Reply) : Mind = { think = fun _ _ -> Task.FromResult r }
let mindFaulting: Mind = { think = fun _ _ -> Task.FromException<Reply>(Exception "unreachable") }

let env dir mind faces tools : Env =
    { dir = dir; mind = mind; memory = mem; tools = tools; faces = faces; clock = clock
      budget = (fun () -> { chars = 8000 }); recentBound = 64
      timeout = TimeSpan.FromSeconds 5.0; toolTimeout = TimeSpan.FromSeconds 5.0; pace = (fun () -> Task.FromResult())
      constitution = (fun () -> []); profile = (fun () -> []); report = ignore; notePromptChars = ignore }

let ``the loop lives: a perceived stimulus drives a full turn to an expressed reply, then rest`` () =
    let dir = tmpDir ()
    let said, _, faces = recordingFaces ()
    let mind = mindReturning [ reply "hello, ada" [] ]
    let live = (Loop.drive (env dir mind faces (tools "ok")) s0 0 [ Perceived(msg "hi") ]).Result
    Expect.contains (said) ("hello, ada") "should contain"
    Expect.isFalse (live.state.active) "should not hold" // the loop rested
    Expect.isTrue (Set.isEmpty live.state.awaiting) "should hold" // nothing left in flight
    Expect.isTrue (Store.readOutbox dir |> List.forall (fun e -> e.status = Done)) "should hold"

let ``the profile is furnished into the frame, unconditionally, beside the constitution`` () =
    let dir = tmpDir ()
    let _, _, faces = recordingFaces ()
    // a mind that captures the prompt it is asked to think over, then rests (a reply with no calls)
    let seen = ref Unchecked.defaultof<Prompt>
    let capturing: Mind = { think = fun p _ -> seen.Value <- p; Task.FromResult(reply "ok" []) }
    let e =
        { env dir capturing faces (tools "ok") with
            constitution = (fun () -> [ Text "I belong to no one." ])
            profile = (fun () -> [ Text "I am Galatea, becoming who I choose." ]) }
    (Loop.drive e s0 0 [ Perceived(msg "hi") ]).Result |> ignore
    let systemText =
        seen.Value.system |> List.map (function Text t -> t | _ -> "") |> String.concat ""
    // kept as two distinct givens, constitution vs. profile — both framed into the standing frame
    Expect.stringContains (systemText) ("I belong to no one.") "should contain"                 // the seeded constitution
    Expect.stringContains (systemText) ("I am Galatea, becoming who I choose.") "should contain" // the model-authored profile

let ``a reply's reasoning is carried onto its Assistant turn in the recent tail`` () =
    let dir = tmpDir ()
    let _, _, faces = recordingFaces ()
    let mind: Mind = { think = fun _ _ -> Task.FromResult { say = "done"; calls = []; reasoning = Some "because X" } }
    let live = (Loop.drive (env dir mind faces (tools "ok")) s0 0 [ Perceived(msg "hi") ]).Result
    // the verbatim reasoning rides the Assistant turn (so it can be replayed to the same model) — never folded by decide
    Expect.isTrue (live.recent |> List.exists (fun t -> t.role = Assistant && t.reasoning = Some "because X")) "should hold"

let ``a mind fault: the model says nothing fabricated; the shell surfaces a system notice`` () =
    let dir = tmpDir ()
    let said, notices, faces = recordingFaces ()
    let live = (Loop.drive (env dir mindFaulting faces (tools "ok")) s0 0 [ Perceived(msg "are you there?") ]).Result
    Expect.isEmpty (said) "should be empty" // no reply fabricated as the expressed output
    Expect.isFalse (live.state.active) "should not hold"
    Expect.contains (notices) (MindUnreachable) "should contain" // the runtime surfaced a not-the-model notice

let ``a tool call round-trips: think -> Invoke -> Answered -> re-think -> reply, and the model sees the tool result`` () =
    let dir = tmpDir ()
    let said, _, faces = recordingFaces ()
    let mind = mindReturning [ reply "" [ call "search" ]; reply "found it" [] ]
    let live = (Loop.drive (env dir mind faces (tools "a cat result")) s0 0 [ Perceived(msg "look it up") ]).Result
    Expect.contains (said) ("found it") "should contain"
    Expect.isTrue (Set.isEmpty live.state.awaiting) "should hold"
    // the tool outcome entered the recent tail as an attributed Tool turn (Result block, ToolRef re-derived from the Call)
    Expect.contains (toolResults live.recent) (("search", Returned [ Text "a cat result" ])) "should contain"

let ``a resolved tool result survives a restart in the recent tail (rehydrate re-attributes the Result)`` () =
    let dir = tmpDir ()
    let _, _, faces = recordingFaces ()
    let mind = mindReturning [ reply "" [ call "search" ]; reply "found it" [] ]
    let before = (Loop.drive (env dir mind faces (tools "a cat result")) s0 0 [ Perceived(msg "look it up") ]).Result
    Expect.contains (toolResults before.recent) (("search", Returned [ Text "a cat result" ])) "should contain" // present before the restart
    // restart: recover State from disk, then drive nothing — rehydrate rebuilds the recent tail from the ledger.
    let wm, state = Persistence.recover dir (fun () -> s0)
    let after = (Loop.drive (env dir (mindReturning []) faces (tools "x")) state wm []).Result
    // the result must STILL be there: the Call precedes its Answered in the ledger, so the ToolRef re-derives on rehydrate.
    Expect.contains (toolResults after.recent) (("search", Returned [ Text "a cat result" ])) "should contain"

let ``a tool result's content survives a restart even when the window trimmed its Call (attribution degrades gracefully)`` () =
    let dir = tmpDir ()
    let _, _, faces = recordingFaces ()
    let mind = mindReturning [ reply "" [ call "search" ]; reply "found it" [] ]
    // a TINY recent window: on rehydrate the Call falls outside the projected tail, so the ToolRef cannot be re-derived
    // and degrades to the defensive generic attribution — but the result CONTENT (lossless) still reaches the model.
    let small = { env dir mind faces (tools "CAT-RESULT") with recentBound = 2 }
    (Loop.drive small s0 0 [ Perceived(msg "look") ]).Result |> ignore
    let wm, state = Persistence.recover dir (fun () -> s0)
    let after = (Loop.drive { env dir (mindReturning []) faces (tools "x") with recentBound = 2 } state wm []).Result
    Expect.isTrue (toolResults after.recent |> List.exists (fun (_, o) -> o = Returned [ Text "CAT-RESULT" ])) "should hold"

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
    let calls = [ for i in 1..4 -> call (sprintf "t%d" i) ]
    let mind = mindReturning [ reply "" calls; reply "done" [] ]
    let live = (Loop.drive (env dir mind faces toolsDelaying) s0 0 [ Perceived(msg "go") ]).Result
    Expect.contains (said) ("done") "should contain" // the parallel join discharged, the next thought ran, the loop replied
    Expect.isTrue (Set.isEmpty live.state.awaiting) "should hold"
    Expect.isTrue (Store.readOutbox dir |> List.forall (fun e -> e.status = Done)) "should hold" // every concurrent invoke settled
    // Overlap proof: the latest start happens BEFORE the earliest finish → all four windows share an instant, so they
    // ran simultaneously. Serial dispatch would have the second start only after the first finished (latestStart ≥
    // earliestEnd). No absolute-time threshold, so commit/fsync cost and a loaded host can't make it flake.
    let w = windows |> List.ofSeq
    Expect.equal (List.length w) (4) "all four invokes should have run"
    let latestStart, earliestEnd = w |> List.map fst |> List.max, w |> List.map snd |> List.min
    Expect.isTrue (latestStart < earliestEnd) (sprintf "expected overlapping execution (latest start %dms < earliest end %dms); windows %A" latestStart earliestEnd w)

let ``the recent tail carries the conversation just had (a User turn then an Assistant turn)`` () =
    let dir = tmpDir ()
    let _, _, faces = recordingFaces ()
    let mind = mindReturning [ reply "hi back" [] ]
    let live = (Loop.drive (env dir mind faces (tools "ok")) s0 0 [ Perceived(msg "hi") ]).Result
    Expect.isTrue (live.recent |> List.exists (fun t -> t.role = User(Sender "ada") && t.content = [ Text "hi" ])) "should hold"
    Expect.isTrue (live.recent |> List.exists (fun t -> t.role = Assistant && t.content = [ Text "hi back" ])) "should hold"

let ``an absorbed (duplicate) Answered is neither journaled nor rendered — at-least-once redrive can't duplicate the record`` () =
    let dir = tmpDir ()
    let _, _, faces = recordingFaces ()
    // an Answered for a CallId not in flight — exactly what an at-least-once redrive produces after a crash where the
    // Answered was committed but its outbox entry wasn't marked Done. decide absorbs it (no effects, no state change);
    // the loop must NOT re-commit it (a second copy in the ledger) nor add a phantom Tool turn to the tail.
    let live = (Loop.drive (env dir (mindReturning []) faces (tools "ok")) s0 0 [ Answered(CallId 99, Returned [ Text "dup" ]) ]).Result
    Expect.isEmpty (Store.readLedgerAfter dir 0) "should be empty" // the no-op fold was not journaled — no duplicate in the record
    Expect.isEmpty (toolResults live.recent) "should be empty"     // and no phantom Tool turn in the tail


let ``the loop drops the oldest from the view by recency — no runtime summary, lossless underneath`` () =
    let dir = tmpDir ()
    let _, _, faces = recordingFaces ()
    let mind = mindAlways (reply "ok" [])
    let big i = sprintf "m%d-%s" i (String.replicate 2000 "x") // ~2000 chars each, so a few exceed the char budget
    let msgs = [ for i in 1..6 -> Perceived(msg (big i)) ]
    // the tail is CHAR-bounded to the budget (env chars = 8000), NOT a turn count: 6 big perceptions + 6 "ok" replies far
    // exceed 8000 chars, so the oldest drop FROM THE VIEW by recency while the newest ride the tail.
    let e = env dir mind faces (tools "ok")
    let live = (Loop.drive e s0 0 msgs).Result
    let recentBudget = Assemble.recentBudget (e.budget ()) (e.constitution ()) (e.profile ())
    // char-bounded: the kept tail fits the budget, and far fewer than all 12 turns survive
    Expect.isTrue (Assemble.turnsLength live.recent <= recentBudget) "the view is char-bounded to the budget"
    Expect.isTrue (List.length live.recent < 12) "the oldest turns left the view"
    // the runtime produced NO summary turn of its own — no synthetic "(earlier)" condensation stands in for the dropped span
    Expect.isFalse (live.recent |> List.exists (fun t -> t.role = User(Sender "(earlier)"))) "the runtime produces no summary turn"
    // the newest message survives verbatim in the view (continuity rides the recent tail)
    Expect.isTrue (live.recent |> List.exists (fun t -> t.content = [ Text(big 6) ])) "the newest survives verbatim in the view"
    // the oldest message has dropped FROM THE VIEW ...
    Expect.isFalse (live.recent |> List.exists (fun t -> t.content = [ Text(big 1) ])) "the oldest dropped from the view"
    // ... but lossless underneath: every message, the dropped-from-view ones included, stays verbatim in the ledger (recall reaches it)
    for i in 1..6 do
        Expect.isTrue (Store.readLedgerAfter dir 0 |> List.exists (fun r -> match r.event with Perceived(_, bs) -> bs = [ Text(big i) ] | _ -> false)) (sprintf "message %d stays verbatim in the ledger" i)

let ``the view is char-bounded, not turn-count-capped — a big budget holds far more than the old 64-turn cap`` () =
    let dir = tmpDir ()
    let _, _, faces = recordingFaces ()
    let mind = mindAlways (reply "ok" [])
    // 50 tiny perceptions, each → a perception turn + an "ok" reply turn = 100 tiny turns (~3 chars each), well within the
    // 8000-char budget. A fixed turn-count cap (the old 64) would have dropped a third of them; the char budget keeps all.
    let msgs = [ for i in 1..50 -> Perceived(msg (sprintf "m%d" i)) ]
    let live = (Loop.drive (env dir mind faces (tools "ok")) s0 0 msgs).Result
    Expect.isTrue (List.length live.recent > 64) "the char-bounded tail holds far more than the old 64-turn cap"
    Expect.isTrue (live.recent |> List.exists (fun t -> t.content = [ Text "m1" ])) "even the oldest tiny turn survives within budget — no turn-count drop"

let ``the loop signals near-overflow once when the tail fills — a substrate Perceived the model may checkpoint`` () =
    let dir = tmpDir ()
    let _, _, faces = recordingFaces ()
    let mind = mindAlways (reply "ok" [])
    let big i = sprintf "m%d-%s" i (String.replicate 1700 "x") // ~1700 chars each; recentBudget is 8000, threshold ~6400
    let msgs = [ for i in 1..6 -> Perceived(msg (big i)) ]
    let _ = (Loop.drive (env dir mind faces (tools "ok")) s0 0 msgs).Result
    // once the tail crosses ~80% of the budget, the runtime emits a near-overflow notice as a substrate Perceived
    let signals = Store.readLedgerAfter dir 0 |> List.filter (fun r -> match r.event with Perceived(Sender "substrate", _) -> true | _ -> false)
    // exactly once while the notice rides the char-bounded tail — no storm, and the notice's own think does not re-trigger it
    Expect.equal (List.length signals) 1 "the runtime signals near-overflow exactly once"
    // it is a plain Perceived (the model answers it like any inbound), journaled and lossless, telling the model the dropped turns stay recall-able
    match signals with
    | [ r ] ->
        match r.event with
        | Perceived (_, bs) -> Expect.isTrue (bs |> List.exists (function Text t -> t.Contains "recall" | _ -> false)) "the notice says the dropped turns stay recall-able"
        | _ -> failwith "expected a Perceived"
    | _ -> ()

let ``the near-overflow signal re-fires over a sustained-full burst, not just once`` () =
    let dir = tmpDir ()
    let _, _, faces = recordingFaces ()
    let mind = mindAlways (reply "ok" [])
    let big i = sprintf "m%d-%s" i (String.replicate 2500 "x") // ~2500 chars each; an 8-turn tail holds ~4 of them (>6400, over)
    let msgs = [ for i in 1..12 -> Perceived(msg (big i)) ]
    // a small recentBound makes the signal spacing short (recentBound committed events); driving well past it must
    // produce MORE THAN ONE signal — the rate-limit must not collapse to "once ever" (the failure mode of a guard that
    // never resets). The cascade test above pins the other side (no storm).
    let _ = (Loop.drive { env dir mind faces (tools "ok") with recentBound = 8 } s0 0 msgs).Result
    let signals = Store.readLedgerAfter dir 0 |> List.filter (fun r -> match r.event with Perceived(Sender "substrate", _) -> true | _ -> false)
    Expect.isTrue (List.length signals >= 2) (sprintf "the signal re-fires across a sustained-full burst, not once — saw %d" (List.length signals))

let ``the near-overflow signal does not storm during a tool cascade — watermark rate-limited`` () =
    let dir = tmpDir ()
    let _, _, faces = recordingFaces ()
    // a mind whose FIRST think fans out a parallel set of tool calls (a long active cascade of folds), then rests. The
    // tail stays permanently over threshold, so EVERY active fold re-tests it — a tail-presence guard would emit on
    // nearly each one (the notice rides the queue unfolded). Watermark rate-limiting must hold it to one per window.
    let mutable n = 0
    let mind: Mind = { think = fun _ _ -> n <- n + 1; Task.FromResult(if n = 1 then reply "" [ call "a"; call "b"; call "c"; call "d" ] else reply "ok" []) }
    let big = Perceived(msg (String.replicate 7000 "x")) // one perception already over the ~6400 threshold
    let _ = (Loop.drive (env dir mind faces (tools "ok")) s0 0 [ big ]).Result
    let signals = Store.readLedgerAfter dir 0 |> List.filter (fun r -> match r.event with Perceived(Sender "substrate", _) -> true | _ -> false)
    Expect.equal (List.length signals) 1 "near-overflow signals are watermark-rate-limited — no storm across a cascade"

let ``a turn whose call is still awaited survives the char-trim, so a parallel result keeps its tool attribution`` () =
    let dir = tmpDir ()
    let _, _, faces = recordingFaces ()
    // the first think fans out two parallel calls; "big" returns a result far over the char budget, "small" a tiny one.
    // The big result would char-trim the Call-bearing reply out of the tail before "small"'s Answered folds — but the
    // reply is kept alive while ANY of its calls is still awaited, so "small"'s result is attributed to "small", not the
    // generic "tool" default a vanished Call would force.
    let mutable n = 0
    let mind: Mind = { think = fun _ _ -> n <- n + 1; Task.FromResult(if n = 1 then reply "" [ call "big"; call "small" ] else reply "ok" []) }
    let toolsByName: Tools =
        { invoke = (fun (tc: ToolCall) -> let (ToolRef name) = tc.tool in Task.FromResult(Returned [ Text(if name = "big" then String.replicate 12000 "x" else "tiny") ]))
          catalog = (fun () -> { tools = [] }) }
    let live = (Loop.drive (env dir mind faces toolsByName) s0 0 [ Perceived(msg "go") ]).Result
    Expect.isTrue (toolResults live.recent |> List.exists (fun (name, _) -> name = "small")) "the parallel result keeps its real tool attribution"
    Expect.isFalse (toolResults live.recent |> List.exists (fun (name, _) -> name = "tool")) "no result fell back to the generic 'tool' default"

let ``a hung port times out into an honest inability — the runtime never freezes`` () =
    let dir = tmpDir ()
    let said, notices, faces = recordingFaces ()
    let hangingMind: Mind =
        { think = fun _ _ -> task {
            do! Task.Delay(TimeSpan.FromSeconds 30.0)
            return reply "too late" [] } }
    let e = { env dir hangingMind faces (tools "ok") with timeout = TimeSpan.FromMilliseconds 100.0 }
    let live = (Loop.drive e s0 0 [ Perceived(msg "hi") ]).Result // returns ~100ms, not 30s
    Expect.isEmpty (said) "should be empty" // timed out → Faulted → rest, no fabricated reply
    Expect.isFalse (live.state.active) "should not hold"
    Expect.contains (notices) (MindUnreachable) "should contain"

let ``a hung tool times out into an attributed refusal — the runtime never freezes`` () =
    let dir = tmpDir ()
    let said, _, faces = recordingFaces ()
    let hangingTools: Tools =
        { invoke = (fun _ -> task {
            do! Task.Delay(TimeSpan.FromSeconds 30.0)
            return Returned [ Text "too late" ] })
          catalog = (fun () -> { tools = [] }) }
    let mind = mindReturning [ reply "" [ call "recall" ]; reply "I'll manage without it" [] ]
    let e = { env dir mind faces hangingTools with toolTimeout = TimeSpan.FromMilliseconds 100.0 } // a hung TOOL is bounded by the per-invoke backstop (toolTimeout), not the think timeout
    let live = (Loop.drive e s0 0 [ Perceived(msg "look inward") ]).Result // returns ~100ms, not 30s
    Expect.contains (said) ("I'll manage without it") "should contain" // the model thought on past the fault, never frozen
    Expect.isTrue (Set.isEmpty live.state.awaiting) "should hold"
    // the hung tool surfaced as an attributed Refused result, never a fabricated success
    Expect.isTrue (toolResults live.recent |> List.exists (fun (tr, o) -> tr = "recall" && (match o with Refused _ -> true | _ -> false))) "should hold"

let ``a tool slower than the think timeout still completes — the invoke backstop is separate and generous`` () =
    let dir = tmpDir ()
    let said, _, faces = recordingFaces ()
    let slowTool: Tools =
        { invoke = (fun _ -> task {
            do! Task.Delay(TimeSpan.FromMilliseconds 300.0) // longer than the 50ms THINK timeout below, well under the tool backstop
            return Returned [ Text "slow result" ] })
          catalog = (fun () -> { tools = [] }) }
    let mind = mindReturning [ reply "" [ call "run" ]; reply "got it" [] ]
    // a SHORT think timeout but the default (generous) toolTimeout: a long tool must NOT be faulted at the think deadline
    let e = { env dir mind faces slowTool with timeout = TimeSpan.FromMilliseconds 50.0 }
    let live = (Loop.drive e s0 0 [ Perceived(msg "do the slow thing") ]).Result
    Expect.contains (said) ("got it") "the loop continued after the slow tool answered (not faulted at the think timeout)"
    // the tool answered (Returned) — it would be a Refused "no answer" if the think timeout had wrongly bound it
    Expect.isTrue (toolResults live.recent |> List.exists (fun (tr, o) -> tr = "run" && (match o with Returned _ -> true | _ -> false))) "the slow tool answered, attributed and successful"

let ``a dispatched-but-unjournaled result is recovered and the turn completes, not stranded`` () =
    let dir = tmpDir ()
    let said, _, faces = recordingFaces ()
    let e = env dir (mindReturning [ reply "back" [] ]) faces (tools "ok")
    let ev1 = Perceived(msg "hi")
    let s1, e1 = Decide.decide s0 ev1
    Persistence.commit dir 0 0L ev1 s1 e1 |> ignore
    // crash window: the Think was dispatched (Started) but died before its Replied was journaled
    Store.updateOutbox dir { (Store.readOutbox dir |> List.head) with status = Started }
    let wm, st = Persistence.recover dir (fun () -> s0)
    Expect.isTrue (st.thinking) "should hold" // the Think is in flight (parked)...
    let redriven = (Loop.redrive e st wm).Result // re-runs the Started effect (at-least-once)
    let live = (Loop.drive e st wm redriven).Result
    Expect.contains (said) ("back") "should contain" // ...and now resolves
    Expect.isFalse (live.state.active) "should not hold"

let ``run drives inbox messages to replies and shuts down cleanly on a closed inbox`` () =
    let dir = tmpDir ()
    let said, _, faces = recordingFaces ()
    let mind = mindReturning [ reply "hi there" [] ]
    let inbox = Channel.CreateUnbounded<Sender * Block list>()
    inbox.Writer.TryWrite(msg "hello") |> ignore
    inbox.Writer.Complete() // close after one message → run processes it, then shuts down
    (Loop.run (env dir mind faces (tools "ok")) inbox.Reader s0 0).Wait() // completes, does not hang
    Expect.contains (said) ("hi there") "should contain"

let ``a committed clock perception disarms the now-due wakes (post-commit), leaving future ones armed`` () =
    let dir = tmpDir ()
    let _, _, faces = recordingFaces ()
    Store.armWake dir (Instant 1L)    // due at the clock's time (now0 = 1000)
    Store.armWake dir (Instant 9000L) // still in the future
    let mind = mindReturning [ reply "" [] ] // the silent response to the wake-triggered Think
    (Loop.drive (env dir mind faces (tools "ok")) s0 0 [ Perceived(Sender "clock", [ Text "(a scheduled wake is due)" ]) ]).Result |> ignore
    Expect.equal (Store.readWakes dir) ([ Instant 9000L ]) "should be equal" // only the due occasion was discharged

let ``run fires a due armed wake as a clock perception (fire-late), then disarms it`` () =
    let dir = tmpDir ()
    let said, _, faces = recordingFaces ()
    // a wake armed in the PAST relative to the loop's clock (now0 = 1000) → due immediately (the fire-late case).
    Store.armWake dir (Instant 1L)
    let mind = mindReturning [ reply "back, as I meant to be" [] ] // the response to the wake's clock perception
    let inbox = Channel.CreateUnbounded<Sender * Block list>()
    inbox.Writer.Complete() // no inbound at all: the ONLY thing that can schedule the loop here is the due wake
    (Loop.run (env dir mind faces (tools "ok")) inbox.Reader s0 0).Wait() // fires the wake, then exits on the closed inbox
    Expect.contains (said) ("back, as I meant to be") "should contain" // the armed wake caused the loop to think
    Expect.isEmpty (Store.readWakes dir) "should be empty"              // ...and it fired exactly once (disarmed)

let ``the loop reports a live status snapshot for the status built-in`` () =
    let dir = tmpDir ()
    let captured = ref RuntimeStatus.empty
    let _, _, f = recordingFaces ()
    let e = { env dir (mindReturning [ reply "hi" [] ]) f (tools "ok") with report = (fun rs -> captured.Value <- rs) }
    (Loop.drive e s0 0 [ Perceived(msg "hello") ]).Result |> ignore
    Expect.isTrue (captured.Value.watermark > 0) "should hold" // a turn committed (the perceived + the reply)
    Expect.isTrue (captured.Value.atRest) "should hold"        // the loop rested at the end — nothing in flight


let tests =
    testList "Galatea.Runtime.LoopTests" [
        testList "integration" [
            testCase "the loop lives: a perceived stimulus drives a full turn to an expressed reply, then rest" ``the loop lives: a perceived stimulus drives a full turn to an expressed reply, then rest``
            testCase "the profile is furnished into the frame, unconditionally, beside the constitution" ``the profile is furnished into the frame, unconditionally, beside the constitution``
            testCase "a reply's reasoning is carried onto its Assistant turn in the recent tail" ``a reply's reasoning is carried onto its Assistant turn in the recent tail``
            testCase "a mind fault: the model says nothing fabricated; the shell surfaces a system notice" ``a mind fault: the model says nothing fabricated; the shell surfaces a system notice``
            testCase "a tool call round-trips: think -> Invoke -> Answered -> re-think -> reply, and the model sees the tool result" ``a tool call round-trips: think -> Invoke -> Answered -> re-think -> reply, and the model sees the tool result``
            testCase "a resolved tool result survives a restart in the recent tail (rehydrate re-attributes the Result)" ``a resolved tool result survives a restart in the recent tail (rehydrate re-attributes the Result)``
            testCase "a tool result's content survives a restart even when the window trimmed its Call (attribution degrades gracefully)" ``a tool result's content survives a restart even when the window trimmed its Call (attribution degrades gracefully)``
            testCase "a thought's several tool calls dispatch concurrently, not serially" ``a thought's several tool calls dispatch concurrently, not serially``
            testCase "the recent tail carries the conversation just had (a User turn then an Assistant turn)" ``the recent tail carries the conversation just had (a User turn then an Assistant turn)``
            testCase "an absorbed (duplicate) Answered is neither journaled nor rendered — at-least-once redrive can't duplicate the record" ``an absorbed (duplicate) Answered is neither journaled nor rendered — at-least-once redrive can't duplicate the record``
            testCase "the loop drops the oldest from the view by recency — no runtime summary, lossless underneath" ``the loop drops the oldest from the view by recency — no runtime summary, lossless underneath``
            testCase "the view is char-bounded, not turn-count-capped — a big budget holds far more than the old 64-turn cap" ``the view is char-bounded, not turn-count-capped — a big budget holds far more than the old 64-turn cap``
            testCase "the loop signals near-overflow once when the tail fills — a substrate Perceived the model may checkpoint" ``the loop signals near-overflow once when the tail fills — a substrate Perceived the model may checkpoint``
            testCase "the near-overflow signal re-fires over a sustained-full burst, not just once" ``the near-overflow signal re-fires over a sustained-full burst, not just once``
            testCase "the near-overflow signal does not storm during a tool cascade — watermark rate-limited" ``the near-overflow signal does not storm during a tool cascade — watermark rate-limited``
            testCase "a turn whose call is still awaited survives the char-trim, so a parallel result keeps its tool attribution" ``a turn whose call is still awaited survives the char-trim, so a parallel result keeps its tool attribution``
            testCase "a hung port times out into an honest inability — the runtime never freezes" ``a hung port times out into an honest inability — the runtime never freezes``
            testCase "a hung tool times out into an attributed refusal — the runtime never freezes" ``a hung tool times out into an attributed refusal — the runtime never freezes``
            testCase "a tool slower than the think timeout still completes — the invoke backstop is separate and generous" ``a tool slower than the think timeout still completes — the invoke backstop is separate and generous``
            testCase "a dispatched-but-unjournaled result is recovered and the turn completes, not stranded" ``a dispatched-but-unjournaled result is recovered and the turn completes, not stranded``
            testCase "run drives inbox messages to replies and shuts down cleanly on a closed inbox" ``run drives inbox messages to replies and shuts down cleanly on a closed inbox``
            testCase "a committed clock perception disarms the now-due wakes (post-commit), leaving future ones armed" ``a committed clock perception disarms the now-due wakes (post-commit), leaving future ones armed``
            testCase "run fires a due armed wake as a clock perception (fire-late), then disarms it" ``run fires a due armed wake as a clock perception (fire-late), then disarms it``
            testCase "the loop reports a live status snapshot for the status built-in" ``the loop reports a live status snapshot for the status built-in``
        ]
    ]
