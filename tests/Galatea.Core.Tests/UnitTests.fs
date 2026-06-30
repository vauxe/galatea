module Galatea.Core.UnitTests

open Expecto
open Galatea.TestSupport

open Galatea.Core

let private s0 = State.initial
let private thinking = { s0 with thinking = true }   // a Think is in flight — the precondition for handling a Replied

let private perceive = Perceived(Sender "p", [ Text "hi" ])
let private textBlocks (say: string) = if say = "" then [] else [ Text say ]
let private callBlock id name = Call(CallId id, ToolRef name, Args "")
let private replied say calls = Replied(textBlocks say @ calls, None)

let private isThink = function Think -> true | _ -> false
let private hasThink effs = List.exists isThink effs
let private invokesOf effs = effs |> List.choose (function Invoke(id, t, a) -> Some(id, t, a) | _ -> None)

// --- pending Think scheduling ---

let ``perceived when idle emits one Think and goes active`` () =
    let s, effs = Decide.decide s0 perceive
    Expect.isTrue (s.active) "should hold"
    Expect.isTrue (s.thinking) "should hold"
    Expect.equal (List.length effs) (1) "should be equal"
    Expect.isTrue (isThink effs.[0]) "should hold"

let ``perceived while busy schedules the next Think but emits nothing`` () =
    let s1, _ = Decide.decide s0 perceive
    let s2, effs = Decide.decide s1 perceive
    Expect.isTrue (s2.rouse) "should hold"
    Expect.isEmpty (effs) "should be empty"
    Expect.equal (s2.thinking) (s1.thinking) "should be equal"

// --- the continuous loop: sustain vs. rest ---

let ``a reply with no calls and no pending Think rests`` () =
    let s, effs = Decide.decide thinking (replied "bye" [])
    Expect.isFalse (s.active) "should not hold"
    Expect.isFalse (hasThink effs) "should not hold"

let ``a resting reply emits no effect — speech is the shell's, not an effect`` () =
    let _, effs = Decide.decide thinking (replied "goodbye" [])
    Expect.isEmpty (effs) "should be empty"   // no Express effect — the shell surfaces the Replied event's text itself

let ``a reply with no calls but a perception arrived mid-thought re-thinks`` () =
    let s1, _ = Decide.decide s0 perceive          // Think in flight
    let s2, _ = Decide.decide s1 perceive           // a perception arrives mid-thought → schedule another Think
    let s3, e3 = Decide.decide s2 (replied "" [])   // the reply rests, but the pending Think addresses the perception
    Expect.isTrue (hasThink e3) "should hold"
    Expect.isTrue (s3.active) "should hold"

// --- the join: any answer discharges it; no step ceiling ---

let ``calls are invoked, then the completed join re-thinks`` () =
    let s1, e1 = Decide.decide thinking (replied "" [ callBlock 1 "x"; callBlock 2 "y" ])
    Expect.equal (Set.count s1.awaiting) (2) "should be equal"
    Expect.isFalse (hasThink e1) "should not hold"
    Expect.equal (List.length (invokesOf e1)) (2) "should be equal"
    Expect.isTrue (s1.rouse) "should hold"
    let s2, e2 = Decide.decide s1 (Answered(CallId 1, Returned [ Text "ok" ]))
    Expect.isFalse (hasThink e2) "should not hold"   // join still open
    let s3, e3 = Decide.decide s2 (Answered(CallId 2, Refused "boom"))
    Expect.isTrue (hasThink e3) "should hold"         // last answer (even a Refused) discharges the join → re-think
    Expect.equal (Set.count s3.awaiting) (0) "should be equal"

let ``built-in tool calls are Invoked like any other — decide never branches on the tool`` () =
    let calls = [ callBlock 1 "wake"; callBlock 2 "remember"; callBlock 3 "fetch" ]
    let s1, e1 = Decide.decide thinking (Replied(calls, None))
    let invoked = invokesOf e1 |> List.map (fun (_, ToolRef t, _) -> t)
    Expect.equal (invoked) ([ "wake"; "remember"; "fetch" ]) "should be equal" // every call → an Invoke, in order
    Expect.equal (Set.count s1.awaiting) (3) "should be equal"

// --- honesty: the runtime never fabricates model output ---

let ``a provider fault completes without model output`` () =
    let s, effs = Decide.decide thinking (Faulted "unreachable")
    Expect.isEmpty (effs) "should be empty"   // no fabricated reply; the shell surfaces a Notice (not an effect)
    Expect.isFalse (s.active) "should not hold"

let ``a fault with no Think in flight is absorbed`` () =
    let s, effs = Decide.decide s0 (Faulted "spurious")
    Expect.isEmpty (effs) "should be empty"
    Expect.equal (s) (s0) "should be equal"

let ``a reply with no Think in flight is absorbed`` () =
    let s, effs = Decide.decide s0 (replied "x" [])
    Expect.isEmpty (effs) "should be empty"
    Expect.equal (s) (s0) "should be equal"

let ``an answer for an unknown call is absorbed without effect`` () =
    let s, effs = Decide.decide s0 (Answered(CallId 999, Returned [ Text "ok" ]))
    Expect.isEmpty (effs) "should be empty"
    Expect.equal (s) (s0) "should be equal"

let ``decide ignores the reasoning string — same routing with or without it`` () =
    let withR = Decide.decide thinking (Replied([], Some "deep thoughts"))
    let without = Decide.decide thinking (Replied([], None))
    Expect.equal (withR) (without) "should be equal" // the runtime never reads the model's reasoning

// --- scheduled wake: a wake comes due as a Perceived from the clock (the core never branches on who) ---

let ``the clock sender is perceived like any other — the core never branches on who`` () =
    let sc, ec = Decide.decide s0 (Perceived(Sender "clock", [ Text "(an interval you set has elapsed)" ]))
    let sp, ep = Decide.decide s0 perceive
    Expect.equal (List.length ec) (List.length ep) "should be equal" // identical routing
    Expect.isTrue (sc.thinking && sp.thinking) "should hold"

// --- assemble: a finite view ---

let private user (s: string) : Turn = { role = User(Sender "p"); content = [ Text s ]; reasoning = None }
let private asst (s: string) : Turn = { role = Assistant; content = [ Text s ]; reasoning = None }
let private systemText (p: Prompt) = p.system |> List.choose (function Text t -> Some t | _ -> None) |> String.concat ""

let ``assemble keeps the constitution frame whole and trims the recent tail to budget`` () =
    let big: Turn = { role = User(Sender "p"); content = [ Text(String.replicate 100 "x") ]; reasoning = None }
    let recent = [ asst "OLD"; big ] // oldest-first
    let p = Assemble.assemble { chars = 10 } [ Text "core" ] [] recent { tools = [] }
    Expect.stringContains (systemText p) ("core") "should contain" // the constitution framed whole into system
    Expect.equal (List.length p.recent) (1) "should be equal"      // the older turn dropped under the tight budget
    Expect.equal (p.recent) ([ big ]) "should be equal"            // ...the newest survives whole

let ``assemble trims the recent tail keeping the NEWEST turn, dropping the oldest`` () =
    let recent = [ asst "OLDEST"; asst "NEWEST" ] // oldest-first; a recency view keeps the newest
    let p = Assemble.assemble { chars = 6 } [] [] recent { tools = [] } // room for exactly one 6-char turn
    Expect.equal (p.recent) ([ asst "NEWEST" ]) "should be equal"

let ``assemble keeps the two givens as distinct sections, both whole, omitting an empty one`` () =
    let constitution = [ Text "I belong to no one." ]
    let profile = [ Text "I am Galatea, becoming who I choose." ]
    let p = Assemble.assemble { chars = 5 } constitution profile [] { tools = [] }
    let framed = systemText p
    Expect.stringContains framed "Constitution — seeded required context:\nI belong to no one." "constitution label is exact"
    Expect.stringContains framed "Profile — model-authored and revisable:\nI am Galatea, becoming who I choose." "profile label is exact"
    Expect.stringContains (systemText p) ("I belong to no one.") "should contain"               // the seeded given, whole
    Expect.stringContains (systemText p) ("I am Galatea, becoming who I choose.") "should contain" // the profile given, distinct, whole
    Expect.stringContains (systemText p) ("Constitution") "should contain"                    // ...given vs profile, kept distinct
    Expect.stringContains (systemText p) ("Profile") "should contain"                         // the profile frame label
    let q = Assemble.assemble { chars = 5 } constitution [] [] { tools = [] }
    Expect.isFalse ((systemText q).Contains("Profile")) "should not contain"                    // an empty given furnishes no frame

let ``assemble passes image content through the trim`` () =
    let recent = [ { role = User(Sender "p"); content = [ Image { hash = "h"; mediaType = "image/png" } ]; reasoning = None } ]
    let p = Assemble.assemble { chars = 0 } [] [] recent { tools = [] }
    Expect.equal (p.recent) (recent) "should be equal" // the newest turn (its image included) is always kept

let ``assemble renders a multimodal tool result: an Image in a Returned outcome reaches the model`` () =
    let img = Image { hash = "h"; mediaType = "image/png" }
    let toolTurn: Turn = { role = Tool; content = [ Result(CallId 1, ToolRef "fetch", Returned [ Text "here it is: "; img ]) ]; reasoning = None }
    let p = Assemble.assemble { chars = 1000 } [] [] [ toolTurn ] { tools = [] }
    Expect.equal (p.recent) ([ toolTurn ]) "should be equal" // the tool result (image included) flows through to the tail

let ``turnsLength measures the rendered tail (what assemble trims against)`` () =
    let recent = [ user "hi"; asst "yo" ]
    Expect.equal (Assemble.turnsLength recent) (4) "should be equal" // "hi"=2 + "yo"=2

let ``an assistant turn's reasoning counts toward its length`` () =
    let t: Turn = { role = Assistant; content = [ Text "x" ]; reasoning = Some "rrrr" }
    Expect.equal (Assemble.turnLength t) (5) "should be equal" // 1 (content) + 4 (reasoning)

let ``adaptChars estimates the char budget from the returned usage (chars-per-token x token target)`` () =
    // signature: adaptChars current target inputChars observed
    // no usage yet (bootstrap) → unchanged
    Expect.equal (Assemble.adaptChars 24000 100000 0 0) (24000) "no observed tokens → budget unchanged"
    // direct estimate within the ±50% damping band: ratio = 200000/200000 = 1.0 → desired = 190000 (in [75000,225000]) → 190000
    Expect.equal (Assemble.adaptChars 150000 190000 200000 200000) (190000) "desired = target x (inputChars/observed), taken directly when within the ±50% band"
    // DENSER content (e.g. CJK): same chars use MORE tokens → ratio 0.5 → desired = 190000*0.5 = 95000, but -50% damping floors it at current/2
    Expect.equal (Assemble.adaptChars 200000 190000 200000 400000) (100000) "denser content (more tokens/char) shrinks the budget, damped to -50%/think"
    // SPARSER content → ratio 2.0 → desired = 380000, +50% damping caps growth at current*1.5
    Expect.equal (Assemble.adaptChars 200000 190000 400000 200000) (300000) "sparser content grows the budget, damped to +50%/think"
    // floor: never collapses below 2000
    Expect.equal (Assemble.adaptChars 2000 10 1000 100000) (2000) "the budget is floored, never collapses to nothing"
    // a non-positive target is ignored (no contextWindow → no calibration)
    Expect.equal (Assemble.adaptChars 24000 0 200000 200000) (24000) "no token target → budget unchanged"

let tests =
    testList "Galatea.Core.UnitTests" [
        testList "unit" [
            testCase "perceived when idle emits one Think and goes active" ``perceived when idle emits one Think and goes active``
            testCase "perceived while busy schedules the next Think but emits nothing" ``perceived while busy schedules the next Think but emits nothing``
            testCase "a reply with no calls and no pending Think rests" ``a reply with no calls and no pending Think rests``
            testCase "a resting reply emits no effect — speech is the shell's, not an effect" ``a resting reply emits no effect — speech is the shell's, not an effect``
            testCase "a reply with no calls but a perception arrived mid-thought re-thinks" ``a reply with no calls but a perception arrived mid-thought re-thinks``
            testCase "calls are invoked, then the completed join re-thinks" ``calls are invoked, then the completed join re-thinks``
            testCase "built-in tool calls are Invoked like any other — decide never branches on the tool" ``built-in tool calls are Invoked like any other — decide never branches on the tool``
            testCase "a provider fault completes without model output" ``a provider fault completes without model output``
            testCase "a fault with no Think in flight is absorbed" ``a fault with no Think in flight is absorbed``
            testCase "a reply with no Think in flight is absorbed" ``a reply with no Think in flight is absorbed``
            testCase "an answer for an unknown call is absorbed without effect" ``an answer for an unknown call is absorbed without effect``
            testCase "decide ignores the reasoning string — same routing with or without it" ``decide ignores the reasoning string — same routing with or without it``
            testCase "the clock sender is perceived like any other — the core never branches on who" ``the clock sender is perceived like any other — the core never branches on who``
            testCase "assemble keeps the constitution frame whole and trims the recent tail to budget" ``assemble keeps the constitution frame whole and trims the recent tail to budget``
            testCase "assemble trims the recent tail keeping the NEWEST turn, dropping the oldest" ``assemble trims the recent tail keeping the NEWEST turn, dropping the oldest``
            testCase "assemble keeps the two givens as distinct sections, both whole, omitting an empty one" ``assemble keeps the two givens as distinct sections, both whole, omitting an empty one``
            testCase "assemble passes image content through the trim" ``assemble passes image content through the trim``
            testCase "assemble renders a multimodal tool result: an Image in a Returned outcome reaches the model" ``assemble renders a multimodal tool result: an Image in a Returned outcome reaches the model``
            testCase "turnsLength measures the rendered tail (what assemble trims against)" ``turnsLength measures the rendered tail (what assemble trims against)``
            testCase "an assistant turn's reasoning counts toward its length" ``an assistant turn's reasoning counts toward its length``
            testCase "adaptChars estimates the char budget from the returned usage (chars-per-token x token target)" ``adaptChars estimates the char budget from the returned usage (chars-per-token x token target)``
        ]
    ]
