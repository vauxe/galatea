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

let private tools (outcome: string) : Tools =
    { call = (fun _ -> Task.FromResult(Returned [ Text outcome ]))
      catalog = (fun () -> { tools = [] }) }

let recordingUi () =
    let said = ResizeArray<string>()
    let notices = ResizeArray<Notice>()

    let ui: Ui =
        { display =
            (fun s ->
                said.Add s
                Task.FromResult())
          stream = ignore
          notify =
            (fun n ->
                notices.Add n
                Task.FromResult()) }

    said, notices, ui

let reply (say: string) (calls: ToolRequest list) : ModelResponse =
    { text = say
      toolCalls = calls
      reasoning = None }

let call name : ToolRequest =
    { tool = ToolName name; args = Args "" }

let modelReturning (replies: ModelResponse list) : Model =
    let q = Queue<ModelResponse>(replies)
    { respond = fun _ _ -> Task.FromResult(q.Dequeue()) }

let modelAlways (r: ModelResponse) : Model =
    { respond = fun _ _ -> Task.FromResult r }

let modelFaulting: Model =
    { respond = fun _ _ -> Task.FromException<ModelResponse>(Exception "unreachable") }

let env dir model ui tools : Env =
    { dir = dir
      model = model
      tools = tools
      ui = ui
      clock = clock
      budget = (fun () -> { chars = 8000 })
      eventWindow = 64
      timeout = TimeSpan.FromSeconds 5.0
      toolTimeout = TimeSpan.FromSeconds 5.0
      pace = (fun () -> Task.FromResult())
      externalTool = (fun _ -> false) // tests treat tools as inward unless a test overrides
      constitution = (fun () -> [])
      pinned = (fun () -> [])
      report = ignore
      notePromptChars = ignore }

let ``the loop lives: an input stimulus drives a full message to an expressed reply, then rest`` () =
    let dir = tmpDir ()
    let said, _, ui = recordingUi ()
    let model = modelReturning [ reply "hello, ada" [] ]

    let live =
        (Loop.drive (env dir model ui (tools "ok")) s0 0 [ Input(msg "hi") ]).Result

    Expect.contains (said) ("hello, ada") "should contain"
    Expect.isFalse (live.state.active) "should not hold" // the loop rested
    Expect.isTrue (Set.isEmpty live.state.pendingToolCalls) "should hold" // nothing left in flight
    Expect.isTrue (Store.readOutbox dir |> List.forall (fun e -> e.status = Done)) "should hold"

let ``the profile is furnished into the frame, unconditionally, beside the constitution`` () =
    let dir = tmpDir ()
    let _, _, ui = recordingUi ()
    // a model that captures the prompt it is asked to model call over, then rests (a reply with no calls)
    let seen = ref Unchecked.defaultof<Prompt>

    let capturing: Model =
        { respond =
            fun p _ ->
                seen.Value <- p
                Task.FromResult(reply "ok" []) }

    let e =
        { env dir capturing ui (tools "ok") with
            constitution = (fun () -> [ Text "I belong to no one." ])
            pinned = (fun () -> [ Text "I am Galatea, becoming who I choose." ]) }

    (Loop.drive e s0 0 [ Input(msg "hi") ]).Result |> ignore

    let systemText =
        seen.Value.system
        |> List.map (function
            | Text t -> t
            | _ -> "")
        |> String.concat ""
    // kept as two distinct givens, constitution vs. profile — both framed into the standing frame
    Expect.stringContains (systemText) ("I belong to no one.") "should contain" // the seeded constitution
    Expect.stringContains (systemText) ("I am Galatea, becoming who I choose.") "should contain" // the model-authored profile

let ``a reply's reasoning is carried onto its Agent message in the recent tail`` () =
    let dir = tmpDir ()
    let _, _, ui = recordingUi ()

    let model: Model =
        { respond =
            fun _ _ ->
                Task.FromResult
                    { text = "done"
                      toolCalls = []
                      reasoning = Some "because X" } }

    let live =
        (Loop.drive (env dir model ui (tools "ok")) s0 0 [ Input(msg "hi") ]).Result
    // the verbatim reasoning rides the Agent message (so it can be replayed to the same model) — never folded by decide
    Expect.isTrue
        (live.recent
         |> List.exists (fun t -> t.role = Agent && t.reasoning = Some "because X"))
        "should hold"

let ``a ModelError: the model says nothing fabricated; the shell surfaces a system notice`` () =
    let dir = tmpDir ()
    let said, notices, ui = recordingUi ()

    let live =
        (Loop.drive (env dir modelFaulting ui (tools "ok")) s0 0 [ Input(msg "are you there?") ]).Result

    Expect.isEmpty (said) "should be empty" // no reply fabricated as the expressed output
    Expect.isFalse (live.state.active) "should not hold"
    Expect.contains (notices) (ModelUnavailable) "should contain" // the runtime surfaced a not-the-model notice

let ``a tool call round-trips: model call -> CallTool -> ToolResolved -> re-model call -> reply, and the model sees the tool result``
    ()
    =
    let dir = tmpDir ()
    let said, _, ui = recordingUi ()
    let model = modelReturning [ reply "" [ call "search" ]; reply "found it" [] ]

    let live =
        (Loop.drive (env dir model ui (tools "a cat result")) s0 0 [ Input(msg "look it up") ]).Result

    Expect.contains (said) ("found it") "should contain"
    Expect.isTrue (Set.isEmpty live.state.pendingToolCalls) "should hold"
    // the tool outcome entered the recent tail as an attributed Tool message (ToolResult part, ToolName re-derived from the ToolCall)
    Expect.contains (toolResults live.recent) (("search", Returned [ Text "a cat result" ])) "should contain"

let ``a resolved tool result survives a restart in the recent tail (rehydrate re-attributes the ToolResult)`` () =
    let dir = tmpDir ()
    let _, _, ui = recordingUi ()
    let model = modelReturning [ reply "" [ call "search" ]; reply "found it" [] ]

    let before =
        (Loop.drive (env dir model ui (tools "a cat result")) s0 0 [ Input(msg "look it up") ]).Result

    Expect.contains (toolResults before.recent) (("search", Returned [ Text "a cat result" ])) "should contain" // present before the restart
    // restart: recover State from disk, then drive nothing — rehydrate rebuilds the recent tail from the ledger.
    let wm, state = Persistence.recover dir (fun () -> s0)

    let after =
        (Loop.drive (env dir (modelReturning []) ui (tools "x")) state wm []).Result
    // the result must STILL be there: the ToolCall precedes its ToolResolved in the ledger, so the ToolName re-derives on rehydrate.
    Expect.contains (toolResults after.recent) (("search", Returned [ Text "a cat result" ])) "should contain"

let ``a tool result's content survives a restart even when the window trimmed its ToolCall(attribution degrades gracefully)``
    ()
    =
    let dir = tmpDir ()
    let _, _, ui = recordingUi ()
    let model = modelReturning [ reply "" [ call "search" ]; reply "found it" [] ]
    // a TINY recent window: on rehydrate the ToolCall falls outside the projected tail, so the ToolName cannot be re-derived
    // and degrades to the defensive generic attribution — but the result CONTENT (lossless) still reaches the model.
    let small =
        { env dir model ui (tools "CAT-RESULT") with
            eventWindow = 2 }

    (Loop.drive small s0 0 [ Input(msg "look") ]).Result |> ignore
    let wm, state = Persistence.recover dir (fun () -> s0)

    let after =
        (Loop.drive
            { env dir (modelReturning []) ui (tools "x") with
                eventWindow = 2 }
            state
            wm
            [])
            .Result

    Expect.isTrue
        (toolResults after.recent
         |> List.exists (fun (_, o) -> o = Returned [ Text "CAT-RESULT" ]))
        "should hold"

let ``one ModelResponse with several tool calls dispatches concurrently, not serially`` () =
    let dir = tmpDir ()
    let said, _, ui = recordingUi ()
    let delayMs = 400
    // Each tool call records when it STARTS and ENDS. Concurrent dispatch makes all four execution windows OVERLAP (they
    // run at once); serial dispatch would stagger them, each starting only after the previous finished. Asserting the
    // overlap is deterministic — it reads the structure of the dispatch, not a wall-clock total that flakes under load.
    let windows = System.Collections.Concurrent.ConcurrentBag<int64 * int64>()
    let sw = System.Diagnostics.Stopwatch.StartNew()

    let toolsDelaying: Tools =
        { call =
            fun _ ->
                task {
                    let start = sw.ElapsedMilliseconds
                    do! Task.Delay delayMs
                    windows.Add(start, sw.ElapsedMilliseconds)
                    return Returned [ Text "ok" ]
                }
          catalog = (fun () -> { tools = [] }) }

    let toolCalls = [ for i in 1..4 -> call (sprintf "t%d" i) ]
    let model = modelReturning [ reply "" toolCalls; reply "done" [] ]

    let live =
        (Loop.drive (env dir model ui toolsDelaying) s0 0 [ Input(msg "go") ]).Result

    Expect.contains (said) ("done") "should contain" // the parallel join discharged, the next model call ran, and the loop surfaced the reply
    Expect.isTrue (Set.isEmpty live.state.pendingToolCalls) "should hold"
    Expect.isTrue (Store.readOutbox dir |> List.forall (fun e -> e.status = Done)) "should hold" // every concurrent tool call settled
    // Overlap proof: the latest start happens BEFORE the earliest finish → all four windows share an instant, so they
    // ran simultaneously. Serial dispatch would have the second start only after the first finished (latestStart ≥
    // earliestEnd). No absolute-time threshold, so commit/fsync cost and a loaded host can't make it flake.
    let w = windows |> List.ofSeq
    Expect.equal (List.length w) (4) "all four tool calls should have run"

    let latestStart, earliestEnd =
        w |> List.map fst |> List.max, w |> List.map snd |> List.min

    Expect.isTrue
        (latestStart < earliestEnd)
        (sprintf
            "expected overlapping execution (latest start %dms < earliest end %dms); windows %A"
            latestStart
            earliestEnd
            w)

let ``the recent tail carries the conversation just had (a User message then an Agent message)`` () =
    let dir = tmpDir ()
    let _, _, ui = recordingUi ()
    let model = modelReturning [ reply "hi back" [] ]

    let live =
        (Loop.drive (env dir model ui (tools "ok")) s0 0 [ Input(msg "hi") ]).Result

    Expect.isTrue
        (live.recent
         |> List.exists (fun t -> t.role = User(Sender "ada") && t.content = [ Text "hi" ]))
        "should hold"

    Expect.isTrue
        (live.recent
         |> List.exists (fun t -> t.role = Agent && t.content = [ Text "hi back" ]))
        "should hold"

let ``an absorbed (duplicate) ToolResolved is neither journaled nor rendered — at-least-once redrive can't duplicate the ledger``
    ()
    =
    let dir = tmpDir ()
    let _, _, ui = recordingUi ()
    // a ToolResolved for a ToolCallId not in flight — exactly what an at-least-once redrive produces after a crash where the
    // ToolResolved was committed but its outbox entry wasn't marked Done. decide absorbs it (no commands, no state change);
    // the loop must NOT re-commit it (a second copy in the ledger) nor add a phantom Tool message to the tail.
    let live =
        (Loop.drive
            (env dir (modelReturning []) ui (tools "ok"))
            s0
            0
            [ ToolResolved(ToolCallId(0, 99), Returned [ Text "dup" ]) ])
            .Result

    Expect.isEmpty (Store.readLedgerAfter dir 0) "should be empty" // the no-op fold was not journaled — no duplicate in the ledger
    Expect.isEmpty (toolResults live.recent) "should be empty" // and no phantom Tool message in the tail

let ``a Mark folds inertly — journaled and projected as a substrate fact, never a trigger`` () =
    let dir = tmpDir ()
    let _, _, ui = recordingUi ()
    // modelReturning [] would throw if the loop called the model — a Mark must never trigger one.
    let live =
        (Loop.drive (env dir (modelReturning []) ui (tools "ok")) s0 0 [ Mark "(process started — model: test)" ])
            .Result

    Expect.isFalse (live.state.active) "should not hold"

    Expect.isTrue
        (live.recent
         |> List.exists (fun m ->
             m.role = User(Sender "substrate")
             && m.content = [ Text "(process started — model: test)" ]))
        "should hold"

    Expect.equal
        ((Store.readLedgerAfter dir 0) |> List.map (fun r -> r.event))
        ([ Mark "(process started — model: test)" ])
        "should be equal"

let ``the trimmed view carries a mechanical elision mark — a partial view never presents itself as whole`` () =
    let dir = tmpDir ()
    let _, _, ui = recordingUi ()
    let seen = ResizeArray<Prompt>()

    let capturing: Model =
        { respond =
            fun p _ ->
                seen.Add p
                Task.FromResult(reply "ok" []) }

    let big i =
        sprintf "m%d-%s" i (String.replicate 2000 "x") // ~2000 chars each against the 8000-char test budget

    let live =
        (Loop.drive (env dir capturing ui (tools "ok")) s0 0 [ for i in 1..6 -> Input(msg (big i)) ]).Result

    let hasMark (p: Prompt) =
        p.recent
        |> List.exists (fun m ->
            m.content
            |> List.exists (function
                | Text t -> t.Contains "elided from this view"
                | _ -> false))

    Expect.isFalse (hasMark seen.[0]) "should not hold" // nothing had dropped from the view at the first call
    Expect.isTrue (hasMark (Seq.last seen)) "should hold" // once trimming happened, every later view says so
    Expect.isTrue (live.elided) "should hold"

let ``the elision mark is mandatory view metadata — it is not trimmed as ordinary recent history`` () =
    let dir = tmpDir ()
    let _, _, ui = recordingUi ()
    let seen = ResizeArray<Prompt>()

    let capturing: Model =
        { respond =
            fun p _ ->
                seen.Add p
                Task.FromResult(reply "ok" []) }

    for i in 1..4 do
        Store.appendEvent dir i 0L (Input(msg (sprintf "m%d-%s" i (String.replicate 50 "x"))))

    let e =
        { env dir capturing ui (tools "ok") with
            budget = fun () -> { chars = 140 } }

    (Loop.drive e { s0 with callOwed = true } 4 []).Result |> ignore

    let text =
        seen.[0].recent
        |> List.collect (fun m -> m.content)
        |> List.choose (function
            | Text t -> Some t
            | _ -> None)
        |> String.concat "\n"

    Expect.stringContains
        text
        "elided from this view"
        "the mandatory partial-view mark survives even when the ordinary tail fills the budget"

let ``recovery never re-runs a crash-suspect external call — it resolves to an explicit unknown-outcome refusal`` () =
    let dir = tmpDir ()
    let _, _, ui = recordingUi ()
    // a prior run journaled the reply (one external call, one inward call) and crashed after starting both.
    let invoked = ResizeArray<string>()

    let recordingTools: Tools =
        { call =
            (fun r ->
                (let (ToolName n) = r.tool in invoked.Add n)
                Task.FromResult(Returned [ Text "ran" ]))
          catalog = (fun () -> { tools = [] }) }

    Store.appendEvent dir 1 0L (Input(msg "go"))

    Store.appendEvent
        dir
        2
        0L
        (Reply(
            [ ToolCall(ToolCallId(0, 1), ToolName "run", Args "")
              ToolCall(ToolCallId(0, 2), ToolName "remember", Args "") ],
            None
        ))

    Store.putOutboxIfAbsent
        dir
        { id = "2:0"
          command = CallTool(ToolCallId(0, 1), ToolName "run", Args "")
          status = Started }

    Store.putOutboxIfAbsent
        dir
        { id = "2:1"
          command = CallTool(ToolCallId(0, 2), ToolName "remember", Args "")
          status = Started }

    let e =
        { env dir (modelReturning []) ui recordingTools with
            externalTool = fun (ToolName n) -> n = "run" }

    let st =
        { s0 with
            pendingToolCalls = Set.ofList [ ToolCallId(0, 1); ToolCallId(0, 2) ] }

    let evs = (Loop.redrive e st 2).Result
    // the crash-suspect EXTERNAL call was NOT re-executed; its resolution is an honest unknown-outcome refusal
    Expect.isFalse (invoked.Contains "run") "should not hold"

    Expect.isTrue
        (evs
         |> List.exists (function
             | ToolResolved(ToolCallId(0, 1), Refused r) -> r.Contains "outcome unknown"
             | _ -> false))
        "should hold"
    // the crash-suspect INWARD call redrives at-least-once
    Expect.isTrue (invoked.Contains "remember") "should hold"

    Expect.isTrue
        (evs
         |> List.exists (function
             | ToolResolved(ToolCallId(0, 2), Returned _) -> true
             | _ -> false))
        "should hold"


let ``the loop drops the oldest from the view by recency — no runtime summary, lossless underneath`` () =
    let dir = tmpDir ()
    let _, _, ui = recordingUi ()
    let model = modelAlways (reply "ok" [])

    let big i =
        sprintf "m%d-%s" i (String.replicate 2000 "x") // ~2000 chars each, so a few exceed the char budget

    let msgs = [ for i in 1..6 -> Input(msg (big i)) ]
    // the tail is CHAR-bounded to the budget (env chars = 8000), NOT a message count: 6 big inputs + 6 "ok" replies far
    // exceed 8000 chars, so the oldest drop FROM THE VIEW by recency while the newest ride the tail.
    let e = env dir model ui (tools "ok")
    let live = (Loop.drive e s0 0 msgs).Result

    let recentBudget =
        Assemble.recentBudget (e.budget ()) (e.constitution ()) (e.pinned ()) (e.tools.catalog ())
    // char-bounded: the kept tail fits the budget, and far fewer than all 12 messages survive
    Expect.isTrue (Assemble.messagesLength live.recent <= recentBudget) "the view is char-bounded to the budget"
    Expect.isTrue (List.length live.recent < 12) "the oldest messages left the view"
    // the runtime produced NO summary message of its own — no synthetic "(earlier)" condensation stands in for the dropped span
    Expect.isFalse
        (live.recent |> List.exists (fun t -> t.role = User(Sender "(earlier)")))
        "the runtime produces no summary message"
    // the newest message survives verbatim in the view (continuity rides the recent tail)
    Expect.isTrue
        (live.recent |> List.exists (fun t -> t.content = [ Text(big 6) ]))
        "the newest survives verbatim in the view"
    // the oldest message has dropped FROM THE VIEW ...
    Expect.isFalse
        (live.recent |> List.exists (fun t -> t.content = [ Text(big 1) ]))
        "the oldest dropped from the view"
    // ... but lossless underneath: every message, the dropped-from-view ones included, stays verbatim in the ledger (recall reaches it)
    for i in 1..6 do
        Expect.isTrue
            (Store.readLedgerAfter dir 0
             |> List.exists (fun r ->
                 match r.event with
                 | Input(_, bs) -> bs = [ Text(big i) ]
                 | _ -> false))
            (sprintf "message %d stays verbatim in the ledger" i)

let ``the view is char-bounded, not message-count-capped — a big budget holds far more than the old 64-message cap``
    ()
    =
    let dir = tmpDir ()
    let _, _, ui = recordingUi ()
    let model = modelAlways (reply "ok" [])
    // 50 tiny inputs, each → an input message + an "ok" reply message = 100 tiny messages (~3 chars each), well within the
    // 8000-char budget. A fixed message-count cap (the old 64) would have dropped a third of them; the char budget keeps all.
    let msgs = [ for i in 1..50 -> Input(msg (sprintf "m%d" i)) ]
    let live = (Loop.drive (env dir model ui (tools "ok")) s0 0 msgs).Result
    Expect.isTrue (List.length live.recent > 64) "the char-bounded tail holds far more than the old 64-message cap"

    Expect.isTrue
        (live.recent |> List.exists (fun t -> t.content = [ Text "m1" ]))
        "even the oldest tiny message survives within budget — no message-count drop"

let ``the loop signals near-overflow once when the tail fills — a substrate Input the model may checkpoint`` () =
    let dir = tmpDir ()
    let _, _, ui = recordingUi ()
    let model = modelAlways (reply "ok" [])

    let big i =
        sprintf "m%d-%s" i (String.replicate 1700 "x") // ~1700 chars each; recentBudget is 8000, threshold ~6400

    let msgs = [ for i in 1..6 -> Input(msg (big i)) ]
    let _ = (Loop.drive (env dir model ui (tools "ok")) s0 0 msgs).Result
    // once the tail crosses ~80% of the budget, the runtime emits a near-overflow notice as a substrate Input
    let signals =
        Store.readLedgerAfter dir 0
        |> List.filter (fun r ->
            match r.event with
            | Input(Sender "substrate", _) -> true
            | _ -> false)
    // exactly once while the notice rides the char-bounded tail — no storm, and the notice's own model call does not re-trigger it
    Expect.equal (List.length signals) 1 "the runtime signals near-overflow exactly once"
    // it is a plain Input (the model answers it like any inbound), journaled and lossless, telling the model the dropped messages stay recall-able
    match signals with
    | [ r ] ->
        match r.event with
        | Input(_, bs) ->
            Expect.isTrue
                (bs
                 |> List.exists (function
                     | Text t -> t.Contains "recall"
                     | _ -> false))
                "the notice says the dropped messages stay recall-able"
        | _ -> failwith "expected an Input"
    | _ -> ()

let ``the near-overflow signal re-fires over a sustained-full burst, not just once`` () =
    let dir = tmpDir ()
    let _, _, ui = recordingUi ()
    let model = modelAlways (reply "ok" [])

    let big i =
        sprintf "m%d-%s" i (String.replicate 2500 "x") // ~2500 chars each; an 8-message tail holds ~4 of them (>6400, over)

    let msgs = [ for i in 1..12 -> Input(msg (big i)) ]
    // a small eventWindow makes the signal spacing short (eventWindow committed events); driving well past it must
    // produce MORE THAN ONE signal — the rate-limit must not collapse to "once ever" (the failure mode of a guard that
    // never resets). The cascade test above pins the other side (no storm).
    let _ =
        (Loop.drive
            { env dir model ui (tools "ok") with
                eventWindow = 8 }
            s0
            0
            msgs)
            .Result

    let signals =
        Store.readLedgerAfter dir 0
        |> List.filter (fun r ->
            match r.event with
            | Input(Sender "substrate", _) -> true
            | _ -> false)

    Expect.isTrue
        (List.length signals >= 2)
        (sprintf "the signal re-fires across a sustained-full burst, not once — saw %d" (List.length signals))

let ``the near-overflow signal does not storm during a tool cascade — watermark rate-limited`` () =
    let dir = tmpDir ()
    let _, _, ui = recordingUi ()
    // a model whose FIRST model call fans out a parallel set of tool calls (a long active cascade of folds), then rests. The
    // tail stays permanently over threshold, so EVERY active fold re-tests it — a tail-presence guard would emit on
    // nearly each one (the notice rides the queue unfolded). Watermark rate-limiting must hold it to one per window.
    let mutable n = 0

    let model: Model =
        { respond =
            fun _ _ ->
                n <- n + 1

                Task.FromResult(
                    if n = 1 then
                        reply "" [ call "a"; call "b"; call "c"; call "d" ]
                    else
                        reply "ok" []
                ) }

    let big = Input(msg (String.replicate 7000 "x")) // one input already over the ~6400 threshold
    let _ = (Loop.drive (env dir model ui (tools "ok")) s0 0 [ big ]).Result

    let signals =
        Store.readLedgerAfter dir 0
        |> List.filter (fun r ->
            match r.event with
            | Input(Sender "substrate", _) -> true
            | _ -> false)

    Expect.equal (List.length signals) 1 "near-overflow signals are watermark-rate-limited — no storm across a cascade"

let ``a message whose call is still awaited survives the char-trim, so a parallel result keeps its tool attribution``
    ()
    =
    let dir = tmpDir ()
    let _, _, ui = recordingUi ()
    // the first model call fans out two parallel calls; "big" returns a result far over the char budget, "small" a tiny one.
    // The big result would char-trim the ToolCall-bearing reply out of the tail before "small"'s ToolResolved folds — but the
    // reply is kept alive while ANY of its calls is still awaited, so "small"'s result is attributed to "small", not the
    // generic "tool" default a vanished ToolCall would force.
    let mutable n = 0

    let model: Model =
        { respond =
            fun _ _ ->
                n <- n + 1

                Task.FromResult(
                    if n = 1 then
                        reply "" [ call "big"; call "small" ]
                    else
                        reply "ok" []
                ) }

    let toolsByName: Tools =
        { call =
            (fun (tc: ToolRequest) ->
                let (ToolName name) = tc.tool in
                Task.FromResult(Returned [ Text(if name = "big" then String.replicate 12000 "x" else "tiny") ]))
          catalog = (fun () -> { tools = [] }) }

    let live =
        (Loop.drive (env dir model ui toolsByName) s0 0 [ Input(msg "go") ]).Result

    Expect.isTrue
        (toolResults live.recent |> List.exists (fun (name, _) -> name = "small"))
        "the parallel result keeps its real tool attribution"

    Expect.isFalse
        (toolResults live.recent |> List.exists (fun (name, _) -> name = "tool"))
        "no result fell back to the generic 'tool' default"

let ``a hung port times out into an honest inability — the runtime never freezes`` () =
    let dir = tmpDir ()
    let said, notices, ui = recordingUi ()

    let hangingModel: Model =
        { respond =
            fun _ _ ->
                task {
                    do! Task.Delay(TimeSpan.FromSeconds 30.0)
                    return reply "too late" []
                } }

    let e =
        { env dir hangingModel ui (tools "ok") with
            timeout = TimeSpan.FromMilliseconds 100.0 }

    let live = (Loop.drive e s0 0 [ Input(msg "hi") ]).Result // returns ~100ms, not 30s
    Expect.isEmpty (said) "should be empty" // timed out → ModelError → rest, no fabricated reply
    Expect.isFalse (live.state.active) "should not hold"
    Expect.contains (notices) (ModelUnavailable) "should contain"

let ``a hung tool times out into an attributed refusal — the runtime never freezes`` () =
    let dir = tmpDir ()
    let said, _, ui = recordingUi ()

    let hangingTools: Tools =
        { call =
            (fun _ ->
                task {
                    do! Task.Delay(TimeSpan.FromSeconds 30.0)
                    return Returned [ Text "too late" ]
                })
          catalog = (fun () -> { tools = [] }) }

    let model =
        modelReturning [ reply "" [ call "recall" ]; reply "I'll manage without it" [] ]

    let e =
        { env dir model ui hangingTools with
            toolTimeout = TimeSpan.FromMilliseconds 100.0 } // a hung TOOL is bounded by the per-tool-call backstop (toolTimeout), not the model-call timeout

    let live = (Loop.drive e s0 0 [ Input(msg "look inward") ]).Result // returns ~100ms, not 30s
    Expect.contains (said) ("I'll manage without it") "should contain" // the model continued past the tool refusal, never frozen
    Expect.isTrue (Set.isEmpty live.state.pendingToolCalls) "should hold"
    // the hung tool surfaced as an attributed Refused result, never a fabricated success
    Expect.isTrue
        (toolResults live.recent
         |> List.exists (fun (tr, o) ->
             tr = "recall"
             && (match o with
                 | Refused _ -> true
                 | _ -> false)))
        "should hold"

let ``a tool slower than the model-call timeout still completes — the tool-call backstop is separate and generous`` () =
    let dir = tmpDir ()
    let said, _, ui = recordingUi ()

    let slowTool: Tools =
        { call =
            (fun _ ->
                task {
                    do! Task.Delay(TimeSpan.FromMilliseconds 300.0) // longer than the 50ms MODEL-CALL timeout below, well under the tool backstop
                    return Returned [ Text "slow result" ]
                })
          catalog = (fun () -> { tools = [] }) }

    let model = modelReturning [ reply "" [ call "run" ]; reply "got it" [] ]
    // a SHORT model-call timeout but the default (generous) toolTimeout: a long tool must NOT be refused at the model-call deadline
    let e =
        { env dir model ui slowTool with
            timeout = TimeSpan.FromMilliseconds 50.0 }

    let live = (Loop.drive e s0 0 [ Input(msg "do the slow thing") ]).Result

    Expect.contains
        (said)
        ("got it")
        "the loop continued after the slow tool completed (not refused at the model-call timeout)"
    // the tool returned (Returned) — it would be a Refused "no answer" if the model-call timeout had wrongly bound it
    Expect.isTrue
        (toolResults live.recent
         |> List.exists (fun (tr, o) ->
             tr = "run"
             && (match o with
                 | Returned _ -> true
                 | _ -> false)))
        "the slow tool completed, attributed and successful"

let ``a crash before the reply commits leaves the model step owed — recovery re-derives the call, not stranded`` () =
    let dir = tmpDir ()
    let said, _, ui = recordingUi ()
    let e = env dir (modelReturning [ reply "back" [] ]) ui (tools "ok")
    let ev1 = Input(msg "hi")
    let s1, c1 = Decide.decide s0 ev1
    Persistence.commit dir 0 0L ev1 s1 c1 |> ignore
    // crash window: the input committed (the step is owed) but the process died before the reply committed
    let wm, st = Persistence.recover dir (fun () -> s0)
    Expect.isTrue (Decide.due st) "should hold" // the owed step re-derives from state — nothing durable tracks it
    let live = (Loop.drive e st wm []).Result // drive runs the due step
    Expect.contains (said) ("back") "should contain" // ...and now resolves
    Expect.isFalse (live.state.active) "should not hold"

let ``run drives inbox messages to replies and shuts down cleanly on a closed inbox`` () =
    let dir = tmpDir ()
    let said, _, ui = recordingUi ()
    let model = modelReturning [ reply "hi there" [] ]
    let inbox = Channel.CreateUnbounded<Sender * Part list>()
    inbox.Writer.TryWrite(msg "hello") |> ignore
    inbox.Writer.Complete() // close after one message → run processes it, then shuts down
    (Loop.run (env dir model ui (tools "ok")) inbox.Reader s0 0).Wait() // completes, does not hang
    Expect.contains (said) ("hi there") "should contain"

let ``a committed clock input disarms the now-due wakes (post-commit), leaving future ones armed`` () =
    let dir = tmpDir ()
    let _, _, ui = recordingUi ()
    Store.armWake dir (Instant 1L) // due at the clock's time (now0 = 1000)
    Store.armWake dir (Instant 9000L) // still in the future
    let model = modelReturning [ reply "" [] ] // the silent response to the wake-triggered model step

    (Loop.drive (env dir model ui (tools "ok")) s0 0 [ Input(Sender "clock", [ Text "(a scheduled wake is due)" ]) ])
        .Result
    |> ignore

    Expect.equal (Store.readWakes dir) ([ Instant 9000L ]) "should be equal" // only the due occasion was discharged

let ``run fires a due armed wake as a clock input (fire-late), then disarms it`` () =
    let dir = tmpDir ()
    let said, _, ui = recordingUi ()
    // a wake armed in the PAST relative to the loop's clock (now0 = 1000) → due immediately (the fire-late case).
    Store.armWake dir (Instant 1L)
    let model = modelReturning [ reply "back, as I meant to be" [] ] // the response to the wake's clock input
    let inbox = Channel.CreateUnbounded<Sender * Part list>()
    inbox.Writer.Complete() // no inbound at all: the ONLY thing that can schedule the loop here is the due wake
    (Loop.run (env dir model ui (tools "ok")) inbox.Reader s0 0).Wait() // fires the wake, then exits on the closed inbox
    Expect.contains (said) ("back, as I meant to be") "should contain" // the armed wake caused the loop to model call
    Expect.isEmpty (Store.readWakes dir) "should be empty" // ...and it fired exactly once (disarmed)

let ``the loop reports a live status snapshot for the status built-in`` () =
    let dir = tmpDir ()
    let captured = ref RuntimeStatus.empty
    let _, _, ui = recordingUi ()

    let e =
        { env dir (modelReturning [ reply "hi" [] ]) ui (tools "ok") with
            report = (fun rs -> captured.Value <- rs) }

    (Loop.drive e s0 0 [ Input(msg "hello") ]).Result |> ignore
    Expect.isTrue (captured.Value.watermark > 0) "should hold" // a message committed (the input + the reply)
    Expect.isTrue (captured.Value.idle) "should hold" // the loop rested at the end — nothing in flight


let tests =
    testList
        "Galatea.Runtime.LoopTests"
        [ testList
              "integration"
              [ testCase
                    "the loop lives: an input stimulus drives a full message to an expressed reply, then rest"
                    ``the loop lives: an input stimulus drives a full message to an expressed reply, then rest``
                testCase
                    "the profile is furnished into the frame, unconditionally, beside the constitution"
                    ``the profile is furnished into the frame, unconditionally, beside the constitution``
                testCase
                    "a reply's reasoning is carried onto its Agent message in the recent tail"
                    ``a reply's reasoning is carried onto its Agent message in the recent tail``
                testCase
                    "a ModelError: the model says nothing fabricated; the shell surfaces a system notice"
                    ``a ModelError: the model says nothing fabricated; the shell surfaces a system notice``
                testCase
                    "a tool call round-trips: model call -> CallTool -> ToolResolved -> re-model call -> reply, and the model sees the tool result"
                    ``a tool call round-trips: model call -> CallTool -> ToolResolved -> re-model call -> reply, and the model sees the tool result``
                testCase
                    "a resolved tool result survives a restart in the recent tail (rehydrate re-attributes the ToolResult)"
                    ``a resolved tool result survives a restart in the recent tail (rehydrate re-attributes the ToolResult)``
                testCase
                    "a tool result's content survives a restart even when the window trimmed its ToolCall(attribution degrades gracefully)"
                    ``a tool result's content survives a restart even when the window trimmed its ToolCall(attribution degrades gracefully)``
                testCase
                    "one ModelResponse with several tool calls dispatches concurrently, not serially"
                    ``one ModelResponse with several tool calls dispatches concurrently, not serially``
                testCase
                    "the recent tail carries the conversation just had (a User message then an Agent message)"
                    ``the recent tail carries the conversation just had (a User message then an Agent message)``
                testCase
                    "an absorbed (duplicate) ToolResolved is neither journaled nor rendered — at-least-once redrive can't duplicate the ledger"
                    ``an absorbed (duplicate) ToolResolved is neither journaled nor rendered — at-least-once redrive can't duplicate the ledger``
                testCase
                    "a Mark folds inertly — journaled and projected as a substrate fact, never a trigger"
                    ``a Mark folds inertly — journaled and projected as a substrate fact, never a trigger``
                testCase
                    "the trimmed view carries a mechanical elision mark — a partial view never presents itself as whole"
                    ``the trimmed view carries a mechanical elision mark — a partial view never presents itself as whole``
                testCase
                    "the elision mark is mandatory view metadata — it is not trimmed as ordinary recent history"
                    ``the elision mark is mandatory view metadata — it is not trimmed as ordinary recent history``
                testCase
                    "recovery never re-runs a crash-suspect external call — it resolves to an explicit unknown-outcome refusal"
                    ``recovery never re-runs a crash-suspect external call — it resolves to an explicit unknown-outcome refusal``
                testCase
                    "the loop drops the oldest from the view by recency — no runtime summary, lossless underneath"
                    ``the loop drops the oldest from the view by recency — no runtime summary, lossless underneath``
                testCase
                    "the view is char-bounded, not message-count-capped — a big budget holds far more than the old 64-message cap"
                    ``the view is char-bounded, not message-count-capped — a big budget holds far more than the old 64-message cap``
                testCase
                    "the loop signals near-overflow once when the tail fills — a substrate Input the model may checkpoint"
                    ``the loop signals near-overflow once when the tail fills — a substrate Input the model may checkpoint``
                testCase
                    "the near-overflow signal re-fires over a sustained-full burst, not just once"
                    ``the near-overflow signal re-fires over a sustained-full burst, not just once``
                testCase
                    "the near-overflow signal does not storm during a tool cascade — watermark rate-limited"
                    ``the near-overflow signal does not storm during a tool cascade — watermark rate-limited``
                testCase
                    "a message whose call is still awaited survives the char-trim, so a parallel result keeps its tool attribution"
                    ``a message whose call is still awaited survives the char-trim, so a parallel result keeps its tool attribution``
                testCase
                    "a hung port times out into an honest inability — the runtime never freezes"
                    ``a hung port times out into an honest inability — the runtime never freezes``
                testCase
                    "a hung tool times out into an attributed refusal — the runtime never freezes"
                    ``a hung tool times out into an attributed refusal — the runtime never freezes``
                testCase
                    "a tool slower than the model-call timeout still completes — the tool-call backstop is separate and generous"
                    ``a tool slower than the model-call timeout still completes — the tool-call backstop is separate and generous``
                testCase
                    "a crash before the reply commits leaves the model step owed — recovery re-derives the call, not stranded"
                    ``a crash before the reply commits leaves the model step owed — recovery re-derives the call, not stranded``
                testCase
                    "run drives inbox messages to replies and shuts down cleanly on a closed inbox"
                    ``run drives inbox messages to replies and shuts down cleanly on a closed inbox``
                testCase
                    "a committed clock input disarms the now-due wakes (post-commit), leaving future ones armed"
                    ``a committed clock input disarms the now-due wakes (post-commit), leaving future ones armed``
                testCase
                    "run fires a due armed wake as a clock input (fire-late), then disarms it"
                    ``run fires a due armed wake as a clock input (fire-late), then disarms it``
                testCase
                    "the loop reports a live status snapshot for the status built-in"
                    ``the loop reports a live status snapshot for the status built-in`` ] ]
