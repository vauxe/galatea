namespace Galatea.Core

module Decide =

    let private value (SemanticSeq sequence) = sequence

    let private hasCapacity requiredSlots state =
        let head = value state.head

        requiredSlots > 0L
        && head >= 0L
        && head <= System.Int64.MaxValue - requiredSlots

    let private advance (state: State) phase =
        { head = SemanticSeq(value state.head + 1L)
          phase = phase }

    let due (state: State) = state.phase = ModelDue

    let nextToolCall (state: State) =
        match state.phase with
        | ToolsDue(current, _) -> Some current
        | Rest
        | ModelDue -> None

    let decide (state: State) (event: Event) : State option =
        match event, state.phase with
        | Input(principal, _), (Rest | ModelDue) when Principal.isValid principal && hasCapacity 2L state ->
            Some(advance state ModelDue)
        | Reply parts, ModelDue when hasCapacity 1L state ->
            let replySequence = SemanticSeq(value state.head + 1L)
            let calls = ReplyPart.calls replySequence parts

            match calls with
            | [] -> Some(advance state Rest)
            | current :: remaining when hasCapacity (int64 calls.Length + 2L) state ->
                Some(advance state (ToolsDue(current, remaining)))
            | _ -> None
        | ToolResolved(id, _), ToolsDue(current, remaining) when
            id = current.id && hasCapacity (int64 remaining.Length + 2L) state
            ->
            match remaining with
            | next :: rest -> Some(advance state (ToolsDue(next, rest)))
            | [] -> Some(advance state ModelDue)
        | _ -> None
