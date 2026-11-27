namespace Galatea.Tui

open System

type CommandSuggestion<'Action> =
    { name: string
      description: string
      disabledReason: string option
      action: 'Action }

/// Immutable omni-palette completion state; matching is derived for each query.
type CommandCompletion<'Action> =
    private
        { query: string option
          index: int
          matches: CommandSuggestion<'Action> list }

module CommandCompletion =
    let empty =
        { query = None
          index = 0
          matches = [] }

    let index completion = completion.index
    let matches completion = completion.matches

    let selected completion =
        completion.matches |> List.tryItem completion.index

    let slashArgument (input: string) =
        if input.StartsWith("/", StringComparison.Ordinal) then
            let token = input.Substring(1)
            let split = token.IndexOfAny [| ' '; '\t'; '\r'; '\n' |]

            let name =
                (if split < 0 then token else token.Substring(0, split)).ToLowerInvariant()

            match name with
            | "btw"
            | "compact" -> Some(name, if split < 0 then "" else token.Substring(split).Trim())
            | _ -> None
        else
            None

    let private aliases name =
        match name with
        | "clear" -> [ "new"; "new session" ]
        | "resume" -> [ "sessions" ]
        | "config" -> [ "settings"; "defaults" ]
        | "tools" -> [ "access"; "permissions"; "mcp" ]
        | "exit" -> [ "quit" ]
        | "warnings" -> [ "alerts"; "notices" ]
        | "stop-host" -> [ "stop background host"; "quit agent" ]
        | "rewind" -> [ "edit previous prompt" ]
        | "fork" -> [ "fork conversation" ]
        | "compact" -> [ "compact context" ]
        | "copy" -> [ "copy reply" ]
        | "rename" -> [ "rename session" ]
        | "close" -> [ "close session" ]
        | "answer" -> [ "answer question" ]
        | "permission-mode" -> [ "permission mode" ]
        | _ -> []

    let private scoreMatch (query: string) item =
        let aliases = aliases item.name

        if String.IsNullOrEmpty query then
            Some 0
        elif item.name.Equals(query, StringComparison.OrdinalIgnoreCase) then
            Some 0
        elif
            aliases
            |> List.exists (fun alias -> alias.Equals(query, StringComparison.OrdinalIgnoreCase))
        then
            Some 0
        elif item.name.StartsWith(query, StringComparison.OrdinalIgnoreCase) then
            Some 1
        elif
            aliases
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

    let private rankChoices query choices =
        choices
        |> List.choose (fun item -> scoreMatch query item |> Option.map (fun score -> score, item))
        |> List.sortWith (fun (a, x) (b, y) ->
            let score = compare a b

            if score <> 0 then
                score
            else
                StringComparer.OrdinalIgnoreCase.Compare(x.name, y.name))
        |> List.map snd

    let filterChoices (query: string) choices = rankChoices (query.Trim()) choices

    let prioritize predicate completion =
        let urgent, rest = completion.matches |> List.partition predicate

        { completion with
            matches = urgent @ rest }

    let updateQuery (rawQuery: string) choices completion =
        let normalized = rawQuery.Trim()

        let previous =
            if Some normalized = completion.query then
                selected completion |> Option.map _.action
            else
                None

        let found = rankChoices normalized choices

        let index =
            previous
            |> Option.bind (fun identity -> found |> List.tryFindIndex (fun item -> item.action = identity))
            |> Option.defaultValue 0

        { query = Some normalized
          index = index
          matches = found }

    let move direction completion =
        let count = List.length completion.matches

        if count = 0 then
            completion
        else
            let next = (completion.index + direction % count + count) % count
            { completion with index = next }

    let select index completion =
        if index >= 0 && index < List.length completion.matches then
            { completion with index = index }
        else
            completion
