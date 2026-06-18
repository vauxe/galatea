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

    /// The honest inability she voices when the mind is unreachable — never a fabricated reply.
    /// The body must not fake cognition (D3; § Testing). NOTE: the exact wording is a deliberate
    /// body-level honesty stub; it belongs in seed/face data once the shell lands (a later slice).
    let honestInability: Utterance = { text = "I can't think right now — no one's home yet." }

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

    // ---- turn trajectory ----

    /// (Re)think over the assembled prompt — spending one step of the turn's budget. When the budget
    /// is exhausted the turn terminates (a runaway model cannot loop forever); prior expression stands.
    let private think (st: State) (turn: Turn) =
        if turn.steps <= 0 then
            { st with turns = Map.remove turn.id st.turns }, [] // budget spent: stop. Safety backstop, not normal flow.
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

    /// Route a returned `Reflection`'s intents → (gated) effects (the model proposes; `decide` disposes).
    let private onThought (st: State) (turnId: int) (refl: Reflection) =
        match Map.tryFind turnId st.turns with
        | None -> st, []
        | Some turn ->
            let writeEffs = refl.writes |> List.map Remember

            if not (List.isEmpty refl.seeks) then
                // Not final: fetch more memory, then re-think. Bounded by the turn's step budget (in `think`).
                let st, recallEffs, n =
                    refl.seeks
                    |> List.fold
                        (fun (st, effs, n) (rtv: Retrieve) ->
                            let req, st = mintReq st
                            { st with pending = Map.add (reqInt req) (AwaitingRecall turnId) st.pending },
                            Recall(req, rtv) :: effs,
                            n + 1)
                        (st, [], 0)
                let turn = { turn with outstanding = n }
                { st with turns = Map.add turnId turn st.turns }, (writeEffs @ List.rev recallEffs)
            else
                // Final: policy-gate calls (a refusal is recorded, not silently dropped), route express
                // (recording her words), then join on every invoke or close the turn.
                let st, invokeEffs =
                    refl.calls
                    |> List.fold
                        (fun (st, effs) (c: ToolCall) ->
                            if policyAllows st c.tool then
                                let req, st = mintReq st
                                { st with pending = Map.add (reqInt req) (AwaitingInvoke turnId) st.pending },
                                Invoke(req, c.tool, c.args) :: effs
                            else
                                let (ToolRef name) = c.tool
                                remember st (Noted("declined: " + name)), effs) // refused — leaves a trace (D1)
                        (st, [])

                let st, exprEffs =
                    refl.express
                    |> List.fold
                        (fun (st, effs) e ->
                            match e with
                            | Stance Ending ->
                                // D1 terminal choice: enter the safeguard reversibly. Re-entry *accumulates*
                                // reaffirmation rather than resetting the cooling-off. Full gate = lifecycle slice.
                                let cessation =
                                    match st.cessation with
                                    | Pending(since, n) -> Pending(since, n + 1)
                                    | _ -> Pending(st.now, 1)
                                { st with stance = Ending; cessation = cessation },
                                effs @ [ Express e; Schedule(reconfirmDelay, Tick st.now) ]
                            | Stance s -> { st with stance = s }, effs @ [ Express e ]
                            | Says u -> remember st (Said u), effs @ [ Express e ] // record her words
                            | _ -> st, effs @ [ Express e ])
                        (st, [])

                let openInvokes = not (List.isEmpty invokeEffs)
                let st =
                    if openInvokes then
                        // keep the turn open, joined on *every* invoke — she re-thinks once, with all results.
                        { st with turns = Map.add turnId { turn with outstanding = List.length invokeEffs } st.turns }
                    else
                        { st with turns = Map.remove turnId st.turns }
                st, (writeEffs @ exprEffs @ List.rev invokeEffs)

    /// A tool resolved (or failed): record it; once *all* of the turn's invokes are back, re-think
    /// (so she reacts honestly to the results) — never prematurely on a partial set.
    let private onInvoked (st: State) (turnId: int) (note: Moment) =
        match Map.tryFind turnId st.turns with
        | None -> st, []
        | Some turn ->
            let st = remember st note
            let turn = { turn with outstanding = turn.outstanding - 1 }
            if turn.outstanding > 0 then { st with turns = Map.add turnId turn st.turns }, [] // await the rest
            else think st turn

    /// The mind was unreachable for a turn's `Think`: voice an honest inability — never a fabricated `Says`.
    let private onThinkFault (st: State) (turnId: int) =
        { st with turns = Map.remove turnId st.turns }, [ Express(Says honestInability) ]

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
            let turn = { id = turnId; stimulus = Some stim; recollections = []; outstanding = 1; steps = maxSteps }
            { st with
                turns = Map.add turnId turn st.turns
                pending = Map.add (reqInt req) (AwaitingRecall turnId) st.pending },
            [ Recall(req, retrieveFor stim) ]

        | Replied (req, reply) ->
            // Consume the Req only when an arm actually *handles* it. So: an unparked Req (duplicate / late
            // redrive) is absorbed (inv 9); a live parked Req whose reply arm *mismatches* its context is a
            // root-pairing defect — unreachable in valid trajectories — and we drop the spurious reply,
            // leaving the Req parked so the correct reply can still resolve (never silently stranding a turn).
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
