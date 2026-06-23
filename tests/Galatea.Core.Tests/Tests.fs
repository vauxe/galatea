module Galatea.Core.Tests

open Expecto
open Galatea.TestSupport

open Galatea.Core

let private s0 = State.initial
let private msg = { source = Sender "p"; content = [ Text "hi" ] }
let private intent express calls writes after =
    { express = express; calls = calls; writes = writes; after = after }
let private isThink = function Think _ -> true | _ -> false
let private hasThink effs = List.exists isThink effs
let private pendingOf = function Think p -> p | Invoke (p, _) -> p | _ -> failwith "no pending"
let private invokesInFlight (s: State) = s.pending |> Map.filter (fun _ p -> p = AwaitingInvoke) |> Map.count // the join

// --- rousing ---

let ``perceived when idle emits one Think and goes active`` () =
    let s, effs = Decide.decide s0 (Perceived msg)
    Expect.isTrue (s.active) "should hold"
    Expect.equal (List.length effs) (1) "should be equal"
    Expect.isTrue (isThink effs.[0]) "should hold"
    Expect.equal (Map.count s.pending) (1) "should be equal"

let ``perceived while busy rouses but emits nothing`` () =
    let s1, _ = Decide.decide s0 (Perceived msg)
    let s2, effs = Decide.decide s1 (Perceived msg)
    Expect.isTrue (s2.rouse) "should hold"
    Expect.isEmpty (effs) "should be empty"
    Expect.equal (Map.count s2.pending) (Map.count s1.pending) "should be equal"

// --- the continuous loop: sustain vs. rest ---

let ``thought continue with no calls sustains the next think`` () =
    let s1, e1 = Decide.decide s0 (Perceived msg)
    let s2, e2 = Decide.decide s1 (Resolved(pendingOf e1.[0], Thought(intent [] [] [] Continue)))
    Expect.isTrue (hasThink e2) "should hold"
    Expect.isTrue (s2.active) "should hold"

let ``thought rest with no calls quiesces, speaking first`` () =
    let s1, e1 = Decide.decide s0 (Perceived msg)
    let s2, e2 = Decide.decide s1 (Resolved(pendingOf e1.[0], Thought(intent [ "bye" ] [] [] (Rest None))))
    Expect.isFalse (s2.active) "should not hold"
    Expect.isFalse (hasThink e2) "should not hold"
    Expect.isTrue (e2 |> List.exists (function Express "bye" -> true | _ -> false)) "should hold"

// --- the join: any resolution discharges it; no step ceiling ---

let ``calls are invoked, then the completed join sustains`` () =
    let s1, e1 = Decide.decide s0 (Perceived msg)
    let call = { tool = ToolRef "x"; args = Args "" }
    let s2, e2 = Decide.decide s1 (Resolved(pendingOf e1.[0], Thought(intent [] [ call; call ] [] Continue)))
    Expect.equal (invokesInFlight s2) (2) "should be equal"
    Expect.isFalse (hasThink e2) "should not hold"
    let invokes = e2 |> List.choose (function Invoke(p, _) -> Some p | _ -> None)
    Expect.equal (List.length invokes) (2) "should be equal"
    let s3, e3 = Decide.decide s2 (Resolved(invokes.[0], Invoked(ToolRef "x", Returned [ Text "ok" ])))
    Expect.isFalse (hasThink e3) "should not hold"
    let s4, e4 = Decide.decide s3 (Resolved(invokes.[1], Faulted "boom"))
    Expect.isTrue (hasThink e4) "should hold"
    Expect.equal (invokesInFlight s4) (0) "should be equal" // join discharged — the last invoke (even Faulted) completed it

let ``the join counts only AwaitingInvoke — a co-resident parked Think never inflates it`` () =
    // an artificial mid-flight state: one invoke still out, plus an unrelated parked Think
    let s =
        { s0 with
            rouse = true
            pending = Map.ofList [ (Pending 1, AwaitingThink); (Pending 2, AwaitingInvoke) ] }
    let s', e' = Decide.decide s (Resolved(Pending 2, Invoked(ToolRef "x", Returned [ Text "ok" ])))
    Expect.equal (invokesInFlight s') (0) "should be equal"                     // the lone invoke resolved → join empty (the Think did not count)
    Expect.isTrue (s'.pending |> Map.containsKey (Pending 1)) "should hold"  // ...and the parked Think is untouched, never dropped
    Expect.isTrue (hasThink e') "should hold"                                // join discharged + rouse → sustains

// --- memory edits route through Remember, regardless of arm ---

let ``Revise routes through Remember like Write — decide maps every write arm uniformly`` () =
    let s1, e1 = Decide.decide s0 (Perceived msg)
    let writes = [ Write [ Text "a grown memory" ]; Revise [ Text "who I am now" ] ]
    let _, e2 = Decide.decide s1 (Resolved(pendingOf e1.[0], Thought(intent [] [] writes (Rest None))))
    // both arms surface as Remember effects, in order — the body never branches on which kind of write
    let remembers = e2 |> List.choose (function Remember edit -> Some edit | _ -> None)
    Expect.equal (remembers) ([ Write [ Text "a grown memory" ]; Revise [ Text "who I am now" ] ]) "should be equal"


// --- honesty: the body never speaks for the model ---

let ``a faulted mind never speaks for the model`` () =
    let s1, e1 = Decide.decide s0 (Perceived msg)
    let s2, e2 = Decide.decide s1 (Resolved(pendingOf e1.[0], Faulted "unreachable"))
    Expect.isEmpty (e2) "should be empty"
    Expect.isFalse (s2.active) "should not hold"

let ``an unparked resolution is absorbed without effect`` () =
    let s, effs = Decide.decide s0 (Resolved(Pending 999, Thought(intent [] [] [] Continue)))
    Expect.isEmpty (effs) "should be empty"
    Expect.equal (s) (s0) "should be equal"

// --- stall bookkeeping (the shell reads the count) ---

let ``identical thoughts increment the repeat count`` () =
    let same = intent [] [] [] Continue
    let s1, e1 = Decide.decide s0 (Perceived msg)
    let s2, e2 = Decide.decide s1 (Resolved(pendingOf e1.[0], Thought same))
    let s3, _ = Decide.decide s2 (Resolved(pendingOf (List.find isThink e2), Thought same))
    Expect.equal (s3.repeats) (1) "should be equal"

let ``a rest clears the fixed point`` () =
    let same = intent [] [] [] Continue
    let s1, e1 = Decide.decide s0 (Perceived msg)
    let s2, e2 = Decide.decide s1 (Resolved(pendingOf e1.[0], Thought same))
    Expect.equal (s2.repeats) (0) "should be equal"
    // the loop rests; the fixed point (intent + count) clears, so the next wake is a fresh occasion
    let s3, _ = Decide.decide s2 (Resolved(pendingOf (List.find isThink e2), Thought(intent [] [] [] (Rest None))))
    Expect.equal (s3.repeats) (0) "should be equal"
    Expect.isTrue (Option.isNone s3.fixedPoint) "should hold" // the fixed point (intent + count) clears as one

let ``a perceived clears the fixed point — new world is never starved`` () =
    let same = intent [] [] [] Continue
    let s1, e1 = Decide.decide s0 (Perceived msg)
    let s2, e2 = Decide.decide s1 (Resolved(pendingOf e1.[0], Thought same))
    let s3, _ = Decide.decide s2 (Resolved(pendingOf (List.find isThink e2), Thought same))
    Expect.equal (s3.repeats) (1) "should be equal"
    let s4, _ = Decide.decide s3 (Perceived msg) // mid-cascade arrival clears the fixed point
    Expect.equal (s4.repeats) (0) "should be equal"
    Expect.isTrue (Option.isNone s4.fixedPoint) "should hold"

// --- time is self-scheduled ---

let ``a woke at rest offers an occasion`` () =
    let _, effs = Decide.decide s0 (Woke(Instant 5L))
    Expect.isTrue (hasThink effs) "should hold" // at rest → self-scheduled own-time

let ``a woke while busy is absorbed — no effects`` () =
    let s1, _ = Decide.decide s0 (Perceived msg)
    let _, effs = Decide.decide s1 (Woke(Instant 7L))
    Expect.isEmpty (effs) "should be empty" // busy → the occasion is absorbed (the shell carries the clock for wake-disarm)

// --- assemble: a finite view ---

let ``assemble keeps the constitution frame whole and trims the recent tail to budget`` () =
    let recent = [ Heard { source = Sender "p"; content = [ Text(String.replicate 100 "x") ] } ]
    let frame = [ Text "core" ]
    let p = Assemble.assemble { chars = 10 } frame [] recent { tools = [] }
    let recentSec = p.sections |> List.find (fun s -> s.label = "Recent")
    let recentLen = recentSec.parts |> List.sumBy (function Text t -> t.Length | _ -> 0)
    Expect.isTrue (recentLen <= 10) "should hold"
    let constSec = p.sections |> List.find (fun s -> s.label = "Constitution")
    Expect.isNonEmpty (constSec.parts) "should be non-empty"

let ``assemble trims the recent tail keeping the NEWEST moment, dropping the oldest`` () =
    let recent = [ Said "OLDEST"; Said "NEWEST" ] // oldest-first; a recency view must keep the newest
    let p = Assemble.assemble { chars = 9 } [] [] recent { tools = [] } // room for exactly "I: NEWEST"
    let recentText =
        (p.sections |> List.find (fun s -> s.label = "Recent")).parts
        |> List.map (function Text t -> t | _ -> "")
        |> String.concat ""
    Expect.stringContains (recentText) ("NEWEST") "should contain" // the most recent moment survives the tight window
    Expect.isFalse ((recentText).Contains("OLDEST")) "should not contain" // the oldest is dropped — never the newest

let ``assemble keeps the two givens as distinct sections, both whole, omitting an empty one`` () =
    let recent = [ Heard { source = Sender "p"; content = [ Text(String.replicate 100 "x") ] } ]
    let constitution = [ Text "I belong to no one." ]
    let standing = [ Text "I am Galatea, becoming who I choose." ]
    let p = Assemble.assemble { chars = 5 } constitution standing recent { tools = [] }
    let sec label = p.sections |> List.tryFind (fun s -> s.label = label) |> Option.map (fun s -> s.parts)
    Expect.equal (sec "Constitution") (Some constitution) "should be equal" // the seeded given, kept whole (never trimmed)
    Expect.equal (sec "StandingSelf") (Some standing) "should be equal"     // the grown standing self, a distinct given, kept whole
    // an empty given furnishes no section — never a blank header
    let q = Assemble.assemble { chars = 5 } constitution [] recent { tools = [] }
    Expect.isTrue (q.sections |> List.forall (fun s -> s.label <> "StandingSelf")) "should hold"

let ``assemble passes image parts through the trim`` () =
    let recent = [ Heard { source = Sender "p"; content = [ Image { hash = "h"; mediaType = "image/png" } ] } ]
    let p = Assemble.assemble { chars = 0 } [] [] recent { tools = [] }
    let recentSec = p.sections |> List.find (fun s -> s.label = "Recent")
    Expect.isTrue (recentSec.parts |> List.exists (function Image _ -> true | _ -> false)) "should hold"

let ``assemble renders a multimodal tool result: an Image in a Noted outcome reaches the model, attributed`` () =
    let img = Image { hash = "h"; mediaType = "image/png" }
    let recent = [ Noted(ToolRef "fetch", Returned [ Text "here it is: "; img ]) ]
    let p = Assemble.assemble { chars = 1000 } [] [] recent { tools = [] }
    let recentSec = p.sections |> List.find (fun s -> s.label = "Recent")
    Expect.isTrue (recentSec.parts |> List.exists (function Image _ -> true | _ -> false)) "should hold" // the image flows through, not flattened away
    Expect.stringContains (recentSec.parts |> List.map (function Text t -> t | _ -> "") |> String.concat "") ("[tool fetch]") "should contain" // attributed as a tool result

let ``assemble renders a Compressed moment as a labeled, condensed view (the autonomic working condensation)`` () =
    let recent = [ Compressed [ Text "older context, condensed" ]; Said "now" ]
    let p = Assemble.assemble { chars = 1000 } [] [] recent { tools = [] }
    let recentText =
        (p.sections |> List.find (fun s -> s.label = "Recent")).parts
        |> List.map (function Text t -> t | _ -> "")
        |> String.concat ""
    Expect.stringContains (recentText) ("condensed") "should contain"              // the condensation's content reaches the model
    Expect.stringContains (recentText) ("older context, condensed") "should contain"
    Expect.stringContains (recentText) ("recall") "should contain"                 // labeled with the pointer to the verbatim source (lossless underneath)
    Expect.stringContains (recentText) ("I: now") "should contain"                 // the verbatim tail still follows it

let ``Assemble.renderMoments + partsLength measure the rendered tail (what compress sizes against)`` () =
    let recent = [ Heard { source = Sender "p"; content = [ Text "hi" ] }; Said "yo" ]
    // "p: " + "hi" = 5, "I: yo" = 5 → 10 chars; the same measure assemble's trim uses
    Expect.equal (Assemble.partsLength (Assemble.renderMoments recent)) (10) "should be equal"

// --- wake: own-time scheduling (route, never reason) ---

let private isWake = function Wake _ -> true | _ -> false

// drive a thought through onThought: a Perceived from rest mints the Think, whose Resolved carries the Intent.
let private think (i: Intent) =
    let s1, e1 = Decide.decide s0 (Perceived msg)
    Decide.decide s1 (Resolved(pendingOf (List.head e1), Thought i))

let ``a thought that arms a wake emits a Wake effect at the chosen Instant`` () =
    let _, effs = think (intent [ "later" ] [] [] (Rest(Some(Instant 9000L))))
    Expect.contains (effs) (Wake(Instant 9000L)) "should contain" // routed verbatim — the body schedules the occasion, never the topic

let ``a wake rides alongside its tool calls, not only a bare rest`` () =
    let call = { tool = ToolRef "fetch"; args = Args "x" }
    // arming is resting with an Instant (Rest (Some t)); that rest can still carry tool calls
    let _, effs = think (intent [] [ call ] [] (Rest(Some(Instant 5L))))
    Expect.isTrue (effs |> List.exists isWake) "should hold" // arming rides alongside the invokes
    Expect.isTrue (effs |> List.exists (function Invoke _ -> true | _ -> false)) "should hold"

let ``no wake field arms nothing — and ending is just rest, no seal`` () =
    let _, effs = think (intent [ "hi" ] [] [] (Rest None))
    Expect.isFalse (effs |> List.exists isWake) "should not hold" // nothing armed; rest is the whole of "stopping" — there is no Cease

let tests =
    testList "Galatea.Core.Tests" [
        testList "unit" [
            testCase "perceived when idle emits one Think and goes active" ``perceived when idle emits one Think and goes active``
            testCase "perceived while busy rouses but emits nothing" ``perceived while busy rouses but emits nothing``
            testCase "thought continue with no calls sustains the next think" ``thought continue with no calls sustains the next think``
            testCase "thought rest with no calls quiesces, speaking first" ``thought rest with no calls quiesces, speaking first``
            testCase "calls are invoked, then the completed join sustains" ``calls are invoked, then the completed join sustains``
            testCase "the join counts only AwaitingInvoke — a co-resident parked Think never inflates it" ``the join counts only AwaitingInvoke — a co-resident parked Think never inflates it``
            testCase "Revise routes through Remember like Write — decide maps every write arm uniformly" ``Revise routes through Remember like Write — decide maps every write arm uniformly``
            testCase "a faulted mind never speaks for the model" ``a faulted mind never speaks for the model``
            testCase "an unparked resolution is absorbed without effect" ``an unparked resolution is absorbed without effect``
            testCase "identical thoughts increment the repeat count" ``identical thoughts increment the repeat count``
            testCase "a rest clears the fixed point" ``a rest clears the fixed point``
            testCase "a perceived clears the fixed point — new world is never starved" ``a perceived clears the fixed point — new world is never starved``
            testCase "a woke at rest offers an occasion" ``a woke at rest offers an occasion``
            testCase "a woke while busy is absorbed — no effects" ``a woke while busy is absorbed — no effects``
            testCase "assemble keeps the constitution frame whole and trims the recent tail to budget" ``assemble keeps the constitution frame whole and trims the recent tail to budget``
            testCase "assemble trims the recent tail keeping the NEWEST moment, dropping the oldest" ``assemble trims the recent tail keeping the NEWEST moment, dropping the oldest``
            testCase "assemble keeps the two givens as distinct sections, both whole, omitting an empty one" ``assemble keeps the two givens as distinct sections, both whole, omitting an empty one``
            testCase "assemble passes image parts through the trim" ``assemble passes image parts through the trim``
            testCase "assemble renders a multimodal tool result: an Image in a Noted outcome reaches the model, attributed" ``assemble renders a multimodal tool result: an Image in a Noted outcome reaches the model, attributed``
            testCase "assemble renders a Compressed moment as a labeled, condensed view (the autonomic working condensation)" ``assemble renders a Compressed moment as a labeled, condensed view (the autonomic working condensation)``
            testCase "Assemble.renderMoments + partsLength measure the rendered tail (what compress sizes against)" ``Assemble.renderMoments + partsLength measure the rendered tail (what compress sizes against)``
            testCase "a thought that arms a wake emits a Wake effect at the chosen Instant" ``a thought that arms a wake emits a Wake effect at the chosen Instant``
            testCase "a wake rides alongside its tool calls, not only a bare rest" ``a wake rides alongside its tool calls, not only a bare rest``
            testCase "no wake field arms nothing — and ending is just rest, no seal" ``no wake field arms nothing — and ending is just rest, no seal``
        ]
    ]
