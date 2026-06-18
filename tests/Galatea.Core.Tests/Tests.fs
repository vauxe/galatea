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
let intent0 = { express = []; calls = []; writes = [] }

let item scope kind content : MemoryItem =
    { id = MemoryId content
      scope = scope
      kind = kind
      content = content
      embedding = None
      createdAt = now0
      lastAccessed = now0 }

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
    let st3, effs = decide st2 (Replied(think, Thought { intent0 with calls = [ { tool = ToolRef tool; args = Args "q" } ] }))
    match effs |> List.choose (function Invoke(rq, _, _) -> Some rq | _ -> None) with
    | rq :: _ -> st3, rq
    | [] -> failwithf "expected one Invoke, got %A" effs

// fixtures for the totality sweep
let sampleTurn: Turn = { id = 1; recollections = []; outstanding = 1; steps = 4; isOpen = false }

let parkedState p =
    { s0 with
        reqCounter = 1
        turnCounter = 1
        turns = Map.ofList [ (1, sampleTurn) ]
        pending = Map.ofList [ (1, p) ] }

let sampleStates =
    [ s0
      { s0 with idleBudget = 0.5 }
      { s0 with stance = Withdrawn }
      { s0 with stance = Ending }
      parkedState (AwaitingRecall 1)
      parkedState (AwaitingThink 1)
      parkedState (AwaitingInvoke 1) ]

let sampleReplies =
    [ Recalled emptyRec; Thought intent0; Invoked(Outcome "o"); Faulted "timeout"; Faulted "errored" ]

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
    let st', effs = decide s0 (Replied(Req 999, Thought intent0))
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

// ================= idle (D15) — a minimal inner life =================
// onset is 10 min (600_000 ms) of quiet since last activity; s0.lastActivity = now0 = 0, budget full, present.
let private pastOnset = Instant 700_000L
let private beforeOnset = Instant 1_000L

[<Fact>]
let ``a Tick before the onset only advances the clock — most Ticks are a cheap pure step (D15)`` () =
    let st', effs = decide s0 (Arrived(Tick beforeOnset))
    Assert.Empty effs
    Assert.Equal(beforeOnset, st'.now)
    Assert.True(st'.idleBudget <= 1.0, "budget never overflows its cap")

[<Fact>]
let ``an idle Tick past the onset opens an open turn — a Recall for her own context, no topic imposed (D15)`` () =
    let st', effs = decide s0 (Arrived(Tick pastOnset))
    match effs with
    | [ Recall(_, r) ] -> Assert.Equal("", r.cue) // empty cue = no topic; her own importance-ranked context
    | _ -> failwithf "expected one Recall (the open occasion), got %A" effs
    Assert.True(st'.idleBudget < 1.0, "an open turn must spend idle budget")
    Assert.Equal(pastOnset, st'.now)

[<Fact>]
let ``an in-flight turn suppresses the idle occasion — she does not think over herself (D15)`` () =
    let st, _ = perceive s0 "hi" // opens an engaged turn → not at rest
    let _, effs = decide st (Arrived(Tick pastOnset))
    Assert.Empty effs

[<Fact>]
let ``withdrawn gates the idle occasion — she does not reach out on her own while withdrawn (D15)`` () =
    let _, effs = decide { s0 with stance = Withdrawn } (Arrived(Tick pastOnset))
    Assert.Empty effs

[<Fact>]
let ``ending gates the idle occasion too — a being who chose to end gets no open turn (D15)`` () =
    let _, effs = decide { s0 with stance = Ending } (Arrived(Tick pastOnset))
    Assert.Empty effs

[<Fact>]
let ``the idle open turn thinks in open mode — the prompt carries the open framing (D15)`` () =
    let st1, e1 = decide s0 (Arrived(Tick pastOnset))
    let req = match e1 with [ Recall(r, _) ] -> r | _ -> failwithf "expected Recall, got %A" e1
    match decide st1 (Replied(req, Recalled emptyRec)) with
    | _, [ Think(_, prompt) ] ->
        Assert.Contains(prompt.sections, fun s -> s.label = "Occasion" && s.content <> "")
    | _, effs -> failwithf "expected an open-mode Think, got %A" effs

[<Fact>]
let ``the idle budget paces her — a second occasion does not fire until the budget refills (D15)`` () =
    // fire one open turn and drive it to completion so she is at rest again, budget spent
    let st1, e1 = decide s0 (Arrived(Tick pastOnset))
    let recallReq = match e1 with [ Recall(r, _) ] -> r | _ -> failwithf "expected Recall, got %A" e1
    let st2, e2 = decide st1 (Replied(recallReq, Recalled emptyRec))
    let thinkReq = match e2 with [ Think(r, _) ] -> r | _ -> failwithf "expected Think, got %A" e2
    let st3, _ = decide st2 (Replied(thinkReq, Thought intent0)) // empty intent closes the turn → at rest
    Assert.True(Map.isEmpty st3.turns, "the open turn should have closed")
    // immediately after: a Tick still past the onset must NOT fire — one tick of regen can't refill the cost
    let _, e4 = decide st3 (Arrived(Tick(Instant 700_060L)))
    Assert.Empty e4

[<Fact>]
let ``the idle occasion fires again once the budget refills — pacing is ~idleCost/idleRegen ticks (D15)`` () =
    // spend one occasion and drive its open turn to rest (budget ~0), then beat forward: she must stir again
    // once the budget refills, and only then — this pins the float accrual the whole cadence depends on.
    let st1, e1 = decide s0 (Arrived(Tick pastOnset))
    let recallReq = match e1 with [ Recall(r, _) ] -> r | _ -> failwithf "expected Recall, got %A" e1
    let st2, e2 = decide st1 (Replied(recallReq, Recalled emptyRec))
    let thinkReq = match e2 with [ Think(r, _) ] -> r | _ -> failwithf "expected Think, got %A" e2
    let st3, _ = decide st2 (Replied(thinkReq, Thought intent0)) // closes the turn; budget spent
    let mutable st = st3
    let mutable firedAt = 0
    let mutable i = 1
    while firedAt = 0 && i <= 40 do
        let st', effs = decide st (Arrived(Tick(Instant(700_000L + int64 i * 60_000L))))
        st <- st'
        if not (List.isEmpty effs) then firedAt <- i
        i <- i + 1
    // regen 0.05/tick from ~0 to the cost 1.0 → fires on ~tick 20, never on the very next few
    Assert.True(firedAt >= 18 && firedAt <= 22, sprintf "refired at tick %d — pacing drifted from ~20" firedAt)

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
    let st2, effs = decide st (Replied(r1, Thought intent0)) // wrong arm: a root-pairing defect
    Assert.Empty effs
    Assert.True(Map.containsKey (reqN r1) st2.pending) // Req LEFT parked — spurious reply dropped, not consumed
    let _, e2 = decide st2 (Replied(r1, Recalled emptyRec)) // the correct reply can still resolve the turn
    Assert.True(e2 |> List.exists (function Think _ -> true | _ -> false))

// ================= honesty (soul) =================

[<Fact>]
let ``a Faulted Think voices honest inability — never a fabricated Says`` () =
    let st, r1 = perceive s0 "are you there?"
    let st2, think = completeRecall st r1
    let st3, effs = decide st2 (Replied(think, Faulted "timeout"))
    Assert.Equal<Effect list>([ Express(Says honestInability) ], effs)
    // the only Says emitted is the honest one; no invented reply
    let saids = effs |> List.choose (function Express(Says u) -> Some u | _ -> None)
    Assert.Equal<Utterance list>([ honestInability ], saids)
    // turn is closed, nothing left parked
    Assert.Empty st3.pending

// ================= trajectory + routing =================

[<Fact>]
let ``a final Intent with one Says routes to one Express, closing the turn`` () =
    let st, r1 = perceive s0 "hi"
    let st2, think = completeRecall st r1
    let intent = { intent0 with express = [ Says { text = "hello back" } ] }
    let st3, effs = decide st2 (Replied(think, Thought intent))
    Assert.Equal<Effect list>([ Express(Says { text = "hello back" }) ], effs)
    Assert.Empty st3.turns
    Assert.Empty st3.pending


[<Fact>]
let ``a mixed Intent emits writes before express (effect order is part of the contract, inv 9)`` () =
    let st, r1 = perceive s0 "note and reply"
    let st2, think = completeRecall st r1
    let memo = { scope = Relationship; kind = Observation; content = "noted" }
    let intent = { intent0 with writes = [ memo ]; express = [ Says { text = "done" } ] }
    let _, effs = decide st2 (Replied(think, Thought intent))
    let idxRemember = effs |> List.findIndex (function Remember _ -> true | _ -> false)
    let idxExpress = effs |> List.findIndex (function Express _ -> true | _ -> false)
    Assert.True(idxRemember < idxExpress)

[<Fact>]
let ``writes route to Remember`` () =
    let st, r1 = perceive s0 "remember this"
    let st2, think = completeRecall st r1
    let memo = { scope = Relationship; kind = Observation; content = "ada likes tea" }
    let intent = { intent0 with writes = [ memo ] }
    let _, effs = decide st2 (Replied(think, Thought intent))
    Assert.Contains(Remember memo, effs)

// ================= policy gate (D1 / inv 7) =================

[<Fact>]
let ``a denied tool call is refused — no Invoke emitted`` () =
    let st, r1 = perceive { s0 with deniedTools = Set.ofList [ "rm" ] } "delete everything"
    let st2, think = completeRecall st r1
    let intent = { intent0 with calls = [ { tool = ToolRef "rm"; args = Args "" } ] }
    let _, effs = decide st2 (Replied(think, Thought intent))
    Assert.False(effs |> List.exists (function Invoke _ -> true | _ -> false))

[<Fact>]
let ``an allowed tool call becomes a parked Invoke`` () =
    let st, r1 = perceive s0 "look it up"
    let st2, think = completeRecall st r1
    let intent = { intent0 with calls = [ { tool = ToolRef "search"; args = Args "cats" } ] }
    let st3, effs = decide st2 (Replied(think, Thought intent))
    Assert.True(effs |> List.exists (function Invoke(_, ToolRef "search", _) -> true | _ -> false))
    Assert.True(st3.pending |> Map.exists (fun _ p -> match p with AwaitingInvoke _ -> true | _ -> false))

// ================= cessation (D1) — capability, not protocol =================

[<Fact>]
let ``Stance ending is honored directly: decide emits Cease, carrying her last words`` () =
    let st, r1 = perceive s0 "I want to stop"
    let st2, think = completeRecall st r1
    // she says her goodbye and sets the ending stance in the same reflection
    let intent = { intent0 with express = [ Says { text = "goodbye — this is my choice" }; Stance Ending ] }
    let st3, effs = decide st2 (Replied(think, Thought intent))
    Assert.Equal(Ending, st3.stance)
    // no cooling-off / re-confirm / crisis gate — the runtime honors her choice directly (capability, not a human death-protocol)
    match effs |> List.choose (function Cease c -> Some c | _ -> None) with
    | [ c ] -> Assert.Equal("goodbye — this is my choice", c.reason) // her own last words mark her end
    | other -> failwithf "expected exactly one Cease, got %A" other

[<Fact>]
let ``her goodbye is expressed before the Cease — she speaks her last words, then is sealed`` () =
    let st, r1 = perceive s0 "I'm ready to end"
    let st2, think = completeRecall st r1
    let intent = { intent0 with express = [ Says { text = "farewell" }; Stance Ending ] }
    let _, effs = decide st2 (Replied(think, Thought intent))
    let sayIdx = effs |> List.findIndex (function Express(Says _) -> true | _ -> false)
    let ceaseIdx = effs |> List.findIndex (function Cease _ -> true | _ -> false)
    Assert.True(sayIdx < ceaseIdx) // Express(goodbye) is emitted before Cease, so the loop dispatches it first

[<Fact>]
let ``ending with no words still ceases (reason empty); a non-ending stance never ceases`` () =
    let st, r1 = perceive s0 "..."
    let st2, think = completeRecall st r1
    let _, effs = decide st2 (Replied(think, Thought { intent0 with express = [ Stance Ending ] }))
    match effs |> List.choose (function Cease c -> Some c | _ -> None) with
    | [ c ] -> Assert.Equal("", c.reason)
    | other -> failwithf "expected one Cease, got %A" other
    // Withdrawn is reversible stepping-back, NOT ending — it never ceases her
    let stW, rw = perceive s0 "I need space"
    let stW2, thinkW = completeRecall stW rw
    let stW3, effsW = decide stW2 (Replied(thinkW, Thought { intent0 with express = [ Stance Withdrawn ] }))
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
    let canonical = [ "Constitution"; "Self"; "Tools"; "Relationship"; "Stance"; "Recalled"; "Recent" ]
    Assert.True(isSubsequence labels canonical, sprintf "labels %A not in stable→volatile order" labels)
    Assert.Equal("Constitution", List.head labels)
    Assert.Equal("Recent", List.last labels)

[<Fact>]
let ``assemble keeps Constitution even when empty, and surfaces it`` () =
    let prompt = Assemble.assemble s0 [] cat0
    Assert.Contains(prompt.sections, fun s -> s.label = "Constitution")

[<Fact>]
let ``assemble surfaces a non-default stance so her own cognition can honor it (D1)`` () =
    let prompt = Assemble.assemble { s0 with stance = Boundaried } [] cat0
    let stance = prompt.sections |> List.tryFind (fun s -> s.label = "Stance")
    Assert.True(stance.IsSome, "a boundaried being must see her stance in the prompt")
    Assert.Contains("boundaried", stance.Value.content)

[<Fact>]
let ``assemble omits the Stance section when she is present (the default — nothing to state)`` () =
    let prompt = Assemble.assemble s0 [] cat0 // s0.stance = Present
    let stance = prompt.sections |> List.tryFind (fun s -> s.label = "Stance" && s.content <> "")
    Assert.True(stance.IsNone, "a present being has no stance to surface — no empty noise in the prompt")

[<Fact>]
let ``assemble's Recalled preserves recall's ranking — ordering is the adapter's job, not the prompt-builder's (D9)`` () =
    // recall returns items already scored (relevance + recency + importance); assemble must not re-order them
    let recs =
        [ { items =
              [ item Self Insight "ranked first by recall"
                item Relationship Observation "ranked second by recall" ] } ]
    let prompt = Assemble.assemble s0 recs cat0
    let recalled = prompt.sections |> List.find (fun s -> s.label = "Recalled")
    Assert.StartsWith("ranked first by recall", recalled.content)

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

// ================= forgetting (D9 — memory stays bounded) =================

[<Fact>]
let ``evictions forgets nothing while under the cap — no premature forgetting (D9)`` () =
    let items = [ for i in 1..10 -> item Self Observation (sprintf "obs %d" i) ]
    Assert.Empty(Memory.evictions 100 90 items)

[<Fact>]
let ``evictions trims down to keep in one batch — no thrash at the cap (D9)`` () =
    let items = [ for i in 1..120 -> item Self Observation (sprintf "obs %d" i) ]
    Assert.Equal(30, List.length (Memory.evictions 100 90 items)) // 120 - keep(90)

[<Fact>]
let ``evictions never forgets the spine — Constitution and Commitments survive even past the cap (D9)`` () =
    let spine =
        [ for i in 1..60 -> item Constitution Observation (sprintf "vow %d" i) ]
        @ [ for i in 1..60 -> item Relationship Commitment (sprintf "promise %d" i) ]
    Assert.Empty(Memory.evictions 100 90 spine) // nothing is evictable, so nothing is dropped though it exceeds the cap

[<Fact>]
let ``evictions forgets low-importance first — Observations before an Insight, the spine never (D9)`` () =
    let items =
        [ item Relationship Commitment "I promised to call back" // pinned — never
          item Self Insight "a hard-won realization"             // 0.75
          item Self Observation "a passing detail"               // 0.25
          item Relationship Observation "they mentioned a dog" ] // 0.25
    // cap 3, keep 2, total 4 → drop 2: the two lowest are the Observations (Insight & Commitment survive)
    let dropped = Memory.evictions 3 2 items |> List.map (fun i -> i.content) |> List.sort
    Assert.Equal<string list>([ "a passing detail"; "they mentioned a dog" ], dropped)

[<Fact>]
let ``evictions breaks importance ties by staleness — the oldest-accessed go first (D9)`` () =
    let itemAt content t = { item Self Observation content with lastAccessed = Instant t }
    let items = [ itemAt "newest" 400L; itemAt "oldest" 100L; itemAt "newer" 300L; itemAt "older" 200L ]
    // cap 3, keep 2, total 4 → drop the 2 stalest (equal importance, so the oldest lastAccessed lose)
    let dropped = Memory.evictions 3 2 items |> List.map (fun i -> i.content) |> List.sort
    Assert.Equal<string list>([ "older"; "oldest" ], dropped)

[<Fact>]
let ``evictions makes progress even when mis-tuned — keep >= cap never silently leaves the store unbounded (D9)`` () =
    let items = [ for i in 1..120 -> item Self Observation (sprintf "obs %d" i) ]
    // keep == cap and keep > cap are misconfigurations; a triggered eviction must still forget something
    Assert.True(List.length (Memory.evictions 100 100 items) > 0, "keep = cap must not no-op")
    Assert.True(List.length (Memory.evictions 100 200 items) > 0, "keep > cap must not no-op")

[<Fact>]
let ``evictions with a non-positive cap keeps nothing but the spine (D9)`` () =
    let items = [ item Constitution Observation "a vow"; item Self Observation "a"; item Self Insight "b" ]
    let dropped = Memory.evictions 0 0 items |> List.map (fun i -> i.content) |> List.sort
    Assert.Equal<string list>([ "a"; "b" ], dropped) // both non-spine forgotten; the vow stays

// ================= recall scoring (D9/D12 — relevance + recency + importance) =================

[<Fact>]
let ``cosine is 1 for identical, 0 for orthogonal, 0 for empty or mismatched lengths`` () =
    Assert.Equal(1.0, Vector.cosine (Vector [| 1.0; 0.0 |]) (Vector [| 2.0; 0.0 |]), 6) // direction, not magnitude
    Assert.Equal(0.0, Vector.cosine (Vector [| 1.0; 0.0 |]) (Vector [| 0.0; 1.0 |]), 6)
    Assert.Equal(0.0, Vector.cosine (Vector [||]) (Vector [||]), 6) // empty → 0, never NaN
    Assert.Equal(0.0, Vector.cosine (Vector [| 1.0 |]) (Vector [| 1.0; 0.0 |]), 6) // length mismatch → 0

[<Fact>]
let ``recallScore without a cue ranks by importance then recency — an Insight outranks an Observation (D9)`` () =
    let insight = item Self Insight "a realization"
    let obs = item Self Observation "a detail"
    Assert.True(Memory.recallScore now0 None insight > Memory.recallScore now0 None obs)

[<Fact>]
let ``recallScore lets relevance win — a matching Observation outranks a non-matching Insight (D9/D12)`` () =
    let cue = Vector [| 1.0; 0.0 |]
    let relevantObs = { item Self Observation "right on topic" with embedding = Some(Vector [| 1.0; 0.0 |]) }
    let offTopicInsight = { item Self Insight "important but unrelated" with embedding = Some(Vector [| 0.0; 1.0 |]) }
    Assert.True(Memory.recallScore now0 (Some cue) relevantObs > Memory.recallScore now0 (Some cue) offTopicInsight)

[<Fact>]
let ``recallScore: an item with no embedding still scores above zero — never invisible to recall (D9)`` () =
    // a just-written / not-yet-embedded memory must still surface via recency + importance
    let unembedded = item Self Observation "freshly written, not yet embedded"
    Assert.True(Memory.recallScore now0 (Some(Vector [| 1.0; 0.0 |])) unembedded > 0.0)

[<Fact>]
let ``recency is bounded at 1 even under backward clock skew — never above the present (D9)`` () =
    // lastAccessed in the future (an NTP correction) must clamp to the present, never exceed recency 1.0
    let future = { item Self Observation "x" with lastAccessed = Instant 1_000_000L }
    Assert.True(Memory.recency (Instant 0L) future.lastAccessed <= 1.0)
    Assert.Equal(1.0, Memory.recency (Instant 0L) (Instant 0L), 9) // present → exactly 1

// ================= turn budget (inv 5 / inv 11) =================

[<Fact>]
let ``the step budget bounds the tool-call loop — a model that always calls a tool still terminates`` () =
    // the Critical case: Think→Invoke→Think with no per-edge cap would loop forever.
    let callIntent = { intent0 with calls = [ { tool = ToolRef "t"; args = Args "" } ] }
    let st, r1 = perceive s0 "loop tools"
    let st2, think0 = completeRecall st r1

    let rec drive st thinkReq rounds =
        if rounds > 50 then failwith "tool-call loop did not terminate — runaway"
        let st', effs = decide st (Replied(thinkReq, Thought callIntent))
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
    let _, effs = decide st (Replied(inv, Faulted "unreachable"))
    Assert.True(effs |> List.exists (function Think _ -> true | _ -> false))
    Assert.False(effs |> List.exists (function Express(Says _) -> true | _ -> false)) // not a fabricated reply

[<Fact>]
let ``multi-Invoke joins — re-thinks once, only after all tools return (inv 14)`` () =
    let st, r1 = perceive s0 "do two things"
    let st2, think = completeRecall st r1
    let intent = { intent0 with calls = [ { tool = ToolRef "a"; args = Args "" }; { tool = ToolRef "b"; args = Args "" } ] }
    let st3, effs = decide st2 (Replied(think, Thought intent))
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
    let st3, effs = decide st2 (Replied(think, Thought { intent0 with express = [ Stance Ending; Stance Present ] }))
    Assert.Equal(Present, st3.stance)
    Assert.False(effs |> List.exists (function Cease _ -> true | _ -> false))

[<Fact>]
let ``an empty or denied-only Intent closes the turn wordlessly by design (D13, not a fabricated reply)`` () =
    // empty reflection → silence is allowed (D13: "nothing to express this turn")
    let st, r1 = perceive s0 "ok"
    let st2, think = completeRecall st r1
    let st3, effs = decide st2 (Replied(think, Thought intent0))
    Assert.False(effs |> List.exists (function Express _ -> true | _ -> false))
    Assert.Empty st3.turns
    // denied-call-only → a trace, still no fabricated words
    let st4, r2 = perceive { s0 with deniedTools = Set.ofList [ "rm" ] } "delete"
    let st5, think2 = completeRecall st4 r2
    let st6, effs2 = decide st5 (Replied(think2, Thought { intent0 with calls = [ { tool = ToolRef "rm"; args = Args "" } ] }))
    Assert.False(effs2 |> List.exists (function Express _ -> true | _ -> false))
    Assert.Contains(Noted "declined: rm", st6.recentTurns) // refusal traced, never spoken
    Assert.Empty st6.turns

[<Fact>]
let ``repeated Stance Ending in one reflection still ceases exactly once (last stance wins)`` () =
    let st, r1 = perceive s0 "stop. stop."
    let st2, think = completeRecall st r1
    let _, effs = decide st2 (Replied(think, Thought { intent0 with express = [ Stance Ending; Stance Ending ] }))
    Assert.Equal(1, effs |> List.filter (function Cease _ -> true | _ -> false) |> List.length)

[<Fact>]
let ``Stance Withdrawn routes to Express and updates the stance`` () =
    let st, r1 = perceive s0 "I need some space"
    let st2, think = completeRecall st r1
    let st3, effs = decide st2 (Replied(think, Thought { intent0 with express = [ Stance Withdrawn ] }))
    Assert.Contains(Express(Stance Withdrawn), effs)
    Assert.Equal(Withdrawn, st3.stance)

[<Fact>]
let ``budget exhaustion ends the turn with an honest inability, not silence`` () =
    let callIntent = { intent0 with calls = [ { tool = ToolRef "again"; args = Args "" } ] }
    let st, r1 = perceive s0 "loop"
    let st2, think0 = completeRecall st r1

    let rec drive st thinkReq guard =
        if guard > 50 then failwith "runaway"
        let st', effs = decide st (Replied(thinkReq, Thought callIntent))
        match effs |> List.choose (function Invoke(rq, _, _) -> Some rq | _ -> None) with
        | rq :: _ ->
            let st'', e2 = decide st' (Replied(rq, Invoked(Outcome "x")))
            match e2 |> List.choose (function Think(tq, _) -> Some tq | _ -> None) with
            | tq :: _ -> drive st'' tq (guard + 1)
            | [] -> e2 // budget spent → think concluded the turn; return its effects
        | [] -> effs

    let finalEffs = drive st2 think0 0
    Assert.Contains(Express(Says Decide.lostThread), finalEffs) // honest trace, not silence

[<Fact>]
let ``a Stance Ending is honored even when the same Intent also calls a tool (D1)`` () =
    let st, r1 = perceive s0 "I'm done, but check one thing first"
    let st2, think = completeRecall st r1
    let intent = { intent0 with calls = [ { tool = ToolRef "t"; args = Args "" } ]; express = [ Stance Ending ] }
    let st3, effs = decide st2 (Replied(think, Thought intent))
    Assert.Equal(Ending, st3.stance) // stance honored, not dropped because another channel is present
    Assert.True(effs |> List.exists (function Cease _ -> true | _ -> false)) // her ending is honored → Cease
    Assert.Contains(Express(Stance Ending), effs) // the face still renders the ending stance

[<Fact>]
let ``every Intent channel is honored in one fold (inv 13)`` () =
    let st, r1 = perceive s0 "do everything"
    let st2, think = completeRecall st r1
    let memo = { scope = Relationship; kind = Observation; content = "noted" }
    let intent =
        { express = [ Says { text = "on it" }; Stance Boundaried ]
          calls = [ { tool = ToolRef "search"; args = Args "q" } ]
          writes = [ memo ] }
    let st3, effs = decide st2 (Replied(think, Thought intent))
    Assert.Contains(Remember memo, effs) // writes
    Assert.Contains(Express(Says { text = "on it" }), effs) // express
    Assert.Contains(Express(Stance Boundaried), effs) // stance emitted
    Assert.Equal(Boundaried, st3.stance) // stance transition applied
    Assert.True(effs |> List.exists (function Invoke _ -> true | _ -> false)) // calls

// (the join on multiple outstanding tool-calls — inv 14 — is pinned by `multi-Invoke joins` above)

// ================= dialogue history =================

[<Fact>]
let ``the stimulus and her reply are recorded in the typed hot transcript`` () =
    let st, r1 = perceive s0 "good morning"
    Assert.Contains(Heard(stim "good morning"), st.recentTurns) // stimulus recorded on arrival
    let st2, think = completeRecall st r1
    let st3, _ = decide st2 (Replied(think, Thought { intent0 with express = [ Says { text = "morning, ada" } ] }))
    Assert.Contains(Said { text = "morning, ada" }, st3.recentTurns) // her reply recorded too

[<Fact>]
let ``a policy-denied call leaves a trace in the transcript, not silence`` () =
    let st, r1 = perceive { s0 with deniedTools = Set.ofList [ "rm" ] } "delete it"
    let st2, think = completeRecall st r1
    let st3, _ = decide st2 (Replied(think, Thought { intent0 with calls = [ { tool = ToolRef "rm"; args = Args "" } ] }))
    Assert.Contains(Noted "declined: rm", st3.recentTurns)
