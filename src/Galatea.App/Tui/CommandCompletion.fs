namespace Galatea.Tui

open System

type CommandSuggestion =
    { name: string
      description: string
      disabledReason: string option
      run: unit -> unit }

/// Immutable omni-palette completion state; matching is derived for each query.
type CommandCompletion private (query: string option, selected: int, matches: CommandSuggestion array) =
    new() = CommandCompletion(None, 0, [||])

    static member private Aliases(name: string) =
        match name with
        | "Settings" -> [ "config"; "defaults" ]
        | "Warnings" -> [ "alerts"; "notices" ]
        | "Changes" -> [ "diff"; "git" ]
        | "Files" -> [ "tree" ]
        | "Tools" -> [ "access"; "permissions"; "mcp" ]
        | "Quit" -> [ "exit" ]
        | _ -> []

    static member private ScoreMatch(query: string, item: CommandSuggestion) =
        if String.IsNullOrEmpty query then
            Some 0
        elif item.name.Equals(query, StringComparison.OrdinalIgnoreCase) then
            Some 0
        elif
            CommandCompletion.Aliases item.name
            |> List.exists (fun alias -> alias.Equals(query, StringComparison.OrdinalIgnoreCase))
        then
            Some 0
        elif item.name.StartsWith(query, StringComparison.OrdinalIgnoreCase) then
            Some 1
        elif
            CommandCompletion.Aliases item.name
            |> List.exists (fun alias -> alias.StartsWith(query, StringComparison.OrdinalIgnoreCase))
        then
            Some 1
        elif item.name.Contains(query, StringComparison.OrdinalIgnoreCase) then
            Some 2
        elif item.description.Contains(query, StringComparison.OrdinalIgnoreCase) then
            Some 3
        else
            let target = item.name
            let q = query.ToLowerInvariant()
            let t = target.ToLowerInvariant()
            let mutable qi = 0
            let mutable ti = 0
            let mutable firstMatch = -1
            let mutable lastMatch = -1
            let mutable gaps = 0

            while qi < q.Length && ti < t.Length do
                if q[qi] = t[ti] then
                    if firstMatch < 0 then
                        firstMatch <- ti
                    elif lastMatch >= 0 then
                        gaps <- gaps + (ti - lastMatch - 1)

                    lastMatch <- ti
                    qi <- qi + 1

                ti <- ti + 1

            if qi = q.Length then Some(4 + gaps) else None

    static member FilterChoices(query: string, choices: CommandSuggestion list) =
        let normalized = query.Trim()

        choices
        |> List.indexed
        |> List.choose (fun (idx, item) ->
            CommandCompletion.ScoreMatch(normalized, item)
            |> Option.map (fun score -> (score, idx), item))
        |> List.sortBy fst
        |> List.map snd
        |> List.toArray

    member _.UpdateQuery(rawQuery: string, choices: CommandSuggestion list) =
        let normalized = rawQuery.Trim()

        let previous =
            if Some normalized = query && selected < matches.Length then
                Some(matches[selected].name, matches[selected].description)
            else
                None

        let found = CommandCompletion.FilterChoices(normalized, choices)

        let index =
            previous
            |> Option.bind (fun identity ->
                found
                |> Array.tryFindIndex (fun item -> (item.name, item.description) = identity))
            |> Option.defaultValue 0

        CommandCompletion(Some normalized, index, found)

    member _.Matches = Array.copy matches
    member _.Index = selected
    member _.Selected = if matches.Length = 0 then None else Some matches[selected]

    member this.Move(direction) =
        if matches.Length > 0 then
            CommandCompletion(query, (selected + direction + matches.Length) % matches.Length, matches)
        else
            this

    member this.Select(index) =
        if index >= 0 && index < matches.Length then
            CommandCompletion(query, index, matches)
        else
            this
