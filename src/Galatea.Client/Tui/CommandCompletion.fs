namespace Galatea.Tui

open System

type CommandSuggestion<'Action> =
    {
        name: string
        description: string
        disabledReason: string option
        action: 'Action
    }

/// Immutable omni-palette completion state; matching is derived for each query.
type CommandCompletion<'Action> =
    private
        {
            query: string option
            index: int
            matches: CommandSuggestion<'Action> list
        }

module CommandCompletion =
    let empty =
        {
            query = None
            index = 0
            matches = []
        }

    let index completion = completion.index
    let matches completion = completion.matches

    let private fuzzyGaps (query: string) (target: string) onMatch =
        let mutable matched = 0
        let mutable index = 0
        let mutable previous = -1
        let mutable gaps = 0

        while matched < query.Length && index < target.Length do
            if Char.ToLowerInvariant query[matched] = Char.ToLowerInvariant target[index] then
                if previous >= 0 then
                    gaps <- gaps + index - previous - 1

                onMatch index
                previous <- index
                matched <- matched + 1

            index <- index + 1

        if matched = query.Length then Some gaps else None

    let internal matchRanges fuzzy completion (text: string) =
        match completion.query with
        | None
        | Some "" -> []
        | Some query ->
            let start = text.IndexOf(query, StringComparison.OrdinalIgnoreCase)

            if start >= 0 then
                [ start, query.Length ]
            elif fuzzy then
                let ranges = ResizeArray<_>()

                match fuzzyGaps query text (fun i -> ranges.Add(i, 1)) with
                | Some _ -> List.ofSeq ranges
                | None -> []
            else
                []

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
            | "compact"
            | "theme" -> Some(name, if split < 0 then "" else token.Substring(split).Trim())
            | _ -> None
        else
            None

    let private aliases name =
        match name with
        | "clear" -> [ "new"; "new session" ]
        | "resume" -> [ "sessions" ]
        | "config" -> [ "settings"; "defaults" ]
        | "theme" -> [ "palette"; "colors" ]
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
        elif (defaultArg item.disabledReason item.description).Contains(query, StringComparison.OrdinalIgnoreCase) then
            Some 3
        else
            fuzzyGaps query item.name ignore |> Option.map ((+) 4)

    let private rankChoices enabledFirst query choices =
        choices
        |> List.choose (fun item -> scoreMatch query item |> Option.map (fun score -> score, item))
        |> List.sortWith (fun (a, x) (b, y) ->
            let score =
                compare (enabledFirst && x.disabledReason.IsSome, a) (enabledFirst && y.disabledReason.IsSome, b)

            if score <> 0 then
                score
            else
                StringComparer.OrdinalIgnoreCase.Compare(x.name, y.name))
        |> List.map snd

    let filterChoices (query: string) choices = rankChoices true (query.Trim()) choices

    let prioritize predicate completion =
        let urgent, rest = completion.matches |> List.partition predicate

        { completion with
            matches = urgent @ rest
        }

    let private update enabledFirst (rawQuery: string) choices completion =
        let normalized = rawQuery.Trim()

        let previous =
            if Some normalized = completion.query then
                selected completion |> Option.map _.action
            else
                None

        let found = rankChoices enabledFirst normalized choices

        let index =
            previous
            |> Option.bind (fun identity -> found |> List.tryFindIndex (fun item -> item.action = identity))
            |> Option.defaultValue 0

        {
            query = Some normalized
            index = index
            matches = found
        }

    let updateQuery query choices completion = update true query choices completion
    let internal updateSlashQuery query choices completion = update false query choices completion

    let select index completion =
        if index >= 0 && index < List.length completion.matches then
            { completion with index = index }
        else
            completion
