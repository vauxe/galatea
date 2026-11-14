namespace Galatea.Tui

open System

type CommandSuggestion =
    { command: string
      name: string
      description: string
      disabledReason: string option
      run: unit -> unit }

/// Immutable completion interaction state; matching is derived for each view.
type CommandCompletion
    private
    (
        query: string option,
        dismissedToken: string option,
        currentToken: string option,
        selected: int,
        matches: CommandSuggestion array
    ) =
    new() = CommandCompletion(None, None, None, 0, [||])

    static member private CommandToken(text: string) =
        if not (text.StartsWith("/", StringComparison.Ordinal)) then
            None
        else
            let boundary = text.IndexOfAny([| ' '; '\t'; '\r'; '\n' |], 1)
            let length = if boundary < 0 then text.Length else boundary
            Some(text.Substring(0, length))

    static member private CommandQuery(text: string, cursor: int) =
        if
            cursor > 0
            && text.StartsWith('/')
            && not (text.Substring(0, cursor).Contains '\n')
        then
            Some(text.Substring(1, cursor - 1))
        else
            None

    member _.Update(text: string, cursor: int, choices: CommandSuggestion list) =
        let token = CommandCompletion.CommandToken text

        let dismissedToken = if dismissedToken = token then dismissedToken else None

        let next = CommandCompletion.CommandQuery(text, cursor)

        let previous =
            if next = query && selected < matches.Length then
                Some(matches[selected].command, matches[selected].description)
            else
                None

        let found =
            match next with
            | None -> [||]
            | Some value ->
                let rank (command: string) =
                    if command.Equals(value, StringComparison.OrdinalIgnoreCase) then
                        0
                    elif command.StartsWith(value, StringComparison.OrdinalIgnoreCase) then
                        1
                    else
                        2

                choices
                |> List.filter (fun item ->
                    item.command.Contains(value, StringComparison.OrdinalIgnoreCase)
                    || item.name.Contains(value, StringComparison.OrdinalIgnoreCase)
                    || item.description.Contains(value, StringComparison.OrdinalIgnoreCase))
                |> List.sortBy (fun item -> rank item.command)
                |> List.toArray

        let index =
            previous
            |> Option.bind (fun identity ->
                found
                |> Array.tryFindIndex (fun item -> (item.command, item.description) = identity))
            |> Option.defaultValue 0

        CommandCompletion(next, dismissedToken, token, index, found)

    member _.Visible =
        query.IsSome && currentToken.IsSome && dismissedToken <> currentToken

    member _.Matches = Array.copy matches
    member _.Index = selected
    member _.Selected = if matches.Length = 0 then None else Some matches[selected]

    member _.Exact =
        query
        |> Option.bind (fun value ->
            matches
            |> Array.tryFind (fun item -> item.command.Equals(value, StringComparison.OrdinalIgnoreCase)))

    member this.Move(direction) =
        if matches.Length > 0 then
            CommandCompletion(
                query,
                dismissedToken,
                currentToken,
                (selected + direction + matches.Length) % matches.Length,
                matches
            )
        else
            this

    member this.Select(index) =
        if index >= 0 && index < matches.Length then
            CommandCompletion(query, dismissedToken, currentToken, index, matches)
        else
            this

    member _.Dismiss() =
        CommandCompletion(query, currentToken, currentToken, selected, matches)

    member _.DismissFor(text: string, cursor: int) =
        let token = CommandCompletion.CommandToken text
        let next = CommandCompletion.CommandQuery(text, cursor)
        CommandCompletion(next, token, token, selected, matches)

    /// Observe edited text. Suggestions stay dismissed while the leading slash command token is unchanged.
    member _.TextChanged(text: string) =
        let token = CommandCompletion.CommandToken text
        let dismissed = if dismissedToken = token then dismissedToken else None
        CommandCompletion(query, dismissed, token, selected, matches)
