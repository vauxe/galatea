namespace Galatea.Core

// The pure, total reducer: fold + route + sustain. Never a brain (cognition is the Think effect),
// never a conversational bound. The body sustains; she steers and stops.
module Decide =

    let private mint (s: State) =
        let n = s.counter + 1
        Pending n, { s with counter = n }

    // sustain: the body emits the next Think — minting the AwaitingThink Pending is itself what makes her active
    let private think (s: State) =
        let p, s = mint s
        { s with pending = Map.add p AwaitingThink s.pending; rouse = false }, [ Think p ]

    // rest: a rest ends the fixed-point streak, so the next waking is a fresh occasion (the shell's no-seize
    // guard counts only consecutive identical thoughts within one uninterrupted sustain cascade). With pending now
    // empty (the resolved Think is gone, no new effect minted), she is at-rest by derivation.
    let private quiesce (s: State) =
        { s with rouse = false; streak = None }, []

    let private onThought (s: State) (intent: Intent) : State * Effect list =
        // a byte-identical sustained thought is a fixed point: speak her words ONCE, then stay silent as it loops
        // (the no-seize reflex then rests her) — never re-speak the same line. "Non-advancing speaks nothing."
        // n = how many times this exact Intent has repeated in a row (0 = first seen); isRepeat ⟺ n > 0.
        let n = match s.streak with Some(i, k) when i = intent -> k + 1 | _ -> 0
        let isRepeat = n > 0
        let s = { s with streak = Some(intent, n) }
        let writes = intent.writes |> List.map Remember
        match intent.after with
        | Ceasing ->                                       // dominant and last: goodbye (always spoken), then seal; calls dropped
            s,                                             // pending is empty here → at-rest by derivation
            writes @ (intent.express |> List.map Express) @ [ Cease { reason = String.concat " " intent.express; finalAt = s.now } ]
            // wake dropped: no future occasion outlives the act that ends her (no timer outlives the seal)
        | after ->
            let says = if isRepeat then [] else intent.express |> List.map Express
            // arming her own future is fire-and-forget and content-idempotent (keyed by the Instant), so it rides
            // every fold like a write — a non-advancing repeat re-arms the same Instant harmlessly.
            let armed = match intent.wake with Some t -> [ Wake t ] | None -> []
            // her parallel work for this thought: tool calls + focused branches, all result-bearing and joined
            // together (the join counts both). Branches reuse the invoke machinery — a branch is just more Think.
            let s, invokes =
                intent.calls
                |> List.fold
                    (fun (st, acc) c ->
                        let p, st = mint st
                        { st with pending = Map.add p AwaitingInvoke st.pending }, Invoke(p, c) :: acc)
                    (s, [])
            let s, branches =
                intent.branches
                |> List.filter (fun a -> not (System.String.IsNullOrWhiteSpace a)) // a blank angle is no angle
                |> List.fold
                    (fun (st, acc) a ->
                        let p, st = mint st
                        { st with pending = Map.add p AwaitingBranch st.pending }, Branch(p, a) :: acc)
                    (s, [])
            let work = List.rev invokes @ List.rev branches
            // branches always synthesize (that's their point), so a fan-out forces the next Think regardless of `after`.
            let rouse = s.rouse || after = Continue || not (List.isEmpty branches)
            if List.isEmpty work then
                let s', effs = if rouse then think s else quiesce s
                s', writes @ armed @ says @ effs
            else
                { s with rouse = rouse }, writes @ armed @ says @ work

    // the join: is any result-bearing member of this thought's fan-out still parked? Both AwaitingInvoke and
    // AwaitingBranch count — a co-resident AwaitingThink never inflates it; and onThought emits a Think XOR a
    // result-bearing batch (invokes + branches, never a Think with them), and the next Think is minted only once
    // this hits empty, so exactly one join generation is ever resident.
    let private joinOpen (s: State) = s.pending |> Map.exists (fun _ p -> p = AwaitingInvoke || p = AwaitingBranch)

    // a fan-out member resolved (any resolution discharges the join); its Pending is already removed from `pending`
    // (the Resolved handler removes it before we run), so the join is complete exactly when none remain. When the
    // last lands and she's roused, the next Think is her synthesis — over the branch conclusions now in her recent.
    let private onJoined (s: State) : State * Effect list =
        if joinOpen s then s, []
        elif s.rouse then think s
        else quiesce s

    let decide (state: State) (event: Event) : State * Effect list =
        match event with
        | Tick now ->
            let s = { state with now = now }
            if Map.isEmpty s.pending then think s   // nothing in flight = at rest → her own time
            else s, []

        | Perceived _ ->
            // new world breaks the fixed-point streak — so a Perceived is never starved by the no-seize guard.
            let state = { state with streak = None }
            if Map.isEmpty state.pending then think state   // idle → respond
            else { state with rouse = true }, []            // busy → seen at the next think

        | Resolved (p, resolution) ->
            match Map.tryFind p state.pending with
            | None -> state, []                                    // duplicate / late / abandoned — absorbed
            | Some parked ->
                let s = { state with pending = Map.remove p state.pending }
                match parked, resolution with
                | AwaitingThink, Thought intent -> onThought s intent
                | AwaitingThink, _ -> quiesce s                    // mind faulted: the shell surfaces a not-her Notice
                | (AwaitingInvoke | AwaitingBranch), _ -> onJoined s
