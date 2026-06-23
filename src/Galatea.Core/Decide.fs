namespace Galatea.Core

// The pure, total reducer: fold + route + sustain. Never a brain (cognition is the Think effect),
// never a conversational bound. The loop sustains; the model steers and rests.
module Decide =

    let private mint (s: State) =
        let n = s.minted + 1
        Pending n, { s with minted = n }

    // sustain: the loop emits the next Think — minting the AwaitingThink Pending is itself what makes it active
    let private think (s: State) =
        let p, s = mint s
        { s with pending = Map.add p AwaitingThink s.pending; rouse = false }, [ Think p ]

    // rest: a rest clears the fixed point, so the next waking is a fresh occasion (the shell's stall
    // guard counts only consecutive identical thoughts within one uninterrupted sustain cascade). With pending now
    // empty (the resolved Think is gone, no new effect minted), the loop is at-rest by derivation.
    let private quiesce (s: State) =
        { s with rouse = false; fixedPoint = None }, []

    let private onThought (s: State) (intent: Intent) : State * Effect list =
        // a byte-identical sustained thought is a fixed point: emit the words ONCE, then stay silent as it loops
        // (the stall reflex then rests the loop) — never re-emit the same line. "Non-advancing speaks nothing."
        // n = how many times this exact Intent has repeated in a row (0 = first seen); isRepeat ⟺ n > 0.
        let n = match s.fixedPoint with Some(i, k) when i = intent -> k + 1 | _ -> 0
        let isRepeat = n > 0
        let s = { s with fixedPoint = Some(intent, n) }
        let writes = intent.writes |> List.map Remember
        let says = if isRepeat then [] else intent.express |> List.map Express
        // arming the next wake is fire-and-forget and content-idempotent (keyed by the Instant), so it rides
        // every fold like a write — a non-advancing repeat re-arms the same Instant harmlessly. Arming is done by resting
        // with an Instant (Rest (Some t)); Continue carries no wake — continuing already sustains the loop.
        let armed = match intent.after with Rest (Some t) -> [ Wake t ] | _ -> []
        // the tool calls: a parallel SET, each result-bearing and joined (the join counts the AwaitingInvoke).
        let s, invokes =
            intent.calls
            |> List.fold
                (fun (st, acc) c ->
                    let p, st = mint st
                    { st with pending = Map.add p AwaitingInvoke st.pending }, Invoke(p, c) :: acc)
                (s, [])
        let rouse = s.rouse || intent.after = Continue
        if List.isEmpty invokes then
            let s', effs = if rouse then think s else quiesce s
            s', writes @ armed @ says @ effs
        else
            { s with rouse = rouse }, writes @ armed @ says @ List.rev invokes

    // the invoke-join: are any of this thought's invokes still parked? Only AwaitingInvoke counts — a co-resident
    // AwaitingThink never inflates it; and onThought emits a Think XOR an invoke batch (never both), and the next
    // Think is minted only once this hits empty, so exactly one join generation is ever resident.
    let private joinOpen (s: State) = s.pending |> Map.exists (fun _ p -> p = AwaitingInvoke)

    // an invoke resolved (Invoked or Faulted both discharge the join); its Pending is already removed from `pending`
    // (the Resolved handler removes it before we run), so the join is complete exactly when none remain.
    let private onInvoked (s: State) : State * Effect list =
        if joinOpen s then s, []
        elif s.rouse then think s
        else quiesce s

    let decide (state: State) (event: Event) : State * Effect list =
        match event with
        | Woke _ ->
            // a rousing occasion (the Instant is the shell's, for wake-disarm; decide carries no clock).
            if Map.isEmpty state.pending then think state   // nothing in flight = at rest → self-scheduled own-time
            else state, []

        | Perceived _ ->
            // new world clears the fixed point — so a Perceived is never starved by the stall guard.
            let state = { state with fixedPoint = None }
            if Map.isEmpty state.pending then think state   // idle → respond
            else { state with rouse = true }, []            // busy → seen at the next think

        | Resolved (p, resolution) ->
            match Map.tryFind p state.pending with
            | None -> state, []                                    // duplicate / late / abandoned — absorbed
            | Some parked ->
                let s = { state with pending = Map.remove p state.pending }
                match parked, resolution with
                | AwaitingThink, Thought intent -> onThought s intent
                | AwaitingThink, _ -> quiesce s                    // model faulted: the shell surfaces a system Notice (not the model's output)
                | AwaitingInvoke, _ -> onInvoked s
