namespace Galatea.Core

module Decide =

    let private value (SemanticSeq sequence) = sequence

    let private advance (state: State) =
        { state with
            head = SemanticSeq(value state.head + 1L) }

    let due (state: State) =
        state.modelCallOwed && List.isEmpty state.pendingToolCalls

    let nextCommand (state: State) =
        state.pendingToolCalls
        |> List.tryHead
        |> Option.map (fun call -> CallTool(call.id, call.contract, call.args))

    let private callsOf parts =
        parts
        |> List.choose (function
            | ReplyPart.ToolCall(id, contract, args) ->
                Some
                    { id = id
                      contract = contract
                      args = args }
            | ReplyPart.Content _ -> None)

    let absorbs (state: State) (event: Event) =
        match event with
        | Input _ -> false
        | Reply(turn, _) -> not (due state) || value turn.basedOn > value state.head
        | ToolResolved(id, _) ->
            match state.pendingToolCalls with
            | current :: _ -> current.id <> id
            | [] -> true

    let decide (state: State) (event: Event) : State * Command option =
        if absorbs state event then
            state, None
        else
            match event with
            | Input _ ->
                { advance state with
                    modelCallOwed = true },
                None

            | Reply(turn, parts) ->
                let calls = callsOf parts

                let state' =
                    { advance state with
                        pendingToolCalls = calls
                        modelCallOwed = not (List.isEmpty calls) || value turn.basedOn < value state.head }

                state', nextCommand state'

            | ToolResolved _ ->
                let remaining = state.pendingToolCalls |> List.tail

                let state' =
                    { advance state with
                        pendingToolCalls = remaining }

                state', nextCommand state'
