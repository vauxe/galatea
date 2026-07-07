namespace Galatea.Core

// The pure, total reducer: fold + route. Never a hidden policy layer, never a conversational bound.
// decide reads ToolCallIds from events and never mints (the shell mints when it forms the reply event).
// Cadence is not a command: `due` reads it off the folded state — a reply that calls tools carries on (the join
// completing leaves the owed step due again), one that calls nothing rests. A crash before a reply commits leaves
// the step owed, so recovery simply re-derives the model call from state; nothing durable tracks it.
module Decide =

    // The loop's cadence, read off the folded state: a model step is due exactly when one is owed and the join is empty.
    let due (s: State) : bool =
        s.callOwed && Set.isEmpty s.pendingToolCalls

    // The ToolCall parts in a reply, in order, as (ToolCallId, ToolName, Args).
    let private callsOf (parts: Part list) =
        parts
        |> List.choose (function
            | ToolCall(id, t, a) -> Some(id, t, a)
            | _ -> None)

    let decide (state: State) (event: Event) : State * Command list =
        match event with
        | Input _ ->
            // input owes the model a step; if work is in flight it is seen when that work settles (the join empties).
            { state with callOwed = true }, []

        | Reply(parts, _reasoning) ->
            // resolves the due model step (decide never reads the reasoning — assemble carries it to the ledger).
            if not (due state) then
                state, [] // spurious / duplicate (no step was due) — absorbed
            else
                match callsOf parts with
                | [] -> { state with callOwed = false }, [] // no tool calls: the reply rests
                | calls ->
                    // a parallel SET of tool calls: each result-bearing and joined by `pendingToolCalls`. Calls mean
                    // carry on — the owed step stays owed and falls due again when the last result lands.
                    let pending =
                        (state.pendingToolCalls, calls)
                        ||> List.fold (fun acc (id, _, _) -> Set.add id acc)

                    { state with
                        pendingToolCalls = pending },
                    (calls |> List.map (fun (id, t, a) -> CallTool(id, t, a)))

        | ToolResolved(id, _outcome) ->
            // its ToolCallId leaves `pendingToolCalls`; the join is complete exactly when none remain — the owed step
            // is then due, and the loop calls the model over the folded results.
            if not (Set.contains id state.pendingToolCalls) then
                state, [] // duplicate / late / abandoned — absorbed
            else
                { state with
                    pendingToolCalls = Set.remove id state.pendingToolCalls },
                []

        | Mark _ -> state, [] // a lifecycle fact: journaled and projected, never a trigger and never a command

        | ModelError _ ->
            // the model step gave no honest answer; the shell surfaces a system Notice, never fabricated model output.
            if not (due state) then
                state, []
            else
                { state with callOwed = false }, []
