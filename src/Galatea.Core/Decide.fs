namespace Galatea.Core

module Decide =

    let private value (SemanticSeq sequence) = sequence

    let private advance (state: State) phase =
        { head = SemanticSeq(value state.head + 1L)
          phase = phase }

    let due (state: State) = state.phase = ModelDue

    let nextCommand (state: State) =
        match state.phase with
        | ToolsDue(current, _) -> Some(CallTool(current.id, current.contract, current.args))
        | Rest
        | ModelDue -> None

    let private callsOf replySequence parts =
        ReplyPart.calls replySequence parts
        |> List.map (fun (id, contract, args) ->
            { id = id
              contract = contract
              args = args })

    let decide (state: State) (event: Event) : State * Command option =
        let next =
            match event, state.phase with
            | Input _, (Rest | ModelDue) -> Some(advance state ModelDue)
            | Reply parts, ModelDue ->
                let replySequence = SemanticSeq(value state.head + 1L)

                match callsOf replySequence parts with
                | [] -> Some(advance state Rest)
                | current :: remaining -> Some(advance state (ToolsDue(current, remaining)))
            | ToolResolved(id, _), ToolsDue(current, next :: remaining) when id = current.id ->
                Some(advance state (ToolsDue(next, remaining)))
            | ToolResolved(id, _), ToolsDue(current, []) when id = current.id -> Some(advance state ModelDue)
            | _ -> None

        match next with
        | Some accepted -> accepted, nextCommand accepted
        | None -> state, None
