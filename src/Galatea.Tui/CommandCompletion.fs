namespace Galatea.Tui

open System

type CommandSuggestion =
    { command: string
      name: string
      description: string
      run: unit -> unit }

/// Selection and dismissal belong to the editor; the query is read from its text.
type CommandCompletion() =
    let mutable query: string option = None
    let mutable dismissed = false
    let mutable selected = 0
    let mutable matches: CommandSuggestion array = [||]

    member _.Update(text: string, cursor: int, choices: CommandSuggestion list) =
        let next =
            if
                cursor > 0
                && text.StartsWith('/')
                && not (text.Substring(0, cursor).Contains '\n')
            then
                Some(text.Substring(1, cursor - 1))
            else
                None

        let previous =
            if next = query && selected < matches.Length then
                Some(matches[selected].command, matches[selected].description)
            else
                None

        query <- next

        matches <-
            match query with
            | None -> [||]
            | Some value ->
                choices
                |> List.filter (fun item ->
                    item.command.Contains(value, StringComparison.OrdinalIgnoreCase)
                    || item.name.Contains(value, StringComparison.OrdinalIgnoreCase)
                    || item.description.Contains(value, StringComparison.OrdinalIgnoreCase))
                |> List.toArray

        selected <-
            previous
            |> Option.bind (fun identity ->
                matches
                |> Array.tryFindIndex (fun item -> (item.command, item.description) = identity))
            |> Option.defaultValue 0

    member _.Visible = query.IsSome && not dismissed
    member _.Matches = matches
    member _.Index = selected

    member _.Selected = if matches.Length = 0 then None else Some matches[selected]

    member _.Exact =
        query
        |> Option.bind (fun value ->
            matches
            |> Array.tryFind (fun item -> item.command.Equals(value, StringComparison.OrdinalIgnoreCase)))

    member _.Move(direction) =
        if matches.Length > 0 then
            selected <- (selected + direction + matches.Length) % matches.Length

    member _.Select(index) =
        if index >= 0 && index < matches.Length then
            selected <- index

    member _.Dismiss() = dismissed <- true

    // Edits can restore the same text before the next render. Observe the
    // document's edit event rather than inferring edits from rendered text.
    member _.TextChanged() = dismissed <- false
