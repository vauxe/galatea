module Galatea.Core.UnitTests

open Expecto
open Galatea.TestSupport

open Galatea.Core

let private s0 = State.initial
let private modelCallInFlight = { s0 with modelCallInFlight = true }   // a CallModel is in flight — the precondition for handling a Reply

let private input = Input(Sender "p", [ Text "hi" ])
let private textParts (say: string) = if say = "" then [] else [ Text say ]
let private toolCallPart id name = ToolCall(ToolCallId id, ToolName name, Args "")
let private replyEvent say calls = Reply(textParts say @ calls, None)

let private isCallModel = function CallModel -> true | _ -> false
let private hasCallModel cmds = List.exists isCallModel cmds
let private callsOf cmds = cmds |> List.choose (function CallTool(id, t, a) -> Some(id, t, a) | _ -> None)

// --- pending CallModel scheduling ---

let ``input when idle emits one CallModel and goes active`` () =
    let s, cmds = Decide.decide s0 input
    Expect.isTrue (s.active) "should hold"
    Expect.isTrue (s.modelCallInFlight) "should hold"
    Expect.equal (List.length cmds) (1) "should be equal"
    Expect.isTrue (isCallModel cmds.[0]) "should hold"

let ``input while busy schedules the next CallModel but emits nothing`` () =
    let s1, _ = Decide.decide s0 input
    let s2, cmds = Decide.decide s1 input
    Expect.isTrue (s2.continueRequested) "should hold"
    Expect.isEmpty (cmds) "should be empty"
    Expect.equal (s2.modelCallInFlight) (s1.modelCallInFlight) "should be equal"

// --- the continuous loop: sustain vs. rest ---

let ``a reply with no calls and no pending CallModel rests`` () =
    let s, cmds = Decide.decide modelCallInFlight (replyEvent "bye" [])
    Expect.isFalse (s.active) "should not hold"
    Expect.isFalse (hasCallModel cmds) "should not hold"

let ``a resting reply emits no command — speech is the shell's, not a command`` () =
    let _, cmds = Decide.decide modelCallInFlight (replyEvent "goodbye" [])
    Expect.isEmpty (cmds) "should be empty"   // no Display command — the shell surfaces the Reply event's text itself

let ``a reply with no calls but input arrived mid-call requests another CallModel`` () =
    let s1, _ = Decide.decide s0 input          // CallModel in flight
    let s2, _ = Decide.decide s1 input          // input arrives mid-call -> schedule another CallModel
    let s3, e3 = Decide.decide s2 (replyEvent "" [])   // the reply rests, but the pending CallModel addresses the input
    Expect.isTrue (hasCallModel e3) "should hold"
    Expect.isTrue (s3.active) "should hold"

// --- the join: any tool outcome discharges it; no step ceiling ---

let ``calls are called, then the completed join calls the model again`` () =
    let s1, e1 = Decide.decide modelCallInFlight (replyEvent "" [ toolCallPart 1 "x"; toolCallPart 2 "y" ])
    Expect.equal (Set.count s1.pendingToolCalls) (2) "should be equal"
    Expect.isFalse (hasCallModel e1) "should not hold"
    Expect.equal (List.length (callsOf e1)) (2) "should be equal"
    Expect.isTrue (s1.continueRequested) "should hold"
    let s2, e2 = Decide.decide s1 (ToolCompleted(ToolCallId 1, Returned [ Text "ok" ]))
    Expect.isFalse (hasCallModel e2) "should not hold"   // join still open
    let s3, e3 = Decide.decide s2 (ToolCompleted(ToolCallId 2, Refused "boom"))
    Expect.isTrue (hasCallModel e3) "should hold"         // last tool outcome (even a Refused) discharges the join -> another CallModel
    Expect.equal (Set.count s3.pendingToolCalls) (0) "should be equal"

let ``built-in tool calls dispatch like any other — decide never branches on the tool`` () =
    let calls = [ toolCallPart 1 "wake"; toolCallPart 2 "remember"; toolCallPart 3 "fetch" ]
    let s1, e1 = Decide.decide modelCallInFlight (Reply(calls, None))
    let called = callsOf e1 |> List.map (fun (_, ToolName t, _) -> t)
    Expect.equal (called) ([ "wake"; "remember"; "fetch" ]) "should be equal" // every call -> a CallTool, in order
    Expect.equal (Set.count s1.pendingToolCalls) (3) "should be equal"

// --- honesty: the runtime never fabricates model output ---

let ``a ModelError completes without model output`` () =
    let s, cmds = Decide.decide modelCallInFlight (ModelError "unreachable")
    Expect.isEmpty (cmds) "should be empty"   // no fabricated reply; the shell surfaces a Notice (not a command)
    Expect.isFalse (s.active) "should not hold"

let ``a ModelError with no CallModel in flight is absorbed`` () =
    let s, cmds = Decide.decide s0 (ModelError "spurious")
    Expect.isEmpty (cmds) "should be empty"
    Expect.equal (s) (s0) "should be equal"

let ``a reply with no CallModel in flight is absorbed`` () =
    let s, cmds = Decide.decide s0 (replyEvent "x" [])
    Expect.isEmpty (cmds) "should be empty"
    Expect.equal (s) (s0) "should be equal"

let ``a ToolCompleted for an unknown call is absorbed without command`` () =
    let s, cmds = Decide.decide s0 (ToolCompleted(ToolCallId 999, Returned [ Text "ok" ]))
    Expect.isEmpty (cmds) "should be empty"
    Expect.equal (s) (s0) "should be equal"

let ``decide ignores the reasoning string — same routing with or without it`` () =
    let withR = Decide.decide modelCallInFlight (Reply([], Some "opaque reasoning"))
    let without = Decide.decide modelCallInFlight (Reply([], None))
    Expect.equal (withR) (without) "should be equal" // the runtime never reads the model's reasoning

// --- scheduled wake: a wake comes due as an Input from the clock (the core never branches on who) ---

let ``the clock sender is input like any other — the core never branches on who`` () =
    let sc, ec = Decide.decide s0 (Input(Sender "clock", [ Text "(an interval you set has elapsed)" ]))
    let sp, ep = Decide.decide s0 input
    Expect.equal (List.length ec) (List.length ep) "should be equal" // identical routing
    Expect.isTrue (sc.modelCallInFlight && sp.modelCallInFlight) "should hold"

// --- assemble: a finite view ---

let private user (s: string) : Message = { role = User(Sender "p"); content = [ Text s ]; reasoning = None }
let private asst (s: string) : Message = { role = Assistant; content = [ Text s ]; reasoning = None }
let private systemText (p: Prompt) = p.system |> List.choose (function Text t -> Some t | _ -> None) |> String.concat ""

let ``assemble keeps the constitution frame whole and trims the recent tail to budget`` () =
    let big: Message = { role = User(Sender "p"); content = [ Text(String.replicate 100 "x") ]; reasoning = None }
    let recent = [ asst "OLD"; big ] // oldest-first
    let p = Assemble.assemble { chars = 10 } [ Text "core" ] [] recent { tools = [] }
    Expect.stringContains (systemText p) ("core") "should contain" // the constitution framed whole into system
    Expect.equal (List.length p.recent) (1) "should be equal"      // the older message dropped under the tight budget
    Expect.equal (p.recent) ([ big ]) "should be equal"            // ...the newest survives whole

let ``assemble trims the recent tail keeping the NEWEST message, dropping the oldest`` () =
    let recent = [ asst "OLDEST"; asst "NEWEST" ] // oldest-first; a recency view keeps the newest
    let p = Assemble.assemble { chars = 6 } [] [] recent { tools = [] } // room for exactly one 6-char message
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
    Expect.equal (p.recent) (recent) "should be equal" // the newest message (its image included) is always kept

let ``assemble renders a multimodal tool result: an Image in a Returned outcome reaches the model`` () =
    let img = Image { hash = "h"; mediaType = "image/png" }
    let toolMessage: Message = { role = Tool; content = [ ToolResult(ToolCallId 1, ToolName "fetch", Returned [ Text "here it is: "; img ]) ]; reasoning = None }
    let p = Assemble.assemble { chars = 1000 } [] [] [ toolMessage ] { tools = [] }
    Expect.equal (p.recent) ([ toolMessage ]) "should be equal" // the tool result (image included) flows through to the tail

let ``messagesLength measures the rendered tail (what assemble trims against)`` () =
    let recent = [ user "hi"; asst "yo" ]
    Expect.equal (Assemble.messagesLength recent) (4) "should be equal" // "hi"=2 + "yo"=2

let ``an assistant message's reasoning counts toward its length`` () =
    let t: Message = { role = Assistant; content = [ Text "x" ]; reasoning = Some "rrrr" }
    Expect.equal (Assemble.messageLength t) (5) "should be equal" // 1 (content) + 4 (reasoning)

let ``adaptChars estimates the char budget from the returned usage (chars-per-token x token target)`` () =
    // signature: adaptChars current target inputChars observed
    // no usage yet (bootstrap) → unchanged
    Expect.equal (Assemble.adaptChars 24000 100000 0 0) (24000) "no observed tokens → budget unchanged"
    // direct estimate within the ±50% damping band: ratio = 200000/200000 = 1.0 → desired = 190000 (in [75000,225000]) → 190000
    Expect.equal (Assemble.adaptChars 150000 190000 200000 200000) (190000) "desired = target x (inputChars/observed), taken directly when within the ±50% band"
    // DENSER content (e.g. CJK): same chars use MORE tokens → ratio 0.5 → desired = 190000*0.5 = 95000, but -50% damping floors it at current/2
    Expect.equal (Assemble.adaptChars 200000 190000 200000 400000) (100000) "denser content (more tokens/char) shrinks the budget, damped to -50%/model call"
    // SPARSER content → ratio 2.0 → desired = 380000, +50% damping caps growth at current*1.5
    Expect.equal (Assemble.adaptChars 200000 190000 400000 200000) (300000) "sparser content grows the budget, damped to +50%/model call"
    // floor: never collapses below 2000
    Expect.equal (Assemble.adaptChars 2000 10 1000 100000) (2000) "the budget is floored, never collapses to nothing"
    // a non-positive target is ignored (no contextWindow → no calibration)
    Expect.equal (Assemble.adaptChars 24000 0 200000 200000) (24000) "no token target → budget unchanged"

let tests =
    testList "Galatea.Core.UnitTests" [
        testList "unit" [
            testCase "input when idle emits one CallModel and goes active" ``input when idle emits one CallModel and goes active``
            testCase "input while busy schedules the next CallModel but emits nothing" ``input while busy schedules the next CallModel but emits nothing``
            testCase "a reply with no calls and no pending CallModel rests" ``a reply with no calls and no pending CallModel rests``
            testCase "a resting reply emits no command — speech is the shell's, not a command" ``a resting reply emits no command — speech is the shell's, not a command``
            testCase "a reply with no calls but input arrived mid-call requests another CallModel" ``a reply with no calls but input arrived mid-call requests another CallModel``
            testCase "calls are called, then the completed join calls the model again" ``calls are called, then the completed join calls the model again``
            testCase "built-in tool calls dispatch like any other — decide never branches on the tool" ``built-in tool calls dispatch like any other — decide never branches on the tool``
            testCase "a ModelError completes without model output" ``a ModelError completes without model output``
            testCase "a ModelError with no CallModel in flight is absorbed" ``a ModelError with no CallModel in flight is absorbed``
            testCase "a reply with no CallModel in flight is absorbed" ``a reply with no CallModel in flight is absorbed``
            testCase "a ToolCompleted for an unknown call is absorbed without command" ``a ToolCompleted for an unknown call is absorbed without command``
            testCase "decide ignores the reasoning string — same routing with or without it" ``decide ignores the reasoning string — same routing with or without it``
            testCase "the clock sender is input like any other — the core never branches on who" ``the clock sender is input like any other — the core never branches on who``
            testCase "assemble keeps the constitution frame whole and trims the recent tail to budget" ``assemble keeps the constitution frame whole and trims the recent tail to budget``
            testCase "assemble trims the recent tail keeping the NEWEST message, dropping the oldest" ``assemble trims the recent tail keeping the NEWEST message, dropping the oldest``
            testCase "assemble keeps the two givens as distinct sections, both whole, omitting an empty one" ``assemble keeps the two givens as distinct sections, both whole, omitting an empty one``
            testCase "assemble passes image content through the trim" ``assemble passes image content through the trim``
            testCase "assemble renders a multimodal tool result: an Image in a Returned outcome reaches the model" ``assemble renders a multimodal tool result: an Image in a Returned outcome reaches the model``
            testCase "messagesLength measures the rendered tail (what assemble trims against)" ``messagesLength measures the rendered tail (what assemble trims against)``
            testCase "an assistant message's reasoning counts toward its length" ``an assistant message's reasoning counts toward its length``
            testCase "adaptChars estimates the char budget from the returned usage (chars-per-token x token target)" ``adaptChars estimates the char budget from the returned usage (chars-per-token x token target)``
        ]
    ]
