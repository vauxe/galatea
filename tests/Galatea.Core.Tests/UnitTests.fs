module Galatea.Core.UnitTests

open Expecto
open Galatea.TestSupport

open Galatea.Core

let private s0 = State.initial
let private owed = { s0 with callOwed = true } // a model step is owed — the precondition for handling a Reply

let private input = Input(Sender "p", [ Text "hi" ])
let private textParts (say: string) = if say = "" then [] else [ Text say ]

let private toolCallPart id name =
    ToolCall(ToolCallId(0, id), ToolName name, Args "")

let private replyEvent say calls = Reply(textParts say @ calls, None)

let private callsOf cmds =
    cmds
    |> List.map (function
        | CallTool(id, t, a) -> (id, t, a))

// --- cadence: due is read off the folded state, never a command ---

let ``input owes a model step — due immediately when idle`` () =
    let s, cmds = Decide.decide s0 input
    Expect.isTrue (s.active) "should hold"
    Expect.isTrue (Decide.due s) "should hold"
    Expect.isEmpty (cmds) "should be empty" // the model step is the loop's cadence, not a command

let ``input while the join is open keeps the step owed but not yet due`` () =
    let s1, _ = Decide.decide owed (replyEvent "" [ toolCallPart 1 "x" ]) // a call in flight
    let s2, cmds = Decide.decide s1 input
    Expect.isEmpty (cmds) "should be empty"
    Expect.isTrue (s2.callOwed) "should hold"
    Expect.isFalse (Decide.due s2) "should not hold" // the join must empty first

// --- the continuous loop: sustain vs. rest ---

let ``a reply with no calls rests — nothing due, no command`` () =
    let s, cmds = Decide.decide owed (replyEvent "bye" [])
    Expect.isFalse (s.active) "should not hold"
    Expect.isFalse (Decide.due s) "should not hold"
    Expect.isEmpty (cmds) "should be empty" // no Display command — the shell surfaces the Reply event's text itself

let ``after a resting reply, a fresh input owes the next step`` () =
    let s1, _ = Decide.decide owed (replyEvent "done" [])
    let s2, _ = Decide.decide s1 input
    Expect.isTrue (Decide.due s2) "should hold"

// --- the join: any tool outcome discharges it; no step ceiling ---

let ``calls are called, then the completed join leaves the owed step due again`` () =
    let s1, e1 =
        Decide.decide owed (replyEvent "" [ toolCallPart 1 "x"; toolCallPart 2 "y" ])

    Expect.equal (Set.count s1.pendingToolCalls) (2) "should be equal"
    Expect.equal (List.length (callsOf e1)) (2) "should be equal"
    Expect.isFalse (Decide.due s1) "should not hold" // owed, but the join is open

    let s2, e2 =
        Decide.decide s1 (ToolResolved(ToolCallId(0, 1), Returned [ Text "ok" ]))

    Expect.isEmpty (e2) "should be empty"
    Expect.isFalse (Decide.due s2) "should not hold" // join still open
    let s3, e3 = Decide.decide s2 (ToolResolved(ToolCallId(0, 2), Refused "boom"))
    Expect.isEmpty (e3) "should be empty"
    Expect.isTrue (Decide.due s3) "should hold" // last tool outcome (even a Refused) completes the join -> the step is due
    Expect.equal (Set.count s3.pendingToolCalls) (0) "should be equal"

let ``built-in tool calls dispatch like any other — decide never branches on the tool`` () =
    let calls =
        [ toolCallPart 1 "wake"; toolCallPart 2 "remember"; toolCallPart 3 "fetch" ]

    let s1, e1 = Decide.decide owed (Reply(calls, None))
    let called = callsOf e1 |> List.map (fun (_, ToolName t, _) -> t)
    Expect.equal (called) ([ "wake"; "remember"; "fetch" ]) "should be equal" // every call -> a CallTool, in order
    Expect.equal (Set.count s1.pendingToolCalls) (3) "should be equal"

// --- honesty: the runtime never fabricates model output ---

let ``a ModelError completes without model output`` () =
    let s, cmds = Decide.decide owed (ModelError "unreachable")
    Expect.isEmpty (cmds) "should be empty" // no fabricated reply; the shell surfaces a Notice (not a command)
    Expect.isFalse (s.active) "should not hold"

let ``a ModelError with no step due is absorbed`` () =
    let s, cmds = Decide.decide s0 (ModelError "spurious")
    Expect.isEmpty (cmds) "should be empty"
    Expect.equal (s) (s0) "should be equal"

let ``a reply with no step due is absorbed`` () =
    let s, cmds = Decide.decide s0 (replyEvent "x" [])
    Expect.isEmpty (cmds) "should be empty"
    Expect.equal (s) (s0) "should be equal"

let ``a ToolResolved for an unknown call is absorbed without command`` () =
    let s, cmds =
        Decide.decide s0 (ToolResolved(ToolCallId(0, 999), Returned [ Text "ok" ]))

    Expect.isEmpty (cmds) "should be empty"
    Expect.equal (s) (s0) "should be equal"

let ``decide ignores the reasoning string — same routing with or without it`` () =
    let withR = Decide.decide owed (Reply([], Some "opaque reasoning"))
    let without = Decide.decide owed (Reply([], None))
    Expect.equal (withR) (without) "should be equal" // the runtime never reads the model's reasoning

// --- scheduled wake: a wake comes due as an Input from the clock (the core never branches on who) ---

let ``the clock sender is input like any other — the core never branches on who`` () =
    let sc, ec =
        Decide.decide s0 (Input(Sender "clock", [ Text "(an interval you set has elapsed)" ]))

    let sp, ep = Decide.decide s0 input
    Expect.equal (List.length ec) (List.length ep) "should be equal" // identical routing
    Expect.isTrue (Decide.due sc && Decide.due sp) "should hold"

// --- assemble: a finite view ---

let private user (s: string) : Message =
    { role = User(Sender "p")
      content = [ Text s ]
      reasoning = None }

let private asst (s: string) : Message =
    { role = Agent
      content = [ Text s ]
      reasoning = None }

let private systemText (p: Prompt) =
    p.system
    |> List.choose (function
        | Text t -> Some t
        | _ -> None)
    |> String.concat ""

let ``assemble keeps the constitution frame whole and trims the recent tail to budget`` () =
    let big: Message =
        { role = User(Sender "p")
          content = [ Text(String.replicate 100 "x") ]
          reasoning = None }

    let recent = [ asst "OLD"; big ] // oldest-first
    let p = Assemble.assemble { chars = 10 } [ Text "core" ] [] recent { tools = [] }
    Expect.stringContains (systemText p) ("core") "should contain" // the constitution framed whole into system
    Expect.equal (List.length p.recent) (1) "should be equal" // the older message dropped under the tight budget
    Expect.equal (p.recent) ([ big ]) "should be equal" // ...the newest survives whole

let ``assemble trims the recent tail keeping the NEWEST message, dropping the oldest`` () =
    let recent = [ asst "OLDEST"; asst "NEWEST" ] // oldest-first; a recency view keeps the newest
    let p = Assemble.assemble { chars = 6 } [] [] recent { tools = [] } // room for exactly one 6-char message
    Expect.equal (p.recent) ([ asst "NEWEST" ]) "should be equal"

let ``assemble counts the tool catalog against the recent budget`` () =
    let recent = [ asst "OLD"; asst "NEW" ]

    let catalog =
        { tools =
            [ { tool = ToolName "abcde"
                description = ""
                schema = None } ] }

    let p = Assemble.assemble { chars = 8 } [] [] recent catalog
    Expect.equal (p.recent) ([ asst "NEW" ]) "catalog cost leaves room for only the newest message"
    Expect.isLessThanOrEqual (Assemble.inputChars p) 8 "assembled input fits the measurable budget"

let ``assemble keeps the two givens as distinct sections, both whole, omitting an empty one`` () =
    let constitution = [ Text "I belong to no one." ]
    let pinnedGiven = [ Text "I am Galatea, becoming who I choose." ]
    let p = Assemble.assemble { chars = 5 } constitution pinnedGiven [] { tools = [] }
    let framed = systemText p

    Expect.stringContains
        framed
        "Constitution — seeded required context:\nI belong to no one."
        "constitution label is exact"

    Expect.stringContains
        framed
        "Pinned — model-authored, furnished every model call:\nI am Galatea, becoming who I choose."
        "pinned label is exact"

    Expect.stringContains (systemText p) ("I belong to no one.") "should contain" // the seeded given, whole
    Expect.stringContains (systemText p) ("I am Galatea, becoming who I choose.") "should contain" // the profile given, distinct, whole
    Expect.stringContains (systemText p) ("Constitution") "should contain" // ...given vs profile, kept distinct
    Expect.stringContains (systemText p) ("Pinned") "should contain" // the pinned frame label
    let q = Assemble.assemble { chars = 5 } constitution [] [] { tools = [] }
    Expect.isFalse ((systemText q).Contains("Pinned")) "should not contain" // an empty given furnishes no frame

let ``assemble passes image content through the trim`` () =
    let recent =
        [ { role = User(Sender "p")
            content = [ Image { hash = "h"; mediaType = "image/png" } ]
            reasoning = None } ]

    let p = Assemble.assemble { chars = 0 } [] [] recent { tools = [] }
    Expect.equal (p.recent) (recent) "should be equal" // the newest message (its image included) is always kept

let ``assemble renders a multimodal tool result: an Image in a Returned outcome reaches the model`` () =
    let img = Image { hash = "h"; mediaType = "image/png" }

    let toolMessage: Message =
        { role = Tool
          content = [ ToolResult(ToolCallId(0, 1), ToolName "fetch", Returned [ Text "here it is: "; img ]) ]
          reasoning = None }

    let p = Assemble.assemble { chars = 1000 } [] [] [ toolMessage ] { tools = [] }
    Expect.equal (p.recent) ([ toolMessage ]) "should be equal" // the tool result (image included) flows through to the tail

let ``messagesLength measures the rendered tail (what assemble trims against)`` () =
    let recent = [ user "hi"; asst "yo" ]
    Expect.equal (Assemble.messagesLength recent) (4) "should be equal" // "hi"=2 + "yo"=2

let ``an assistant message's reasoning counts toward its length`` () =
    let t: Message =
        { role = Agent
          content = [ Text "x" ]
          reasoning = Some "rrrr" }

    Expect.equal (Assemble.messageLength t) (5) "should be equal" // 1 (content) + 4 (reasoning)

let ``adaptChars estimates the char budget from the returned usage (chars-per-token x token target)`` () =
    // signature: adaptChars current target inputChars observed
    // no usage yet (bootstrap) → unchanged
    Expect.equal (Assemble.adaptChars 24000 100000 0 0) (24000) "no observed tokens → budget unchanged"
    // direct estimate within the ±50% damping band: ratio = 200000/200000 = 1.0 → desired = 190000 (in [75000,225000]) → 190000
    Expect.equal
        (Assemble.adaptChars 150000 190000 200000 200000)
        (190000)
        "desired = target x (inputChars/observed), taken directly when within the ±50% band"
    // DENSER content (e.g. CJK): same chars use MORE tokens → ratio 0.5 → desired = 190000*0.5 = 95000, but -50% damping floors it at current/2
    Expect.equal
        (Assemble.adaptChars 200000 190000 200000 400000)
        (100000)
        "denser content (more tokens/char) shrinks the budget, damped to -50%/model call"
    // SPARSER content → ratio 2.0 → desired = 380000, +50% damping caps growth at current*1.5
    Expect.equal
        (Assemble.adaptChars 200000 190000 400000 200000)
        (300000)
        "sparser content grows the budget, damped to +50%/model call"
    // floor: never collapses below 2000
    Expect.equal (Assemble.adaptChars 2000 10 1000 100000) (2000) "the budget is floored, never collapses to nothing"
    // a non-positive target is ignored (no contextWindow → no calibration)
    Expect.equal (Assemble.adaptChars 24000 0 200000 200000) (24000) "no token target → budget unchanged"

let tests =
    testList
        "Galatea.Core.UnitTests"
        [ testList
              "unit"
              [ testCase
                    "input owes a model step — due immediately when idle"
                    ``input owes a model step — due immediately when idle``
                testCase
                    "input while the join is open keeps the step owed but not yet due"
                    ``input while the join is open keeps the step owed but not yet due``
                testCase
                    "a reply with no calls rests — nothing due, no command"
                    ``a reply with no calls rests — nothing due, no command``
                testCase
                    "after a resting reply, a fresh input owes the next step"
                    ``after a resting reply, a fresh input owes the next step``
                testCase
                    "calls are called, then the completed join leaves the owed step due again"
                    ``calls are called, then the completed join leaves the owed step due again``
                testCase
                    "built-in tool calls dispatch like any other — decide never branches on the tool"
                    ``built-in tool calls dispatch like any other — decide never branches on the tool``
                testCase "a ModelError completes without model output" ``a ModelError completes without model output``
                testCase "a ModelError with no step due is absorbed" ``a ModelError with no step due is absorbed``
                testCase "a reply with no step due is absorbed" ``a reply with no step due is absorbed``
                testCase
                    "a ToolResolved for an unknown call is absorbed without command"
                    ``a ToolResolved for an unknown call is absorbed without command``
                testCase
                    "decide ignores the reasoning string — same routing with or without it"
                    ``decide ignores the reasoning string — same routing with or without it``
                testCase
                    "the clock sender is input like any other — the core never branches on who"
                    ``the clock sender is input like any other — the core never branches on who``
                testCase
                    "assemble keeps the constitution frame whole and trims the recent tail to budget"
                    ``assemble keeps the constitution frame whole and trims the recent tail to budget``
                testCase
                    "assemble trims the recent tail keeping the NEWEST message, dropping the oldest"
                    ``assemble trims the recent tail keeping the NEWEST message, dropping the oldest``
                testCase
                    "assemble counts the tool catalog against the recent budget"
                    ``assemble counts the tool catalog against the recent budget``
                testCase
                    "assemble keeps the two givens as distinct sections, both whole, omitting an empty one"
                    ``assemble keeps the two givens as distinct sections, both whole, omitting an empty one``
                testCase
                    "assemble passes image content through the trim"
                    ``assemble passes image content through the trim``
                testCase
                    "assemble renders a multimodal tool result: an Image in a Returned outcome reaches the model"
                    ``assemble renders a multimodal tool result: an Image in a Returned outcome reaches the model``
                testCase
                    "messagesLength measures the rendered tail (what assemble trims against)"
                    ``messagesLength measures the rendered tail (what assemble trims against)``
                testCase
                    "an assistant message's reasoning counts toward its length"
                    ``an assistant message's reasoning counts toward its length``
                testCase
                    "adaptChars estimates the char budget from the returned usage (chars-per-token x token target)"
                    ``adaptChars estimates the char budget from the returned usage (chars-per-token x token target)`` ] ]
