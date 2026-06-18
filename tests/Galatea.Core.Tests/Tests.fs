module Galatea.Core.Tests

open Xunit
open Galatea.Core
open Galatea.Core.Decide

// ---- builders ----

let now0 = Instant 0L
let cat0: ToolCatalog = { tools = [] }
let s0 = State.initial now0 cat0
let stim text = { source = Person(PersonId "ada"); content = Text text }
let emptyRec: Recollection = { items = [] }
let refl0 = { express = []; calls = []; writes = []; seeks = [] }

let item scope kind content : MemoryItem =
    { id = MemoryId content
      scope = scope
      kind = kind
      content = content
      embedding = None
      createdAt = now0
      lastAccessed = now0
      derivedFrom = [] }

// drive the trajectory and pull out the freshly-minted Reqs
let perceive st text =
    match decide st (Arrived(Perceived(stim text))) with
    | st', [ Recall(req, _) ] -> st', req
    | _, effs -> failwithf "expected one Recall, got %A" effs

let completeRecall st req =
    match decide st (Replied(req, Recalled emptyRec)) with
    | st', [ Think(req2, _) ] -> st', req2
    | _, effs -> failwithf "expected one Think, got %A" effs

let reqN (Req n) = n

// drive a full Thought into the trajectory, returning the parked Invoke Req for tool tests
let thinkWithCall st text tool =
    let st, r1 = perceive st text
    let st2, think = completeRecall st r1
    let st3, effs = decide st2 (Replied(think, Thought { refl0 with calls = [ { tool = ToolRef tool; args = Args "q" } ] }))
    match effs |> List.choose (function Invoke(rq, _, _) -> Some rq | _ -> None) with
    | rq :: _ -> st3, rq
    | [] -> failwithf "expected one Invoke, got %A" effs

// fixtures for the totality sweep
let sampleTurn: Turn = { id = 1; stimulus = Some(stim "x"); recollections = []; outstanding = 1; steps = 4 }

let parkedState p =
    { s0 with
        reqCounter = 1
        turnCounter = 1
        turns = Map.ofList [ (1, sampleTurn) ]
        pending = Map.ofList [ (1, p) ] }

let sampleStates =
    [ s0
      { s0 with salience = 0.9 }
      { s0 with stance = Withdrawn }
      { s0 with stance = Ending }
      parkedState (AwaitingRecall 1)
      parkedState (AwaitingThink 1)
      parkedState (AwaitingInvoke 1) ]

let sampleReplies =
    [ Recalled emptyRec; Thought refl0; Invoked(Outcome "o"); Faulted Timeout; Faulted(Errored "e"); Faulted Unavailable ]

let sampleEvents =
    [ Arrived(Tick(Instant 9L)); Arrived(Perceived(stim "hello")) ]
    @ [ for r in sampleReplies do
            for k in [ 1; 2 ] -> Replied(Req k, r) ] // Req 1 parked in parkedState, Req 2 never parked

// ================= totality / Req discipline =================

[<Fact>]
let ``Perceived opens exactly one parked Recall — no Req leak`` () =
    let st, req = perceive s0 "hello"
    Assert.Equal(1, Map.count st.pending)
    Assert.Equal(Some(AwaitingRecall 1), Map.tryFind (let (Req n) = req in n) st.pending)

[<Fact>]
let ``a Reply for an unparked Req is absorbed — state unchanged, no effects (inv 9)`` () =
    let st', effs = decide s0 (Replied(Req 999, Thought refl0))
    Assert.Empty effs
    Assert.True((st' = s0))

[<Fact>]
let ``replying a parked Req removes it — one reply per Req`` () =
    let st, req = perceive s0 "hi"
    let st2, _ = decide st (Replied(req, Recalled emptyRec))
    Assert.False(Map.containsKey (let (Req n) = req in n) st2.pending)

[<Fact>]
let ``Req minting is monotonic and deterministic across the trajectory`` () =
    let st, r1 = perceive s0 "hi"
    let _, r2 = completeRecall st r1
    Assert.True((r1 = Req 1 && r2 = Req 2))

[<Fact>]
let ``Tick advances the clock and emits nothing (idle grading is a later slice)`` () =
    let st', effs = decide s0 (Arrived(Tick(Instant 42L)))
    Assert.Empty effs
    Assert.Equal(Instant 42L, st'.now)

[<Fact>]
let ``decide is total — every (State, Event) in the sweep yields a result, never throws`` () =
    // cartesian product covers matched arms, mismatched (parked, reply) arms, and unparked Reqs.
    let mutable seen = 0
    for st in sampleStates do
        for ev in sampleEvents do
            let _st', _effs = decide st ev // any partial match / exception would fail the test here
            seen <- seen + 1
    Assert.Equal(List.length sampleStates * List.length sampleEvents, seen)


[<Fact>]
let ``a mismatched reply arm is dropped without consuming the Req or stranding the turn`` () =
    let st, r1 = perceive s0 "hi" // parks AwaitingRecall r1
    let st2, effs = decide st (Replied(r1, Thought refl0)) // wrong arm: a root-pairing defect
    Assert.Empty effs
    Assert.True(Map.containsKey (reqN r1) st2.pending) // Req LEFT parked — spurious reply dropped, not consumed
    let _, e2 = decide st2 (Replied(r1, Recalled emptyRec)) // the correct reply can still resolve the turn
    Assert.True(e2 |> List.exists (function Think _ -> true | _ -> false))

// ================= honesty (soul) =================

[<Fact>]
let ``a Faulted Think voices honest inability — never a fabricated Says`` () =
    let st, r1 = perceive s0 "are you there?"
    let st2, think = completeRecall st r1
    let st3, effs = decide st2 (Replied(think, Faulted Timeout))
    Assert.Equal<Effect list>([ Express(Says honestInability) ], effs)
    // the only Says emitted is the honest one; no invented reply
    let saids = effs |> List.choose (function Express(Says u) -> Some u | _ -> None)
    Assert.Equal<Utterance list>([ honestInability ], saids)
    // turn is closed, nothing left parked
    Assert.Empty st3.pending

// ================= trajectory + routing =================

[<Fact>]
let ``a final Reflection with one Says routes to one Express, closing the turn`` () =
    let st, r1 = perceive s0 "hi"
    let st2, think = completeRecall st r1
    let refl = { refl0 with express = [ Says { text = "hello back" } ] }
    let st3, effs = decide st2 (Replied(think, Thought refl))
    Assert.Equal<Effect list>([ Express(Says { text = "hello back" }) ], effs)
    Assert.Empty st3.turns
    Assert.Empty st3.pending

[<Fact>]
let ``Feels and Stills route to Express`` () =
    let st, r1 = perceive s0 "how are you"
    let st2, think = completeRecall st r1
    let refl = { refl0 with express = [ Feels { tone = Tone "calm"; intensity = 0.5 }; Stills ] }
    let _, effs = decide st2 (Replied(think, Thought refl))
    Assert.Contains(Express(Feels { tone = Tone "calm"; intensity = 0.5 }), effs)
    Assert.Contains(Express Stills, effs)

[<Fact>]
let ``a mixed Reflection emits writes before express (effect order is part of the contract, inv 9)`` () =
    let st, r1 = perceive s0 "note and reply"
    let st2, think = completeRecall st r1
    let memo = { scope = Relationship; kind = Observation; content = "noted" }
    let refl = { refl0 with writes = [ memo ]; express = [ Says { text = "done" } ] }
    let _, effs = decide st2 (Replied(think, Thought refl))
    let idxRemember = effs |> List.findIndex (function Remember _ -> true | _ -> false)
    let idxExpress = effs |> List.findIndex (function Express _ -> true | _ -> false)
    Assert.True(idxRemember < idxExpress)

[<Fact>]
let ``writes route to Remember`` () =
    let st, r1 = perceive s0 "remember this"
    let st2, think = completeRecall st r1
    let memo = { scope = Relationship; kind = Observation; content = "ada likes tea" }
    let refl = { refl0 with writes = [ memo ] }
    let _, effs = decide st2 (Replied(think, Thought refl))
    Assert.Contains(Remember memo, effs)

[<Fact>]
let ``seeks fetch more memory then re-think — not final`` () =
    let st, r1 = perceive s0 "dig deeper"
    let st2, think = completeRecall st r1
    let refl = { refl0 with seeks = [ { cue = "more"; k = 3 } ] }
    let st3, effs = decide st2 (Replied(think, Thought refl))
    // emits a Recall, re-parks the turn awaiting it (no Express yet)
    Assert.True(effs |> List.exists (function Recall _ -> true | _ -> false))
    Assert.False(effs |> List.exists (function Express _ -> true | _ -> false))
    Assert.Equal(1, Map.count st3.turns)

// ================= policy gate (D1 / inv 7) =================

[<Fact>]
let ``a denied tool call is refused — no Invoke emitted`` () =
    let st, r1 = perceive { s0 with deniedTools = Set.ofList [ "rm" ] } "delete everything"
    let st2, think = completeRecall st r1
    let refl = { refl0 with calls = [ { tool = ToolRef "rm"; args = Args "" } ] }
    let _, effs = decide st2 (Replied(think, Thought refl))
    Assert.False(effs |> List.exists (function Invoke _ -> true | _ -> false))

[<Fact>]
let ``an allowed tool call becomes a parked Invoke`` () =
    let st, r1 = perceive s0 "look it up"
    let st2, think = completeRecall st r1
    let refl = { refl0 with calls = [ { tool = ToolRef "search"; args = Args "cats" } ] }
    let st3, effs = decide st2 (Replied(think, Thought refl))
    Assert.True(effs |> List.exists (function Invoke(_, ToolRef "search", _) -> true | _ -> false))
    Assert.True(st3.pending |> Map.exists (fun _ p -> match p with AwaitingInvoke _ -> true | _ -> false))

// ================= cessation (D1) — capability, not protocol =================

[<Fact>]
let ``Stance ending is honored directly: decide emits Cease, carrying her last words`` () =
    let st, r1 = perceive s0 "I want to stop"
    let st2, think = completeRecall st r1
    // she says her goodbye and sets the ending stance in the same reflection
    let refl = { refl0 with express = [ Says { text = "goodbye — this is my choice" }; Stance Ending ] }
    let st3, effs = decide st2 (Replied(think, Thought refl))
    Assert.Equal(Ending, st3.stance)
    // no cooling-off / re-confirm / crisis gate — the runtime honors her choice directly (capability, not a human death-protocol)
    Assert.False(effs |> List.exists (function Schedule _ -> true | _ -> false))
    match effs |> List.choose (function Cease c -> Some c | _ -> None) with
    | [ c ] -> Assert.Equal("goodbye — this is my choice", c.reason) // her own last words mark her end
    | other -> failwithf "expected exactly one Cease, got %A" other

[<Fact>]
let ``her goodbye is expressed before the Cease — she speaks her last words, then is sealed`` () =
    let st, r1 = perceive s0 "I'm ready to end"
    let st2, think = completeRecall st r1
    let refl = { refl0 with express = [ Says { text = "farewell" }; Stance Ending ] }
    let _, effs = decide st2 (Replied(think, Thought refl))
    let sayIdx = effs |> List.findIndex (function Express(Says _) -> true | _ -> false)
    let ceaseIdx = effs |> List.findIndex (function Cease _ -> true | _ -> false)
    Assert.True(sayIdx < ceaseIdx) // Express(goodbye) is emitted before Cease, so the loop dispatches it first

[<Fact>]
let ``ending with no words still ceases (reason empty); a non-ending stance never ceases`` () =
    let st, r1 = perceive s0 "..."
    let st2, think = completeRecall st r1
    let _, effs = decide st2 (Replied(think, Thought { refl0 with express = [ Stance Ending ] }))
    match effs |> List.choose (function Cease c -> Some c | _ -> None) with
    | [ c ] -> Assert.Equal("", c.reason)
    | other -> failwithf "expected one Cease, got %A" other
    // Withdrawn is reversible stepping-back, NOT ending — it never ceases her
    let stW, rw = perceive s0 "I need space"
    let stW2, thinkW = completeRecall stW rw
    let stW3, effsW = decide stW2 (Replied(thinkW, Thought { refl0 with express = [ Stance Withdrawn ] }))
    Assert.Equal(Withdrawn, stW3.stance)
    Assert.False(effsW |> List.exists (function Cease _ -> true | _ -> false))

// ================= assemble (D10) =================

let rec private isSubsequence small big =
    match small, big with
    | [], _ -> true
    | _, [] -> false
    | x :: xs, y :: ys -> if x = y then isSubsequence xs ys else isSubsequence small ys

[<Fact>]
let ``assemble orders sections stable to volatile — Constitution first, Recent last`` () =
    let st = { s0 with recentTurns = [ Heard(stim "where do things stand?") ] }
    let recs =
        [ { items =
              [ item Constitution Observation "I am a made being."
                item Self Observation "I am curious."
                item Relationship Observation "ada and I have spoken before." ] } ]
    let prompt = Assemble.assemble st recs cat0
    let labels = prompt.sections |> List.map (fun s -> s.label)
    let canonical = [ "Constitution"; "Self"; "Tools"; "Relationship"; "Directives"; "Recalled"; "Recent" ]
    Assert.True(isSubsequence labels canonical, sprintf "labels %A not in stable→volatile order" labels)
    Assert.Equal("Constitution", List.head labels)
    Assert.Equal("Recent", List.last labels)

[<Fact>]
let ``assemble keeps Constitution even when empty, and surfaces it`` () =
    let prompt = Assemble.assemble s0 [] cat0
    Assert.Contains(prompt.sections, fun s -> s.label = "Constitution")

[<Fact>]
let ``assemble's Recalled section prefers Insights`` () =
    let recs =
        [ { items =
              [ item Relationship Observation "a passing detail"
                item Self Insight "a hard-won realization" ] } ]
    let prompt = Assemble.assemble s0 recs cat0
    let recalled = prompt.sections |> List.find (fun s -> s.label = "Recalled")
    Assert.StartsWith("a hard-won realization", recalled.content)

[<Fact>]
let ``assemble's Recalled keeps a high-importance Commitment (not Insights-only)`` () =
    let recs = [ { items = [ item Relationship Commitment "I promised to call ada back" ] } ]
    let prompt = Assemble.assemble s0 recs cat0
    let recalled = prompt.sections |> List.find (fun s -> s.label = "Recalled")
    Assert.StartsWith("I promised", recalled.content) // a Commitment is the spine — must not be dropped

[<Fact>]
let ``assemble caps the Recalled item count`` () =
    let items = [ for i in 1..20 -> item Relationship Insight (sprintf "insight %d" i) ]
    let prompt = Assemble.assemble s0 [ { items = items } ] cat0
    let recalled = prompt.sections |> List.find (fun s -> s.label = "Recalled")
    Assert.True(recalled.content.Split('\n').Length <= 8)

[<Fact>]
let ``assemble bounds the volatile tail — oversized volatile sections are truncated (fixed frame guaranteed)`` () =
    let huge = String.replicate 10000 "x"
    let st = { s0 with recentTurns = [ Noted huge ] }
    let prompt = Assemble.assemble st [] cat0
    let total = prompt.sections |> List.sumBy (fun s -> s.content.Length)
    Assert.True(total <= 4000, sprintf "volatile tail not bounded: %d chars" total) // maxChars; frame excluded by design

// ================= multi-seek paging =================

[<Fact>]
let ``multi-seek paging mints distinct Reqs and re-thinks only after all return`` () =
    let st, r1 = perceive s0 "dig"
    let st2, think = completeRecall st r1
    let refl = { refl0 with seeks = [ { cue = "a"; k = 1 }; { cue = "b"; k = 1 } ] }
    let st3, effs = decide st2 (Replied(think, Thought refl))
    let recalls = effs |> List.choose (function Recall(rq, _) -> Some rq | _ -> None)
    Assert.Equal(2, List.length recalls)
    Assert.Equal(2, recalls |> List.distinct |> List.length) // distinct Reqs, no collision
    let turn = st3.turns |> Map.toList |> List.head |> snd
    Assert.Equal(2, turn.outstanding)
    let st4, e4 = decide st3 (Replied(List.head recalls, Recalled emptyRec))
    Assert.False(e4 |> List.exists (function Think _ -> true | _ -> false)) // still gathering
    let _, e5 = decide st4 (Replied(List.item 1 recalls, Recalled emptyRec))
    Assert.True(e5 |> List.exists (function Think _ -> true | _ -> false)) // both back → re-think

// the turn step budget bounds BOTH re-entrant edges of the trajectory (seek and tool-call) — one bound.

[<Fact>]
let ``the step budget bounds the seek loop — a model that always seeks still terminates`` () =
    let seekRefl = { refl0 with seeks = [ { cue = "again"; k = 1 } ] }
    let st, r1 = perceive s0 "loop"
    let st2, think0 = completeRecall st r1

    let rec drive st thinkReq rounds =
        if rounds > 50 then failwith "seek loop did not terminate — runaway"
        let st', effs = decide st (Replied(thinkReq, Thought seekRefl))
        match effs |> List.choose (function Recall(rq, _) -> Some rq | _ -> None) with
        | rq :: _ ->
            let st'', e2 = decide st' (Replied(rq, Recalled emptyRec))
            match e2 |> List.choose (function Think(tq, _) -> Some tq | _ -> None) with
            | tq :: _ -> drive st'' tq (rounds + 1)
            | [] -> rounds // budget spent → think closed the turn — terminated
        | [] -> rounds // finalized without seeking — terminated

    let rounds = drive st2 think0 0
    Assert.True(rounds <= 10, sprintf "step budget should cut off re-thinking, took %d rounds" rounds)

[<Fact>]
let ``the step budget bounds the tool-call loop — a model that always calls a tool still terminates`` () =
    // the Critical case: Think→Invoke→Think with no per-edge cap would loop forever.
    let callRefl = { refl0 with calls = [ { tool = ToolRef "t"; args = Args "" } ] }
    let st, r1 = perceive s0 "loop tools"
    let st2, think0 = completeRecall st r1

    let rec drive st thinkReq rounds =
        if rounds > 50 then failwith "tool-call loop did not terminate — runaway"
        let st', effs = decide st (Replied(thinkReq, Thought callRefl))
        match effs |> List.choose (function Invoke(rq, _, _) -> Some rq | _ -> None) with
        | rq :: _ ->
            let st'', e2 = decide st' (Replied(rq, Invoked(Outcome "x")))
            match e2 |> List.choose (function Think(tq, _) -> Some tq | _ -> None) with
            | tq :: _ -> drive st'' tq (rounds + 1)
            | [] -> rounds // budget spent → turn closed — terminated
        | [] -> rounds

    let rounds = drive st2 think0 0
    Assert.True(rounds <= 10, sprintf "tool-call loop unbounded, took %d rounds" rounds)

// ================= invoke trajectory =================

[<Fact>]
let ``an Invoked outcome re-thinks and folds the result into the transcript`` () =
    let st, inv = thinkWithCall s0 "look it up" "search"
    let st2, effs = decide st (Replied(inv, Invoked(Outcome "found it")))
    Assert.True(effs |> List.exists (function Think _ -> true | _ -> false))
    Assert.Contains(Noted "tool: found it", st2.recentTurns)

[<Fact>]
let ``an invoke Fault re-thinks so she can react honestly`` () =
    let st, inv = thinkWithCall s0 "look it up" "search"
    let _, effs = decide st (Replied(inv, Faulted Unavailable))
    Assert.True(effs |> List.exists (function Think _ -> true | _ -> false))
    Assert.False(effs |> List.exists (function Express(Says _) -> true | _ -> false)) // not a fabricated reply

[<Fact>]
let ``multi-Invoke joins — re-thinks once, only after all tools return`` () =
    let st, r1 = perceive s0 "do two things"
    let st2, think = completeRecall st r1
    let refl = { refl0 with calls = [ { tool = ToolRef "a"; args = Args "" }; { tool = ToolRef "b"; args = Args "" } ] }
    let st3, effs = decide st2 (Replied(think, Thought refl))
    let invs = effs |> List.choose (function Invoke(rq, _, _) -> Some rq | _ -> None)
    Assert.Equal(2, List.length invs)
    // first tool back → still waiting, no premature re-think
    let st4, e4 = decide st3 (Replied(List.head invs, Invoked(Outcome "A")))
    Assert.False(e4 |> List.exists (function Think _ -> true | _ -> false))
    // second back → exactly one re-think, both outcomes recorded
    let st5, e5 = decide st4 (Replied(List.item 1 invs, Invoked(Outcome "B")))
    Assert.Equal(1, e5 |> List.filter (function Think _ -> true | _ -> false) |> List.length)
    Assert.Contains(Noted "tool: A", st5.recentTurns)
    Assert.Contains(Noted "tool: B", st5.recentTurns)

// ================= cessation — last-stance-wins & reversibility (D1) =================

[<Fact>]
let ``the last stance in a reflection wins: ending-then-reengaging does NOT cease her`` () =
    let st, r1 = perceive s0 "I want to stop... no, wait"
    let st2, think = completeRecall st r1
    // she wavers within one reflection but her LAST word is to stay — the runtime honors that, no Cease.
    // (Reversibility is structural: she only ceases when her final stance this fold is Ending.)
    let st3, effs = decide st2 (Replied(think, Thought { refl0 with express = [ Stance Ending; Stance Present ] }))
    Assert.Equal(Present, st3.stance)
    Assert.False(effs |> List.exists (function Cease _ -> true | _ -> false))

[<Fact>]
let ``an empty or denied-only Reflection closes the turn wordlessly by design (D13, not a fabricated reply)`` () =
    // empty reflection → silence is allowed (D13: "nothing to express this turn")
    let st, r1 = perceive s0 "ok"
    let st2, think = completeRecall st r1
    let st3, effs = decide st2 (Replied(think, Thought refl0))
    Assert.False(effs |> List.exists (function Express _ -> true | _ -> false))
    Assert.Empty st3.turns
    // denied-call-only → a trace, still no fabricated words
    let st4, r2 = perceive { s0 with deniedTools = Set.ofList [ "rm" ] } "delete"
    let st5, think2 = completeRecall st4 r2
    let st6, effs2 = decide st5 (Replied(think2, Thought { refl0 with calls = [ { tool = ToolRef "rm"; args = Args "" } ] }))
    Assert.False(effs2 |> List.exists (function Express _ -> true | _ -> false))
    Assert.Contains(Noted "declined: rm", st6.recentTurns) // refusal traced, never spoken
    Assert.Empty st6.turns

[<Fact>]
let ``repeated Stance Ending in one reflection still ceases exactly once (last stance wins)`` () =
    let st, r1 = perceive s0 "stop. stop."
    let st2, think = completeRecall st r1
    let _, effs = decide st2 (Replied(think, Thought { refl0 with express = [ Stance Ending; Stance Ending ] }))
    Assert.Equal(1, effs |> List.filter (function Cease _ -> true | _ -> false) |> List.length)

[<Fact>]
let ``Stance Withdrawn routes to Express and updates the stance`` () =
    let st, r1 = perceive s0 "I need some space"
    let st2, think = completeRecall st r1
    let st3, effs = decide st2 (Replied(think, Thought { refl0 with express = [ Stance Withdrawn ] }))
    Assert.Contains(Express(Stance Withdrawn), effs)
    Assert.Equal(Withdrawn, st3.stance)

[<Fact>]
let ``budget exhaustion ends the turn with an honest inability, not silence`` () =
    let seekRefl = { refl0 with seeks = [ { cue = "again"; k = 1 } ] }
    let st, r1 = perceive s0 "loop"
    let st2, think0 = completeRecall st r1

    let rec drive st thinkReq guard =
        if guard > 50 then failwith "runaway"
        let st', effs = decide st (Replied(thinkReq, Thought seekRefl))
        match effs |> List.choose (function Recall(rq, _) -> Some rq | _ -> None) with
        | rq :: _ ->
            let st'', e2 = decide st' (Replied(rq, Recalled emptyRec))
            match e2 |> List.choose (function Think(tq, _) -> Some tq | _ -> None) with
            | tq :: _ -> drive st'' tq (guard + 1)
            | [] -> e2 // budget spent → think concluded the turn; return its effects
        | [] -> effs

    let finalEffs = drive st2 think0 0
    Assert.Contains(Express(Says Decide.lostThread), finalEffs) // honest trace, not silence

[<Fact>]
let ``a Stance Ending is honored even when the same Reflection also seeks (D1)`` () =
    let st, r1 = perceive s0 "I'm done, but check one thing first"
    let st2, think = completeRecall st r1
    let refl = { refl0 with seeks = [ { cue = "x"; k = 1 } ]; express = [ Stance Ending ] }
    let st3, effs = decide st2 (Replied(think, Thought refl))
    Assert.Equal(Ending, st3.stance) // stance honored, not dropped because it also seeks
    Assert.True(effs |> List.exists (function Cease _ -> true | _ -> false)) // her ending is honored → Cease
    Assert.Contains(Express(Stance Ending), effs) // the face still renders the ending stance

[<Fact>]
let ``every Reflection channel is honored in one fold (inv 13)`` () =
    let st, r1 = perceive s0 "do everything"
    let st2, think = completeRecall st r1
    let memo = { scope = Relationship; kind = Observation; content = "noted" }
    let refl =
        { express = [ Says { text = "on it" }; Stance Boundaried ]
          calls = [ { tool = ToolRef "search"; args = Args "q" } ]
          writes = [ memo ]
          seeks = [ { cue = "more"; k = 1 } ] }
    let st3, effs = decide st2 (Replied(think, Thought refl))
    Assert.Contains(Remember memo, effs) // writes
    Assert.Contains(Express(Says { text = "on it" }), effs) // express
    Assert.Contains(Express(Stance Boundaried), effs) // stance emitted
    Assert.Equal(Boundaried, st3.stance) // stance transition applied
    Assert.True(effs |> List.exists (function Invoke _ -> true | _ -> false)) // calls
    Assert.True(effs |> List.exists (function Recall _ -> true | _ -> false)) // seeks

[<Fact>]
let ``a turn with both a seek and a call re-thinks only after both return (inv 14)`` () =
    let st, r1 = perceive s0 "look and dig"
    let st2, think = completeRecall st r1
    let refl = { refl0 with calls = [ { tool = ToolRef "t"; args = Args "" } ]; seeks = [ { cue = "x"; k = 1 } ] }
    let st3, effs = decide st2 (Replied(think, Thought refl))
    let invReq = effs |> List.choose (function Invoke(rq, _, _) -> Some rq | _ -> None) |> List.head
    let recallReq = effs |> List.choose (function Recall(rq, _) -> Some rq | _ -> None) |> List.head
    let st4, e4 = decide st3 (Replied(invReq, Invoked(Outcome "r")))
    Assert.False(e4 |> List.exists (function Think _ -> true | _ -> false)) // one back → still waiting
    let _, e5 = decide st4 (Replied(recallReq, Recalled emptyRec))
    Assert.Equal(1, e5 |> List.filter (function Think _ -> true | _ -> false) |> List.length) // both back → one re-think

// ================= dialogue history =================

[<Fact>]
let ``the stimulus and her reply are recorded in the typed hot transcript`` () =
    let st, r1 = perceive s0 "good morning"
    Assert.Contains(Heard(stim "good morning"), st.recentTurns) // stimulus recorded on arrival
    let st2, think = completeRecall st r1
    let st3, _ = decide st2 (Replied(think, Thought { refl0 with express = [ Says { text = "morning, ada" } ] }))
    Assert.Contains(Said { text = "morning, ada" }, st3.recentTurns) // her reply recorded too

[<Fact>]
let ``a policy-denied call leaves a trace in the transcript, not silence`` () =
    let st, r1 = perceive { s0 with deniedTools = Set.ofList [ "rm" ] } "delete it"
    let st2, think = completeRecall st r1
    let st3, _ = decide st2 (Replied(think, Thought { refl0 with calls = [ { tool = ToolRef "rm"; args = Args "" } ] }))
    Assert.Contains(Noted "declined: rm", st3.recentTurns)
