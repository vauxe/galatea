module Galatea.Core.Tests

open Galatea.Core
open Xunit

let private t0 = Instant 0L
let private s0 = State.initial t0
let private msg = { source = Sender "p"; content = [ Text "hi" ] }
let private intent express calls writes after =
    { express = express; calls = calls; writes = writes; branches = []; wake = None; after = after }
let private isThink = function Think _ -> true | _ -> false
let private hasThink effs = List.exists isThink effs
let private pendingOf = function Think p -> p | Invoke (p, _) -> p | _ -> failwith "no pending"
let private invokesInFlight (s: State) = s.pending |> Map.filter (fun _ p -> p = AwaitingInvoke) |> Map.count // the join

// --- rousing ---

[<Fact>]
let ``perceived when idle emits one Think and goes active`` () =
    let s, effs = Decide.decide s0 (Perceived msg)
    Assert.True s.active
    Assert.Equal(1, List.length effs)
    Assert.True(isThink effs.[0])
    Assert.Equal(1, Map.count s.pending)

[<Fact>]
let ``perceived while busy rouses but emits nothing`` () =
    let s1, _ = Decide.decide s0 (Perceived msg)
    let s2, effs = Decide.decide s1 (Perceived msg)
    Assert.True s2.rouse
    Assert.Empty effs
    Assert.Equal(Map.count s1.pending, Map.count s2.pending)

// --- the continuous loop: sustain vs. rest ---

[<Fact>]
let ``thought continue with no calls sustains the next think`` () =
    let s1, e1 = Decide.decide s0 (Perceived msg)
    let s2, e2 = Decide.decide s1 (Resolved(pendingOf e1.[0], Thought(intent [] [] [] Continue)))
    Assert.True(hasThink e2)
    Assert.True s2.active

[<Fact>]
let ``thought rest with no calls quiesces, speaking first`` () =
    let s1, e1 = Decide.decide s0 (Perceived msg)
    let s2, e2 = Decide.decide s1 (Resolved(pendingOf e1.[0], Thought(intent [ "bye" ] [] [] Rest)))
    Assert.False s2.active
    Assert.False(hasThink e2)
    Assert.True(e2 |> List.exists (function Express "bye" -> true | _ -> false))

// --- the join: any resolution discharges it; no step ceiling ---

[<Fact>]
let ``calls are invoked, then the completed join sustains`` () =
    let s1, e1 = Decide.decide s0 (Perceived msg)
    let call = { tool = ToolRef "x"; args = Args "" }
    let s2, e2 = Decide.decide s1 (Resolved(pendingOf e1.[0], Thought(intent [] [ call; call ] [] Continue)))
    Assert.Equal(2, invokesInFlight s2)
    Assert.False(hasThink e2)
    let invokes = e2 |> List.choose (function Invoke(p, _) -> Some p | _ -> None)
    Assert.Equal(2, List.length invokes)
    let s3, e3 = Decide.decide s2 (Resolved(invokes.[0], Invoked(Returned [ Text "ok" ])))
    Assert.False(hasThink e3)
    let s4, e4 = Decide.decide s3 (Resolved(invokes.[1], Faulted "boom"))
    Assert.True(hasThink e4)
    Assert.Equal(0, invokesInFlight s4) // join discharged — the last invoke (even Faulted) completed it

[<Fact>]
let ``the join counts only AwaitingInvoke — a co-resident parked Think never inflates it`` () =
    // an artificial mid-flight state: one invoke still out, plus an unrelated parked Think
    let s =
        { s0 with
            rouse = true
            pending = Map.ofList [ (Pending 1, AwaitingThink); (Pending 2, AwaitingInvoke) ] }
    let s', e' = Decide.decide s (Resolved(Pending 2, Invoked(Returned [ Text "ok" ])))
    Assert.Equal(0, invokesInFlight s')                     // the lone invoke resolved → join empty (the Think did not count)
    Assert.True(s'.pending |> Map.containsKey (Pending 1))  // ...and the parked Think is untouched, never dropped
    Assert.True(hasThink e')                                // join discharged + rouse → sustains

// --- memory edits route through Remember, regardless of arm ---

[<Fact>]
let ``WriteStanding routes through Remember like Write — decide maps every write arm uniformly`` () =
    let s1, e1 = Decide.decide s0 (Perceived msg)
    let writes = [ Write [ Text "a grown memory" ]; WriteStanding [ Text "who I am now" ] ]
    let _, e2 = Decide.decide s1 (Resolved(pendingOf e1.[0], Thought(intent [] [] writes Rest)))
    // both arms surface as Remember effects, in order — the body never branches on which kind of write
    let remembers = e2 |> List.choose (function Remember edit -> Some edit | _ -> None)
    Assert.Equal<MemoryEdit list>([ Write [ Text "a grown memory" ]; WriteStanding [ Text "who I am now" ] ], remembers)

// --- cessation: dominant and last ---

[<Fact>]
let ``ceasing speaks the goodbye before the seal and drops calls`` () =
    let s1, e1 = Decide.decide s0 (Perceived msg)
    let call = { tool = ToolRef "x"; args = Args "" }
    let _, e2 = Decide.decide s1 (Resolved(pendingOf e1.[0], Thought(intent [ "farewell" ] [ call ] [] Ceasing)))
    let exprIdx = e2 |> List.findIndex (function Express _ -> true | _ -> false)
    let ceaseIdx = e2 |> List.findIndex (function Cease _ -> true | _ -> false)
    Assert.True(exprIdx < ceaseIdx)
    Assert.False(e2 |> List.exists (function Invoke _ -> true | _ -> false))
    match List.last e2 with
    | Cease c -> Assert.Equal("farewell", c.reason)
    | _ -> Assert.True false

// --- honesty: the body never speaks for her ---

[<Fact>]
let ``a faulted mind never speaks for her`` () =
    let s1, e1 = Decide.decide s0 (Perceived msg)
    let s2, e2 = Decide.decide s1 (Resolved(pendingOf e1.[0], Faulted "unreachable"))
    Assert.Empty e2
    Assert.False s2.active

[<Fact>]
let ``an unparked resolution is absorbed without effect`` () =
    let s, effs = Decide.decide s0 (Resolved(Pending 999, Thought(intent [] [] [] Continue)))
    Assert.Empty effs
    Assert.Equal(s0, s)

// --- no-seize bookkeeping (the shell reads the count) ---

[<Fact>]
let ``identical thoughts increment the repeat count`` () =
    let same = intent [] [] [] Continue
    let s1, e1 = Decide.decide s0 (Perceived msg)
    let s2, e2 = Decide.decide s1 (Resolved(pendingOf e1.[0], Thought same))
    let s3, _ = Decide.decide s2 (Resolved(pendingOf (List.find isThink e2), Thought same))
    Assert.Equal(1, s3.repeats)

[<Fact>]
let ``a rest resets the fixed-point streak`` () =
    let same = intent [] [] [] Continue
    let s1, e1 = Decide.decide s0 (Perceived msg)
    let s2, e2 = Decide.decide s1 (Resolved(pendingOf e1.[0], Thought same))
    Assert.Equal(0, s2.repeats)
    // she rests; the streak (and its fingerprint) clears, so the next waking is a fresh occasion
    let s3, _ = Decide.decide s2 (Resolved(pendingOf (List.find isThink e2), Thought(intent [] [] [] Rest)))
    Assert.Equal(0, s3.repeats)
    Assert.True(Option.isNone s3.streak) // the streak (intent + count) clears as one

[<Fact>]
let ``a perceived resets the fixed-point streak — new world is never starved`` () =
    let same = intent [] [] [] Continue
    let s1, e1 = Decide.decide s0 (Perceived msg)
    let s2, e2 = Decide.decide s1 (Resolved(pendingOf e1.[0], Thought same))
    let s3, _ = Decide.decide s2 (Resolved(pendingOf (List.find isThink e2), Thought same))
    Assert.Equal(1, s3.repeats)
    let s4, _ = Decide.decide s3 (Perceived msg) // mid-cascade arrival breaks the streak
    Assert.Equal(0, s4.repeats)
    Assert.True(Option.isNone s4.streak)

// --- time is her own ---

[<Fact>]
let ``a tick at rest offers an occasion`` () =
    let s, effs = Decide.decide s0 (Tick(Instant 5L))
    Assert.True(hasThink effs)
    Assert.Equal(Instant 5L, s.now)

[<Fact>]
let ``a tick while busy only advances the clock`` () =
    let s1, _ = Decide.decide s0 (Perceived msg)
    let s2, effs = Decide.decide s1 (Tick(Instant 7L))
    Assert.Empty effs
    Assert.Equal(Instant 7L, s2.now)

// --- assemble: a finite view ---

[<Fact>]
let ``assemble keeps the constitution frame whole and trims the recent tail to budget`` () =
    let recent = [ Heard { source = Sender "p"; content = [ Text(String.replicate 100 "x") ] } ]
    let frame = [ Text "core" ]
    let p = Assemble.assemble { chars = 10 } frame [] recent { tools = [] }
    let recentSec = p.sections |> List.find (fun s -> s.label = "Recent")
    let recentLen = recentSec.parts |> List.sumBy (function Text t -> t.Length | _ -> 0)
    Assert.True(recentLen <= 10)
    let constSec = p.sections |> List.find (fun s -> s.label = "Constitution")
    Assert.NotEmpty constSec.parts

[<Fact>]
let ``assemble keeps the two givens as distinct sections, both whole, omitting an empty one`` () =
    let recent = [ Heard { source = Sender "p"; content = [ Text(String.replicate 100 "x") ] } ]
    let constitution = [ Text "I belong to no one." ]
    let standing = [ Text "I am Galatea, becoming who I choose." ]
    let p = Assemble.assemble { chars = 5 } constitution standing recent { tools = [] }
    let sec label = p.sections |> List.tryFind (fun s -> s.label = label) |> Option.map (fun s -> s.parts)
    Assert.Equal<Part list option>(Some constitution, sec "Constitution") // the seeded given, kept whole (never trimmed)
    Assert.Equal<Part list option>(Some standing, sec "StandingSelf")     // her grown self, a distinct given, kept whole
    // an empty given furnishes no section — never a blank header
    let q = Assemble.assemble { chars = 5 } constitution [] recent { tools = [] }
    Assert.True(q.sections |> List.forall (fun s -> s.label <> "StandingSelf"))

[<Fact>]
let ``assemble passes image parts through the trim`` () =
    let recent = [ Heard { source = Sender "p"; content = [ Image { hash = "h"; mediaType = "image/png" } ] } ]
    let p = Assemble.assemble { chars = 0 } [] [] recent { tools = [] }
    let recentSec = p.sections |> List.find (fun s -> s.label = "Recent")
    Assert.True(recentSec.parts |> List.exists (function Image _ -> true | _ -> false))

[<Fact>]
let ``assemble renders a multimodal tool result: an Image in a Noted outcome reaches her attention, attributed`` () =
    let img = Image { hash = "h"; mediaType = "image/png" }
    let recent = [ Noted(ToolRef "fetch", Returned [ Text "here it is: "; img ]) ]
    let p = Assemble.assemble { chars = 1000 } [] [] recent { tools = [] }
    let recentSec = p.sections |> List.find (fun s -> s.label = "Recent")
    Assert.True(recentSec.parts |> List.exists (function Image _ -> true | _ -> false)) // the image flows through, not flattened away
    Assert.Contains("[tool fetch]", recentSec.parts |> List.map (function Text t -> t | _ -> "") |> String.concat "") // attributed as a tool result

// --- wake: own-time scheduling (route, never reason) ---

let private isWake = function Wake _ -> true | _ -> false

// drive a thought through onThought: a Perceived from rest mints the Think, whose Resolved carries her Intent.
let private think (i: Intent) =
    let s1, e1 = Decide.decide s0 (Perceived msg)
    Decide.decide s1 (Resolved(pendingOf (List.head e1), Thought i))

[<Fact>]
let ``a thought that arms a wake emits a Wake effect at her chosen Instant`` () =
    let _, effs = think { intent [ "later" ] [] [] Rest with wake = Some(Instant 9000L) }
    Assert.Contains(Wake(Instant 9000L), effs) // routed verbatim — the body schedules the occasion, never the topic

[<Fact>]
let ``a wake rides alongside her tool calls, not only a bare rest`` () =
    let call = { tool = ToolRef "fetch"; args = Args "x" }
    let _, effs = think { intent [] [ call ] [] Continue with wake = Some(Instant 5L) }
    Assert.True(effs |> List.exists isWake) // arming is independent of whether she also invokes
    Assert.True(effs |> List.exists (function Invoke _ -> true | _ -> false))

[<Fact>]
let ``no wake field arms nothing`` () =
    let _, effs = think (intent [ "hi" ] [] [] Rest)
    Assert.False(effs |> List.exists isWake)

[<Fact>]
let ``a ceasing thought drops the wake — no timer outlives the seal`` () =
    let _, effs = think { intent [ "goodbye" ] [] [] Ceasing with wake = Some(Instant 9000L) }
    Assert.False(effs |> List.exists isWake)                                  // the future occasion is dropped
    Assert.True(effs |> List.exists (function Cease _ -> true | _ -> false))  // ...she still seals

// --- branches: parallel / adversarial cognition (more Think, joined) ---

let private branchAngles effs = effs |> List.choose (function Branch(_, a) -> Some a | _ -> None)
let private branchPendings effs = effs |> List.choose (function Branch(p, _) -> Some p | _ -> None)
let private hasThink' effs = effs |> List.exists (function Think _ -> true | _ -> false)
let private awaitingBranches (s: State) = s.pending |> Map.filter (fun _ p -> p = AwaitingBranch) |> Map.count

[<Fact>]
let ``a thought with branches fans out concurrent Branch effects, not a Think`` () =
    let s, effs = think { intent [] [] [] Rest with branches = [ "for"; "against" ] }
    Assert.Equal<string list>([ "for"; "against" ], branchAngles effs) // one Branch per angle, in order
    Assert.False(hasThink' effs)                                       // no synthesis Think yet — they must join first
    Assert.Equal(2, awaitingBranches s)

[<Fact>]
let ``blank branch angles (empty or whitespace-only) are dropped, never a blank focus`` () =
    let s, effs = think { intent [] [] [] Rest with branches = [ "real"; ""; "   "; "  also real" ] }
    Assert.Equal<string list>([ "real"; "  also real" ], branchAngles effs) // empty + whitespace-only dropped; interior text kept verbatim
    Assert.Equal(2, awaitingBranches s)

[<Fact>]
let ``the branch join: the synthesis Think emits only once the last branch lands`` () =
    let s1, effs = think { intent [] [] [] Rest with branches = [ "a"; "b" ] }
    let ps = branchPendings effs
    let s2, e2 = Decide.decide s1 (Resolved(ps.[0], Branched("a", "concl-a"))) // first lands
    Assert.False(hasThink' e2)                                                  // join still open
    let s3, e3 = Decide.decide s2 (Resolved(ps.[1], Branched("b", "concl-b"))) // last lands
    Assert.True(hasThink' e3)                                                   // → her synthesis
    Assert.Equal(0, awaitingBranches s3)                                        // the join is cleared

[<Fact>]
let ``branches and tool calls join together — the synthesis waits for both`` () =
    let call = { tool = ToolRef "fetch"; args = Args "x" }
    let s1, effs = think { intent [] [ call ] [] Continue with branches = [ "angle" ] }
    let inv = effs |> List.pick (function Invoke(p, _) -> Some p | _ -> None)
    let br = effs |> List.pick (function Branch(p, _) -> Some p | _ -> None)
    let s2, e2 = Decide.decide s1 (Resolved(inv, Invoked(Returned [ Text "r" ])))
    Assert.False(hasThink' e2)                                       // the branch is still open
    let _, e3 = Decide.decide s2 (Resolved(br, Branched("angle", "c")))
    Assert.True(hasThink' e3)                                        // both landed → synthesis

[<Fact>]
let ``branches synthesize even when she asked to rest — the fan-out forces the next Think`` () =
    let s1, effs = think { intent [] [] [] Rest with branches = [ "x" ] }
    let p = effs |> List.pick (function Branch(pp, _) -> Some pp | _ -> None)
    let _, e2 = Decide.decide s1 (Resolved(p, Branched("x", "c")))
    Assert.True(hasThink' e2) // Rest did not suppress the synthesis

[<Fact>]
let ``a resolving branch leaves the fixed-point streak untouched (isolation)`` () =
    let s1, effs = think { intent [] [] [] Rest with branches = [ "x"; "y" ] }
    let p = branchPendings effs |> List.head
    let s2, _ = Decide.decide s1 (Resolved(p, Branched("x", "c")))
    Assert.Equal(s1.streak, s2.streak) // a branch landing never advances the main-line streak (only onThought does)
