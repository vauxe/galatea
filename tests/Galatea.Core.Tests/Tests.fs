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

// ================= totality / Req discipline =================

[<Fact>]
let ``Perceived opens exactly one parked Recall — no Req leak`` () =
    let st, req = perceive s0 "hello"
    Assert.Equal(1, Map.count st.pending)
    Assert.Equal(Some(AwaitingRecall 1), Map.tryFind (let (Req n) = req in n) st.pending)
    Assert.Equal(1, st.perceivedCounter)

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
let ``Tick is pure grading — advances now, decays salience, emits nothing`` () =
    let st = { s0 with salience = 1.0 }
    let st', effs = decide st (Arrived(Tick(Instant 42L)))
    Assert.Empty effs
    Assert.Equal(Instant 42L, st'.now)
    Assert.True(st'.salience < 1.0)

[<Fact>]
let ``decide is total over a sweep of events — never throws`` () =
    let events =
        [ Arrived(Tick(Instant 1L))
          Arrived(Perceived(stim "a"))
          Replied(Req 1, Recalled emptyRec)
          Replied(Req 7, Thought refl0)
          Replied(Req 3, Faulted Timeout)
          Replied(Req 2, Invoked(Outcome "x")) ]
    // fold them through; the point is it produces a result for every (State, Event)
    let final = events |> List.fold (fun st e -> fst (decide st e)) s0
    Assert.True(Map.count final.pending >= 0)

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

// ================= cessation entry (D1) =================

[<Fact>]
let ``Stance ending enters the Pending safeguard and schedules a re-confirm`` () =
    let st, r1 = perceive s0 "I want to stop"
    let st2, think = completeRecall st r1
    let refl = { refl0 with express = [ Stance Ending ] }
    let st3, effs = decide st2 (Replied(think, Thought refl))
    Assert.Equal(Ending, st3.stance)
    Assert.True(match st3.cessation with Pending _ -> true | _ -> false)
    Assert.True(effs |> List.exists (function Schedule _ -> true | _ -> false))
    // no Cease yet — she keeps functioning (reversible)
    Assert.False(effs |> List.exists (function Cease _ -> true | _ -> false))

// ================= assemble (D10) =================

let rec private isSubsequence small big =
    match small, big with
    | [], _ -> true
    | _, [] -> false
    | x :: xs, y :: ys -> if x = y then isSubsequence xs ys else isSubsequence small ys

[<Fact>]
let ``assemble orders sections stable to volatile — Constitution first, Recent last`` () =
    let st = { s0 with currentStimulus = Some(stim "where do things stand?") }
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
