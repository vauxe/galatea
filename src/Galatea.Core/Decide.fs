namespace Galatea.Core

// The pure, total reducer: fold + route + sustain. Never a hidden policy layer, never a conversational bound.
// decide reads ToolCallIds from events and never mints (the shell mints when it forms the reply event);
// cadence is derived — a reply that calls tools carries on (the join dispatches another CallModel over its results),
// one that calls nothing rests.
module Decide =

    // sustain: emit the next CallModel (serial — at most one in flight).
    let private callModel (s: State) : State * Command list =
        { s with modelCallInFlight = true; continueRequested = false }, [ CallModel ]

    // rest: nothing in flight, so the loop is at-rest by derivation.
    let private quiesce (s: State) : State * Command list =
        { s with modelCallInFlight = false; continueRequested = false }, []

    // The ToolCall parts in a reply, in order, as (ToolCallId, ToolName, Args).
    let private callsOf (parts: Part list) =
        parts |> List.choose (function ToolCall(id, t, a) -> Some(id, t, a) | _ -> None)

    let private onReply (s: State) (parts: Part list) : State * Command list =
        let s = { s with modelCallInFlight = false }
        match callsOf parts with
        | [] ->
            // no tool calls: the reply rests, unless input arrived mid-call — then address it.
            if s.continueRequested then callModel s else quiesce s
        | calls ->
            // a parallel SET of tool calls: each result-bearing and joined by `pendingToolCalls`. Calls mean carry on:
            // the join calls the model again over the results when the last lands.
            let pendingToolCalls = (s.pendingToolCalls, calls) ||> List.fold (fun acc (id, _, _) -> Set.add id acc)
            { s with pendingToolCalls = pendingToolCalls; continueRequested = true }, (calls |> List.map (fun (id, t, a) -> CallTool(id, t, a)))

    // a tool call resolved; its ToolCallId is removed from `pendingToolCalls`. The join is complete exactly when none remain — then
    // the cascade calls the model again over the folded results (the pending-model call flag was set when the reply called tools).
    let private onToolResolved (s: State) (id: ToolCallId) : State * Command list =
        if not (Set.contains id s.pendingToolCalls) then s, []        // duplicate / late / abandoned — absorbed
        else
            let s = { s with pendingToolCalls = Set.remove id s.pendingToolCalls }
            if not (Set.isEmpty s.pendingToolCalls) then s, []        // join still open
            elif s.continueRequested then callModel s
            else quiesce s

    let decide (state: State) (event: Event) : State * Command list =
        match event with
        | Input _ ->
            if state.active then { state with continueRequested = true }, []  // busy → seen at the next model call
            else callModel state                                              // idle → respond

        | Reply (parts, _reasoning) ->
            // resolves the in-flight CallModel (decide never reads the reasoning — assemble carries it to the ledger).
            if not state.modelCallInFlight then state, []               // spurious (no CallModel in flight) — absorbed
            else onReply state parts

        | ToolResolved (id, _outcome) -> onToolResolved state id

        | Mark _ -> state, [] // a lifecycle fact: journaled and projected, never a trigger and never a command

        | ModelError _ ->
            // the model call gave no honest answer; the shell surfaces a system Notice, never fabricated model output.
            if not state.modelCallInFlight then state, [] else quiesce state
