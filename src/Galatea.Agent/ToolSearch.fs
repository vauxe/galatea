namespace Galatea.Agent

open System

module internal ToolSearch =
    let spec =
        {
            name = BuiltInTool.ToolSearch
            description = "Search and load deferred MCP tool schemas by keyword query or exact names."
            schema =
                """{"type":"object","additionalProperties":false,"properties":{"query":{"type":"string"},"names":{"type":"array","items":{"type":"string"}},"limit":{"type":"integer","minimum":1,"maximum":20}}}"""
        }

    let unavailable = "No deferred MCP tools are available for this Session."

    let server (adapter: ToolAdapter) = defaultArg adapter.source.Group "mcp"

    /// The catalog has already applied workspace and child capability restrictions.
    let deferred threshold (adapters: Map<string, ToolAdapter>) (settings: Settings) =
        let selected =
            adapters
            |> Map.filter (fun name adapter -> adapter.kind = ToolKind.External && settings.tools.Contains name)

        if selected.Count > threshold && not selected.IsEmpty then
            Some selected
        else
            None

    let describe selected =
        let servers =
            selected
            |> Map.values
            |> Seq.countBy server
            |> Seq.sortBy fst
            |> Seq.map (fun (group, count) -> $"%s{group} (%d{count})")
            |> String.concat ", "

        { spec with
            description = spec.description + " Deferred MCP servers: " + servers + "."
        }

    let parse arguments =
        let decode root =
            if not (ToolArguments.only [ "query"; "names"; "limit" ] (ToolArguments.fields root)) then
                Error "tool_search contains unknown or duplicate fields."
            else
                let query = ToolArguments.optional root "query" ToolArguments.tryText ""

                let names =
                    ToolArguments.optional root "names" (ToolArguments.arrayWithin 20 ToolArguments.tryText) []

                let limit =
                    ToolArguments.optional root "limit" ToolArguments.tryInt64 10L
                    |> Option.filter (fun n -> n >= 1L && n <= 20L)

                match query, names, limit with
                | Some q, _, _ when Text.Encoding.UTF8.GetByteCount q > 512 ->
                    Error "tool_search query exceeds 512 UTF-8 bytes."
                | Some q, Some names, Some limit when not (String.IsNullOrWhiteSpace q && names.IsEmpty) ->
                    let terms =
                        q.Split(Array.empty<char>, StringSplitOptions.RemoveEmptyEntries)
                        |> Seq.distinctBy (fun term -> term.ToUpperInvariant())
                        |> Seq.truncate 16
                        |> Array.ofSeq

                    Ok(terms, List.distinct names, int limit)
                | _ ->
                    Error
                        "tool_search requires a nonblank query or names (up to 20 strings), and an optional limit from 1 to 20."

        ToolArguments.parse spec.name decode arguments

    let matches checkCancellation (selected: Map<string, ToolAdapter>) ((tokens: string array), names, limit) =
        let exact, missing = names |> List.partition selected.ContainsKey

        let rank (adapter: ToolAdapter) =
            checkCancellation ()
            let name = adapter.spec.name

            let contains (text: string) (token: string) =
                text.Contains(token, StringComparison.OrdinalIgnoreCase)

            let searchable =
                String.concat " " [ name; server adapter; adapter.spec.description ]

            if tokens.Length = 0 || not (Array.forall (contains searchable) tokens) then
                None
            else
                let score =
                    if
                        tokens.Length = 1
                        && String.Equals(name, tokens[0], StringComparison.OrdinalIgnoreCase)
                    then
                        0
                    elif tokens |> Array.exists (contains name) then
                        1
                    else
                        2

                Some(score, name)

        let ranked = selected |> Map.values |> Seq.choose rank |> Seq.sort |> Seq.map snd
        let all = Seq.append exact ranked |> Seq.distinct |> List.ofSeq
        all |> List.truncate limit |> List.map (fun name -> selected[name]), all.Length, missing
