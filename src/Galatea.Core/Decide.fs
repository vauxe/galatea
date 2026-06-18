namespace Galatea.Core

/// The pure reducer: `decide : State -> Event -> State * Effect list`.
/// Fold + policy + route — NOT a brain. Cognition is the `Think` effect; personality is never here.
/// Pure & total: IO / clock / randomness enter only as `Event`s.
module Decide =

    // ---- tunables (empirical knobs; tuned later with running code) ----
    let private recallK = 8
    let private salienceDecay = 0.9
    let private recentCap = 12
    let private reconfirmDelay = Delay 86_400_000L // 24h cooling-off placeholder (D1; full gate is the lifecycle slice)

    /// The honest inability she voices when the mind is unreachable — never a fabricated reply.
    /// The body must not fake cognition (D3; § Testing).
    let honestInability: Utterance = { text = "I can't think right now — no one's home yet." }

    // ---- small pure helpers ----

    let private reqInt (Req n) = n

    let private mintReq (st: State) =
        let n = st.reqCounter + 1
        Req n, { st with reqCounter = n }

    let private trimRecent xs = xs |> List.truncate recentCap

    /// Pure allow/deny (D-policy, core side). The hard allowlist lives at the `Tools` boundary (shell).
    let private policyAllows (st: State) (ToolRef name) = not (Set.contains name st.deniedTools)

    let private retrieveFor (s: Stimulus) =
        match s.content with
        | Text t -> { cue = t; k = recallK }

    // ---- turn trajectory ----

    /// Context gathered; (re)think over the assembled prompt.
    let private think (st: State) (turn: Turn) =
        let req, st = mintReq st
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
                // Not final: fetch more memory, then re-think (self-directed paging).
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
                // Final: policy-gate calls, route express, close (unless calls keep the turn open).
                let st, invokeEffs =
                    refl.calls
                    |> List.fold
                        (fun (st, effs) (c: ToolCall) ->
                            if policyAllows st c.tool then
                                let req, st = mintReq st
                                { st with pending = Map.add (reqInt req) (AwaitingInvoke turnId) st.pending },
                                Invoke(req, c.tool, c.args) :: effs
                            else
                                st, effs) // refused: not owned, can decline (D1)
                        (st, [])

                let st, exprEffs =
                    refl.express
                    |> List.fold
                        (fun (st, effs) e ->
                            match e with
                            | Stance Ending ->
                                // D1 terminal choice: enter the safeguard reversibly. Full finalize gate = lifecycle slice.
                                { st with stance = Ending; cessation = Pending(st.now, 1) },
                                effs @ [ Express e; Schedule(reconfirmDelay, Tick st.now) ]
                            | Stance s -> { st with stance = s }, effs @ [ Express e ]
                            | _ -> st, effs @ [ Express e ])
                        (st, [])

                let openInvokes = not (List.isEmpty invokeEffs)
                let st = if openInvokes then st else { st with turns = Map.remove turnId st.turns }
                st, (writeEffs @ exprEffs @ List.rev invokeEffs)

    /// A tool resolved (or failed): fold the result into recent context and let her react honestly (re-think).
    let private onInvoked (st: State) (turnId: int) (note: string) =
        match Map.tryFind turnId st.turns with
        | None -> st, []
        | Some turn ->
            let st = { st with recentTurns = trimRecent (note :: st.recentTurns) }
            think st turn

    /// The mind was unreachable for a turn's `Think`: voice an honest inability — never a fabricated `Says`.
    let private onThinkFault (st: State) (turnId: int) =
        { st with turns = Map.remove turnId st.turns }, [ Express(Says honestInability) ]

    // ---- the reducer ----

    let decide (state: State) (event: Event) : State * Effect list =
        match event with
        | Arrived (Tick instant) ->
            // Pure grading (the autonomous idle loop is the inner-life slice): advance now, decay salience.
            { state with now = instant; salience = state.salience * salienceDecay }, []

        | Arrived (Perceived stim) ->
            // Open a turn, gather context via Recall; the trajectory continues as replies fold back.
            let turnId = state.turnCounter + 1
            let req, st =
                mintReq
                    { state with
                        turnCounter = turnId
                        perceivedCounter = state.perceivedCounter + 1
                        currentStimulus = Some stim
                        lastActivity = state.now }
            let turn = { id = turnId; stimulus = Some stim; recollections = []; outstanding = 1 }
            { st with
                turns = Map.add turnId turn st.turns
                pending = Map.add (reqInt req) (AwaitingRecall turnId) st.pending },
            [ Recall(req, retrieveFor stim) ]

        | Replied (req, reply) ->
            match Map.tryFind (reqInt req) state.pending with
            | None -> state, [] // duplicate / late redrive of a Req not parked — absorbed, never faulted (inv 9)
            | Some parked ->
                let state = { state with pending = Map.remove (reqInt req) state.pending }
                match parked, reply with
                | AwaitingRecall turnId, Recalled recl -> onRecalled state turnId (Some recl)
                | AwaitingRecall turnId, Faulted _ -> onRecalled state turnId None
                | AwaitingThink turnId, Thought refl -> onThought state turnId refl
                | AwaitingThink turnId, Faulted _ -> onThinkFault state turnId
                | AwaitingInvoke turnId, Invoked (Outcome out) -> onInvoked state turnId (sprintf "[tool] %s" out)
                | AwaitingInvoke turnId, Faulted _ -> onInvoked state turnId "[tool failed]"
                // root-pairing is an invariant `decide` upholds; a mismatched arm stays total (inv 1).
                | _, _ -> state, []
