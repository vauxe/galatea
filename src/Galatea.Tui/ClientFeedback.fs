namespace Galatea.Tui

/// One unresolved condition per owning operation surface, not a notification history.
type ClientCondition =
    { operation: string
      target: string option
      text: string
      dismissed: bool
      order: int64 }

type ClientFeedback =
    { conditions: Map<string, ClientCondition>
      operations: Map<string, string>
      actionOwner: string option
      current: string option
      transient: string option
      sequence: int64 }

module ClientFeedback =
    let empty =
        { conditions = Map.empty
          operations = Map.empty
          actionOwner = None
          current = None
          transient = None
          sequence = 0L }

    let beginOperation owner operation feedback =
        { feedback with
            operations = feedback.operations.Add(owner, operation) }

    let report owner operation target text feedback =
        let same =
            feedback.conditions.TryFind owner
            |> Option.filter (fun condition -> condition.operation = operation)

        let sequence = feedback.sequence + 1L

        let condition =
            { operation = operation
              target = target
              text = text
              dismissed = same |> Option.exists _.dismissed
              order = same |> Option.map _.order |> Option.defaultValue sequence }

        { feedback with
            conditions = feedback.conditions.Add(owner, condition)
            operations = feedback.operations.Remove owner
            sequence = sequence
            transient = None }

    let resolve owner feedback =
        { feedback with
            conditions = feedback.conditions.Remove owner }

    let finish owner operation feedback =
        if feedback.operations.TryFind owner = Some operation then
            { resolve owner feedback with
                operations = feedback.operations.Remove owner }
        else
            feedback

    let progress text feedback = { feedback with transient = Some text }

    let dismiss feedback =
        match feedback.current with
        | Some owner ->
            { feedback with
                conditions =
                    feedback.conditions
                    |> Map.change owner (Option.map (fun c -> { c with dismissed = true }))
                transient = None }
        | None -> { feedback with transient = None }

    let select target feedback =
        let priority owner condition =
            if owner = "connection" then
                0
            elif
                feedback.actionOwner = Some owner
                && (condition.target.IsNone || condition.target = Some target)
            then
                1
            elif condition.target = Some target then
                2
            else
                3

        let selected =
            feedback.conditions
            |> Map.toList
            |> List.filter (fun (_, condition) -> not condition.dismissed)
            |> List.sortBy (fun (owner, condition) ->
                priority owner condition, Some owner <> feedback.current, condition.order)
            |> List.tryHead

        { feedback with
            current = selected |> Option.map fst },
        (selected |> Option.map (snd >> _.text) |> Option.orElse feedback.transient)

    let details fallback feedback =
        let conditions = feedback.conditions |> Map.toList |> List.sortBy (snd >> _.order)

        match conditions with
        | [] -> fallback |> Option.defaultValue "No unresolved notices."
        | [ _, condition ] -> condition.text
        | _ ->
            conditions
            |> List.map (fun (_, condition) ->
                (condition.target |> Option.defaultValue "Client") + ": " + condition.text)
            |> String.concat "\n\n"
