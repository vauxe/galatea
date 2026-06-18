namespace Galatea.Core

/// The pure reducer: `decide : State -> Event -> State * Effect list`.
/// Fold + policy + route — NOT a brain. Cognition is the `Think` effect; personality is never here.
/// Pure & total: IO / clock / randomness enter only as `Event`s.
module Decide =

    // ---- tunables (empirical knobs; tuned later with running code) ----
    let private recallK = 8
    let private recentCap = 12
    let private maxSteps = 8 // a turn's think budget — bounds *every* re-think (seek or tool-call), so a runaway model can't loop (inv 5)
    let private reconfirmDelay = Delay 86_400_000L // 24h cooling-off placeholder (D1; full gate is the lifecycle slice)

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
    let private remember (st: State) (m: Moment) =
        { st with recentTurns = (m :: st.recentTurns) |> List.truncate recentCap }

    /// Pure allow/deny (policy, core side). The hard allowlist lives at the `Tools` boundary (shell).
    let private policyAllows (st: State) (ToolRef name) = not (Set.contains name st.deniedTools)

    let private retrieveFor (s: Stimulus) =
        match s.content with
        | Text t -> { cue = t; k = recallK }

    /// End a turn that cannot continue (mind unreachable, or budget spent) with an honest, traced word —
    /// never silently. The two "turn cannot continue" exits share this rule.
    let private concludeUnable (st: State) (turnId: int) (u: Utterance) =
        { st with turns = Map.remove turnId st.turns }, [ Express(Says u) ]

    /// The stance transition (the last `Stance` expressed wins). Reaffirmation of `Ending` is a *turn-level*
    /// event: it counts at most once per turn — even if the turn re-thinks many times (seek/call) — so the
    /// cooling-off can only be advanced by separate deliberate acts across turns, never inflated within one
    /// (inv 15; D1 "re-confirmed across a delay, never impulsive"). Any re-engagement clears a pending cessation.
    let private applyStance (st: State) (turn: Turn) (express: Expression list) =
        match express |> List.choose (function Stance s -> Some s | _ -> None) |> List.tryLast with
        | None -> st, turn, []
        | Some Ending when turn.endingCounted -> { st with stance = Ending }, turn, [] // already counted this turn
        | Some Ending ->
            let turn = { turn with endingCounted = true }
            match st.cessation with
            | Pending(since, n) -> { st with stance = Ending; cessation = Pending(since, n + 1) }, turn, [] // re-affirm (≤1/turn)
            | Finalizing -> { st with stance = Ending; cessation = Finalizing }, turn, [] // already finalizing; don't reset the clock
            | NotEnding -> { st with stance = Ending; cessation = Pending(st.now, 1) }, turn, [ Schedule(reconfirmDelay, WakeTick) ] // enter
        | Some s -> { st with stance = s; cessation = NotEnding }, { turn with endingCounted = false }, [] // re-engagement clears

    // ---- turn trajectory ----

    /// (Re)think over the assembled prompt — spending one step of the turn's budget. When the budget
    /// is exhausted the turn ends with an honest inability (never silently); prior expression stands.
    let private think (st: State) (turn: Turn) =
        if turn.steps <= 0 then
            concludeUnable st turn.id lostThread
        else
            let req, st = mintReq st
            let turn = { turn with steps = turn.steps - 1 }
            let prompt = Assemble.assemble st (List.rev turn.recollections) st.catalog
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

    /// Route a returned `Reflection` (the model proposes; `decide` disposes). All four intent channels
    /// are honored every fold — none is silently dropped. The turn stays open while any result-bearing
    /// effect (recall from `seeks`, invoke from `calls`) is outstanding, then re-thinks; else it closes.
    let private onThought (st: State) (turnId: int) (refl: Reflection) =
        match Map.tryFind turnId st.turns with
        | None -> st, []
        | Some turn ->
            let writeEffs = refl.writes |> List.map Remember
            let exprEffs = refl.express |> List.map Express
            let st = refl.express |> List.fold (fun s e -> match e with | Says u -> remember s (Said u) | _ -> s) st
            let st, turn, stanceEffs = applyStance st turn refl.express

            // calls: policy-gate → Invoke (parked), or record the refusal (a refusal leaves a trace, D1)
            let st, invokeEffs =
                refl.calls
                |> List.fold
                    (fun (s, effs) (c: ToolCall) ->
                        if policyAllows s c.tool then
                            let req, s = mintReq s
                            { s with pending = Map.add (reqInt req) (AwaitingInvoke turnId) s.pending },
                            Invoke(req, c.tool, c.args) :: effs
                        else
                            let (ToolRef name) = c.tool
                            remember s (Noted("declined: " + name)), effs)
                    (st, [])

            // seeks: more memory to gather before continuing
            let st, recallEffs =
                refl.seeks
                |> List.fold
                    (fun (s, effs) (rtv: Retrieve) ->
                        let req, s = mintReq s
                        { s with pending = Map.add (reqInt req) (AwaitingRecall turnId) s.pending },
                        Recall(req, rtv) :: effs)
                    (st, [])

            // open while any result is outstanding (recalls + invokes join on one count); else done.
            let outstanding = List.length invokeEffs + List.length recallEffs
            let st =
                if outstanding > 0 then { st with turns = Map.add turnId { turn with outstanding = outstanding } st.turns }
                else { st with turns = Map.remove turnId st.turns }
            st, (writeEffs @ exprEffs @ stanceEffs @ List.rev invokeEffs @ List.rev recallEffs)

    /// A tool resolved (or failed): record it; once *all* of the turn's outstanding results are back,
    /// re-think (so she reacts honestly) — never prematurely on a partial set.
    let private onInvoked (st: State) (turnId: int) (note: Moment) =
        match Map.tryFind turnId st.turns with
        | None -> st, []
        | Some turn ->
            let st = remember st note
            let turn = { turn with outstanding = turn.outstanding - 1 }
            if turn.outstanding > 0 then { st with turns = Map.add turnId turn st.turns }, [] // await the rest
            else think st turn

    /// The mind was unreachable for a turn's `Think`: voice an honest inability — never a fabricated `Says`.
    let private onThinkFault (st: State) (turnId: int) = concludeUnable st turnId honestInability

    // ---- the reducer ----

    let decide (state: State) (event: Event) : State * Effect list =
        match event with
        | Arrived (Tick instant) ->
            // Time passes. Idle grading (salience accrual/decay → escalation) is the inner-life slice;
            // here a Tick only advances the clock.
            { state with now = instant }, []

        | Arrived (Perceived stim) ->
            // Record the stimulus, open a turn (with a fresh step budget), gather context via Recall.
            // currentStimulus is carried for source-keyed relationship recall (a later slice).
            let turnId = state.turnCounter + 1
            let req, st =
                mintReq
                    { remember state (Heard stim) with
                        turnCounter = turnId
                        perceivedCounter = state.perceivedCounter + 1
                        currentStimulus = Some stim
                        lastActivity = state.now }
            let turn = { id = turnId; stimulus = Some stim; recollections = []; outstanding = 1; steps = maxSteps; endingCounted = false }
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
            | Some(AwaitingThink turnId), Thought refl -> onThought (consume key state) turnId refl
            | Some(AwaitingThink turnId), Faulted _ -> onThinkFault (consume key state) turnId
            | Some(AwaitingInvoke turnId), Invoked (Outcome out) -> onInvoked (consume key state) turnId (Noted("tool: " + out))
            | Some(AwaitingInvoke turnId), Faulted _ -> onInvoked (consume key state) turnId (Noted "tool failed")
            | Some _, _ -> state, []
