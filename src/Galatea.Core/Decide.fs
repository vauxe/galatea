namespace Galatea.Core

// The pure, total reducer: fold + route + sustain. Never a hidden policy layer, never a conversational bound.
// decide reads CallIds from events and never mints (the shell mints when it forms the reply event);
// cadence is derived — a reply that calls tools carries on (the join dispatches another Think over its results),
// one that calls nothing rests.
module Decide =

    // sustain: emit the next Think (serial — at most one in flight).
    let private think (s: State) : State * Effect list =
        { s with thinking = true; rouse = false }, [ Think ]

    // rest: nothing in flight, so the loop is at-rest by derivation.
    let private quiesce (s: State) : State * Effect list =
        { s with thinking = false; rouse = false }, []

    // The Call blocks in a reply, in order, as (CallId, ToolRef, Args).
    let private callsOf (blocks: Block list) =
        blocks |> List.choose (function Call(id, t, a) -> Some(id, t, a) | _ -> None)

    let private onReplied (s: State) (blocks: Block list) : State * Effect list =
        let s = { s with thinking = false }
        match callsOf blocks with
        | [] ->
            // no tool calls: the reply rests, unless a perception arrived mid-thought — then address it.
            if s.rouse then think s else quiesce s
        | calls ->
            // a parallel SET of tool calls: each result-bearing and joined (the join is `awaiting`). Calls ⇒ carry on:
            // the join re-Thinks over the results when the last lands.
            let awaiting = (s.awaiting, calls) ||> List.fold (fun acc (id, _, _) -> Set.add id acc)
            { s with awaiting = awaiting; rouse = true }, (calls |> List.map (fun (id, t, a) -> Invoke(id, t, a)))

    // a tool call resolved; its CallId is removed from `awaiting`. The join is complete exactly when none remain — then
    // the cascade re-Thinks over the folded results (the pending-think flag was set when the reply called tools).
    let private onAnswered (s: State) (id: CallId) : State * Effect list =
        if not (Set.contains id s.awaiting) then s, []        // duplicate / late / abandoned — absorbed
        else
            let s = { s with awaiting = Set.remove id s.awaiting }
            if not (Set.isEmpty s.awaiting) then s, []        // join still open
            elif s.rouse then think s
            else quiesce s

    let decide (state: State) (event: Event) : State * Effect list =
        match event with
        | Perceived _ ->
            if state.active then { state with rouse = true }, []  // busy → seen at the next think
            else think state                                       // idle → respond

        | Replied (blocks, _reasoning) ->
            // resolves the in-flight Think (decide never reads the reasoning — assemble carries it to the record).
            if not state.thinking then state, []               // spurious (no Think in flight) — absorbed
            else onReplied state blocks

        | Answered (id, _outcome) -> onAnswered state id

        | Faulted _ ->
            // the model call gave no honest answer; the shell surfaces a system Notice, never fabricated model output.
            if not state.thinking then state, [] else quiesce state
