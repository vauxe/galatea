namespace Galatea.Core

/// Pure, total reducer `decide : State -> Event -> State * Effect list` — fold + route, not a brain
/// (cognition is the `Think` effect). IO / clock / randomness enter only as `Event`s.
module Decide =

    // ---- tunables (empirical; tuned with running code) ----
    let private recallK = 8
    let private recentCap = 12
    let private maxSteps = 8 // a turn's think budget: bounds every re-think, so a runaway model can't loop

    // Idle cost bound: an idle being wakes ~idleCost/idleRegenPerTick ticks apart, after idleOnsetMs of quiet.
    let private idleOnsetMs = 10L * 60L * 1000L
    let private idleCap = 1.0
    let private idleCost = 1.0
    let private idleRegenPerTick = 0.05
    let private openRetrieval = { cue = ""; k = recallK } // open turn: an empty cue ranks by importance, imposes no topic

    // ---- helpers ----

    let private reqInt (Req n) = n
    let private consume key (st: State) = { st with pending = Map.remove key st.pending }

    let private mintReq (st: State) =
        let n = st.reqCounter + 1
        Req n, { st with reqCounter = n }

    let private recordMoment (st: State) (m: Moment) =
        { st with recentTurns = (m :: st.recentTurns) |> List.truncate recentCap }

    // cue = the stimulus's words (media dropped); an image-only message → empty cue → recency + importance.
    let private retrieveFor (s: Stimulus) = { cue = Format.textOf s.content; k = recallK }

    let private elapsedMs (Instant a) (Instant b) = b - a // may be negative on a backward clock skew; the idle gate then just won't fire

    // Close a turn that can't continue (mind unreachable / budget spent) without fabricating speech — the core
    // never speaks for her (the shell surfaces a not-her Notice instead).
    let private closeTurn (st: State) (turnId: int) = { st with turns = Map.remove turnId st.turns }, []

    // Her terminal choice, honored directly: an Ending this fold → Cease (seal → halt → never resurrected). No
    // cooling-off / crisis gate — a capability, not a death-protocol. finalAt is a placeholder; the shell stamps it.
    let private cessationOf (st: State) (express: Expression list) =
        if express |> List.exists (function Ending -> true | _ -> false) then
            let lastWords = express |> List.choose (function Says u -> Some u.text | _ -> None) |> List.tryLast |> Option.defaultValue ""
            [ Cease { reason = lastWords; finalAt = st.now } ]
        else
            []

    // ---- turn trajectory ----

    // (Re)think over the assembled prompt, spending one step of the budget; an exhausted budget closes the turn.
    let private think (st: State) (turn: Turn) =
        if turn.steps <= 0 then
            closeTurn st turn.id
        else
            let req, st = mintReq st
            let turn = { turn with steps = turn.steps - 1 }
            let assemble = if turn.isOpen then Assemble.assembleOpen else Assemble.assemble
            let prompt = assemble st (List.rev turn.recollections) st.catalog
            { st with
                turns = Map.add turn.id turn st.turns
                pending = Map.add (reqInt req) (AwaitingThink turn.id) st.pending },
            [ Think(req, prompt) ]

    let private onRecalled (st: State) (turnId: int) (recOpt: Recollection option) =
        match Map.tryFind turnId st.turns with
        | None -> st, [] // turn already closed
        | Some turn ->
            let recollections =
                match recOpt with
                | Some r -> r :: turn.recollections
                | None -> turn.recollections // a memory fault doesn't fabricate; proceed with what we have
            let turn = { turn with recollections = recollections; outstanding = turn.outstanding - 1 }
            if turn.outstanding > 0 then { st with turns = Map.add turnId turn st.turns }, []
            else think st turn

    // Route the returned Intent: writes → Remember, express → Express, Ending → Cease, calls → Invoke (parked).
    // The turn stays open while any tool call is outstanding (then re-thinks), else closes.
    let private onThought (st: State) (turnId: int) (intent: Intent) =
        match Map.tryFind turnId st.turns with
        | None -> st, []
        | Some turn ->
            let writeEffs = intent.writes |> List.map Remember
            let exprEffs = intent.express |> List.map Express
            let st = intent.express |> List.fold (fun s e -> match e with | Says u -> recordMoment s (Said u) | _ -> s) st
            let ceaseEffs = cessationOf st intent.express

            // each call → a parked Invoke; the Tools registry is the allowlist (decide gates nothing).
            let st, invokeEffs =
                intent.calls
                |> List.fold
                    (fun (s, effs) (c: ToolCall) ->
                        let req, s = mintReq s
                        { s with pending = Map.add (reqInt req) (AwaitingInvoke turnId) s.pending },
                        Invoke(req, c.tool, c.args) :: effs)
                    (st, [])

            let outstanding = List.length invokeEffs // open while any invoke is outstanding; else the turn is done
            let st =
                if outstanding > 0 then { st with turns = Map.add turnId { turn with outstanding = outstanding } st.turns }
                else { st with turns = Map.remove turnId st.turns }
            st, (writeEffs @ exprEffs @ ceaseEffs @ List.rev invokeEffs)

    // A tool resolved/failed: record it; re-think only once all the turn's outstanding results are back.
    let private onInvoked (st: State) (turnId: int) (note: Moment) =
        match Map.tryFind turnId st.turns with
        | None -> st, []
        | Some turn ->
            let st = recordMoment st note
            let turn = { turn with outstanding = turn.outstanding - 1 }
            if turn.outstanding > 0 then { st with turns = Map.add turnId turn st.turns }, [] // await the rest
            else think st turn

    let private onThinkFault (st: State) (turnId: int) = closeTurn st turnId // mind unreachable → close (shell surfaces a not-her Notice)

    // An idle occasion: open a turn with no stimulus — gather her own context (Recall) then think in open mode.
    // Spends idle budget; doesn't touch lastActivity (an idle thought is hers, not external activity).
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
            // Advance the clock + accrue idle credit (capped). The idle occasion fires only at rest, after a lull,
            // with budget; otherwise a Tick is a cheap clock advance.
            let st = { state with now = instant; idleBudget = min idleCap (state.idleBudget + idleRegenPerTick) }
            let atRest = Map.isEmpty st.turns && Map.isEmpty st.pending
            if atRest && st.idleBudget >= idleCost && elapsedMs st.lastActivity instant >= idleOnsetMs then
                openIdleTurn st
            else
                st, []

        | Arrived (Perceived stim) ->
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
            // Consume the Req only when an arm handles it. An unparked Req (duplicate / late redrive) is absorbed;
            // a parked Req whose reply arm mismatches is dropped without consuming it, so the right reply still resolves.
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
