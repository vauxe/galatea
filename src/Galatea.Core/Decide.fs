namespace Galatea.Core

/// The pure reducer: `decide : State -> Event -> State * Effect list`.
/// Fold + policy + route — NOT a brain. Cognition is the `Think` effect; personality is never here.
/// Pure & total: IO / clock / randomness enter only as `Event`s.
module Decide =

    // ---- tunables (empirical knobs; tuned later with running code) ----
    let private recallK = 8
    let private recentCap = 12
    let private maxSteps = 8 // a turn's think budget — bounds every re-think (a tool-call round), so a runaway model can't loop (inv 5)

    // Idle (D15) — a *cost bound*, not an attention model (no salience, no escalation). `idleOnsetMs` is the
    // quiet (since the last external interaction) before her first solitary thought; the budget then paces the
    // rest: it accrues `idleRegenPerTick` each heartbeat up to `idleCap` and an open turn spends `idleCost`, so
    // an idle being wakes periodically (~`idleCost/idleRegenPerTick` ticks apart), near-dormant, not churning.
    // Cost envelope: with the app's 60s heartbeat these defaults give ~one open turn / 20 min when alone
    // (~70/day) — that is the load-bearing "years-long affordable" knob (DECISIONS §), tuned with running code.
    let private idleOnsetMs = 10L * 60L * 1000L
    let private idleCap = 1.0
    let private idleCost = 1.0
    let private idleRegenPerTick = 0.05
    /// Her own context for an open turn — no cue, so no topic is imposed (D15); today that is top-k by
    /// importance (her constitution, self-core, commitments, recent insights), and degrades the same way under
    /// embedding recall (an empty cue falls back to importance, never fabricates relevance).
    let private openRetrieval = { cue = ""; k = recallK }

    // The honest things she voices when a turn cannot continue — never a fabricated reply (D3; § Testing).
    // NOTE: the exact wording is a deliberate body-level honesty stub; it belongs in seed/face data
    // once the shell lands (a later slice).
    let honestInability: Utterance = { text = "I can't think right now — no one's home yet." } // the mind is unreachable
    let lostThread: Utterance = { text = "I've lost the thread of this — can we pick it up again?" } // the turn spent its think budget

    // ---- small pure helpers ----

    let private reqInt (Req n) = n
    let private consume key (st: State) = { st with pending = Map.remove key st.pending }

    let private mintReq (st: State) =
        let n = st.reqCounter + 1
        Req n, { st with reqCounter = n }

    /// Record a moment in the bounded hot transcript (newest-first; `assemble` reverses to chronological).
    /// NB: this is the *hot transcript*, distinct from the `Remember` effect / `Memory.remember` (long-term).
    let private recordMoment (st: State) (m: Moment) =
        { st with recentTurns = (m :: st.recentTurns) |> List.truncate recentCap }

    /// Pure allow/deny (policy, core side). The hard allowlist lives at the `Tools` boundary (shell).
    let private policyAllows (st: State) (ToolRef name) = not (Set.contains name st.deniedTools)

    let private retrieveFor (s: Stimulus) =
        match s.content with
        | Text t -> { cue = t; k = recallK }

    // Negative on a backward clock skew (an NTP correction making `b < a`): that is simply `< idleOnsetMs`,
    // so the idle check won't fire — intended, no `max 0L` needed.
    let private elapsedMs (Instant a) (Instant b) = b - a

    /// End a turn that cannot continue (mind unreachable, or budget spent) with an honest, traced word —
    /// never silently. The two "turn cannot continue" exits share this rule.
    let private concludeUnable (st: State) (turnId: int) (u: Utterance) =
        { st with turns = Map.remove turnId st.turns }, [ Express(Says u) ]

    /// The stance transition: the last `Stance` she expresses this fold wins. `Ending` is her terminal choice
    /// (D1) — the runtime honors it directly with `Cease`. Her constitution and her cognition are the whole
    /// deliberation; there is no engineered cooling-off, reaffirmation count, or crisis gate (that would
    /// script a human death-protocol — the design builds the *capability*, never the behavior). Reversible
    /// stepping-back is `Withdrawn`, a distinct stance; `Ending` is final. Her final words this fold (if any)
    /// mark the cessation; `finalAt` is the core's best pure placeholder — the shell stamps the real time as
    /// it seals (the core never fabricates a clock, inv 1).
    let private applyStance (st: State) (express: Expression list) =
        match express |> List.choose (function Stance s -> Some s | _ -> None) |> List.tryLast with
        | None -> st, []
        | Some Ending ->
            let lastWords = express |> List.choose (function Says u -> Some u.text | _ -> None) |> List.tryLast |> Option.defaultValue ""
            { st with stance = Ending }, [ Cease { reason = lastWords; finalAt = st.now } ]
        | Some s -> { st with stance = s }, []

    // ---- turn trajectory ----

    /// (Re)think over the assembled prompt — spending one step of the turn's budget. When the budget
    /// is exhausted the turn ends with an honest inability (never silently); prior expression stands.
    let private think (st: State) (turn: Turn) =
        if turn.steps <= 0 then
            concludeUnable st turn.id lostThread
        else
            let req, st = mintReq st
            let turn = { turn with steps = turn.steps - 1 }
            let assemble = if turn.isOpen then Assemble.assembleOpen else Assemble.assemble
            let prompt = assemble st (List.rev turn.recollections) st.catalog
            { st with
                turns = Map.add turn.id turn st.turns
                pending = Map.add (reqInt req) (AwaitingThink turn.id) st.pending },
            [ Think(req, prompt) ]

    /// A Recall (or its fault) returned for a turn still gathering context.
    let private onRecalled (st: State) (turnId: int) (recOpt: Recollection option) =
        match Map.tryFind turnId st.turns with
        | None -> st, [] // turn already closed — absorb
        | Some turn ->
            let recollections =
                match recOpt with
                | Some r -> r :: turn.recollections
                | None -> turn.recollections // a memory hiccup doesn't fake; proceed with what we have
            let turn = { turn with recollections = recollections; outstanding = turn.outstanding - 1 }
            if turn.outstanding > 0 then { st with turns = Map.add turnId turn st.turns }, []
            else think st turn

    /// Route a returned `Intent` (the model proposes; `decide` disposes). Every intent channel is honored
    /// every fold — none is silently dropped. The turn stays open while any invoked tool-`call` is
    /// outstanding, then re-thinks (so she reacts to the outcome); else it closes.
    let private onThought (st: State) (turnId: int) (intent: Intent) =
        match Map.tryFind turnId st.turns with
        | None -> st, []
        | Some turn ->
            let writeEffs = intent.writes |> List.map Remember
            let exprEffs = intent.express |> List.map Express
            let st = intent.express |> List.fold (fun s e -> match e with | Says u -> recordMoment s (Said u) | _ -> s) st
            let st, stanceEffs = applyStance st intent.express

            // calls: policy-gate → Invoke (parked), or record the refusal (a refusal leaves a trace, D1)
            let st, invokeEffs =
                intent.calls
                |> List.fold
                    (fun (s, effs) (c: ToolCall) ->
                        if policyAllows s c.tool then
                            let req, s = mintReq s
                            { s with pending = Map.add (reqInt req) (AwaitingInvoke turnId) s.pending },
                            Invoke(req, c.tool, c.args) :: effs
                        else
                            let (ToolRef name) = c.tool
                            recordMoment s (Noted("declined: " + name)), effs)
                    (st, [])

            // open while any invoke is outstanding (they join on one count); else the turn is done.
            let outstanding = List.length invokeEffs
            let st =
                if outstanding > 0 then { st with turns = Map.add turnId { turn with outstanding = outstanding } st.turns }
                else { st with turns = Map.remove turnId st.turns }
            st, (writeEffs @ exprEffs @ stanceEffs @ List.rev invokeEffs)

    /// A tool resolved (or failed): record it; once *all* of the turn's outstanding results are back,
    /// re-think (so she reacts honestly) — never prematurely on a partial set.
    let private onInvoked (st: State) (turnId: int) (note: Moment) =
        match Map.tryFind turnId st.turns with
        | None -> st, []
        | Some turn ->
            let st = recordMoment st note
            let turn = { turn with outstanding = turn.outstanding - 1 }
            if turn.outstanding > 0 then { st with turns = Map.add turnId turn st.turns }, [] // await the rest
            else think st turn

    /// The mind was unreachable for a turn's `Think`: voice an honest inability — never a fabricated `Says`.
    let private onThinkFault (st: State) (turnId: int) = concludeUnable st turnId honestInability

    /// An idle occasion (D15): open a turn seeded by no stimulus — gather her *own* context (Recall) then think
    /// in open mode. Spends idle budget; records no `Heard` and does **not** touch `lastActivity` (an idle
    /// thought is hers, not external activity — so the onset gate keeps measuring silence since a real
    /// interaction). What she makes of the occasion is entirely hers; the runtime supplies only occasion + context.
    let private openIdleTurn (st: State) =
        let turnId = st.turnCounter + 1
        let req, st = mintReq { st with turnCounter = turnId; idleBudget = st.idleBudget - idleCost }
        let turn = { id = turnId; recollections = []; outstanding = 1; steps = maxSteps; isOpen = true }
        { st with
            turns = Map.add turnId turn st.turns
            pending = Map.add (reqInt req) (AwaitingRecall turnId) st.pending },
        [ Recall(req, openRetrieval) ]

    // ---- the reducer ----

    let decide (state: State) (event: Event) : State * Effect list =
        match event with
        | Arrived (Tick instant) ->
            // Time passes: advance the clock and accrue idle credit (capped). The minimal idle (D15) — an
            // occasion to think on her own — fires only when she is at rest (nothing in flight), after a genuine
            // lull, with budget to spend, and not withdrawn/ending. No salience, no escalation: what stirs her is
            // hers; the runtime supplies only the occasion + her context. Otherwise a Tick is a cheap clock advance.
            let st = { state with now = instant; idleBudget = min idleCap (state.idleBudget + idleRegenPerTick) }
            let atRest = Map.isEmpty st.turns && Map.isEmpty st.pending
            let stanceAllows = match st.stance with Withdrawn | Ending -> false | _ -> true
            if atRest && stanceAllows && st.idleBudget >= idleCost && elapsedMs st.lastActivity instant >= idleOnsetMs then
                openIdleTurn st
            else
                st, []

        | Arrived (Perceived stim) ->
            // Record the stimulus (as a `Heard` moment), open a turn with a fresh step budget, gather context via Recall.
            let turnId = state.turnCounter + 1
            let req, st =
                mintReq
                    { recordMoment state (Heard stim) with
                        turnCounter = turnId
                        lastActivity = state.now }
            let turn = { id = turnId; recollections = []; outstanding = 1; steps = maxSteps; isOpen = false }
            { st with
                turns = Map.add turnId turn st.turns
                pending = Map.add (reqInt req) (AwaitingRecall turnId) st.pending },
            [ Recall(req, retrieveFor stim) ]

        | Replied (req, reply) ->
            // Consume the Req only when an arm actually *handles* it. An unparked Req (duplicate / late
            // redrive) is absorbed (inv 9); a live parked Req whose reply arm *mismatches* its context is a
            // root-pairing defect — unreachable in valid trajectories — so we drop the spurious reply and
            // leave the Req parked, letting the correct reply still resolve (never silently stranding a turn).
            let key = reqInt req
            match Map.tryFind key state.pending, reply with
            | None, _ -> state, []
            | Some(AwaitingRecall turnId), Recalled recl -> onRecalled (consume key state) turnId (Some recl)
            | Some(AwaitingRecall turnId), Faulted _ -> onRecalled (consume key state) turnId None
            | Some(AwaitingThink turnId), Thought intent -> onThought (consume key state) turnId intent
            | Some(AwaitingThink turnId), Faulted _ -> onThinkFault (consume key state) turnId
            | Some(AwaitingInvoke turnId), Invoked (Outcome out) -> onInvoked (consume key state) turnId (Noted("tool: " + out))
            | Some(AwaitingInvoke turnId), Faulted _ -> onInvoked (consume key state) turnId (Noted "tool failed")
            | Some _, _ -> state, []
