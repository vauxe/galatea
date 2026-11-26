namespace Galatea.App.Tools

open System
open System.Collections.Generic
open System.Net
open System.Text
open Galatea.App.Common

module internal HtmlToMarkdown =
    let private maximumChars = 100_000
    let private truncation = "\n\n[Content truncated.]"

    let private truncate limit (value: string) =
        let length = min value.Length (limit - truncation.Length)

        let length =
            if length > 0 && Char.IsHighSurrogate value[length - 1] then
                length - 1
            else
                length

        value.Substring(0, length).TrimEnd() + truncation

    let bound limit (value: string) =
        if value.Length <= limit then
            value
        else
            truncate limit value

    let private fence minimum (value: string) =
        let mutable run = 0
        let mutable longest = 0

        for c in value do
            run <- if c = '`' then run + 1 else 0
            longest <- max longest run

        String('`', max minimum (longest + 1))

    let private tagEnd (html: string) start =
        let mutable index = start
        let mutable quote = '\000'

        while index < html.Length && (quote <> '\000' || html[index] <> '>') do
            let c = html[index]

            if quote = '\000' && (c = '\'' || c = '"') then
                quote <- c
            elif quote = c then
                quote <- '\000'

            index <- index + 1

        index

    let private href (html: string) start ending =
        let mutable index = start
        let mutable found = None

        let space () =
            while index < ending && Char.IsWhiteSpace html[index] do
                index <- index + 1

        while index < ending && found.IsNone do
            space ()
            let name = index

            while index < ending && not (Char.IsWhiteSpace html[index] || html[index] = '=') do
                index <- index + 1

            let length = index - name
            space ()

            if index < ending && html[index] = '=' then
                index <- index + 1
                space ()
                let quoted = index < ending && (html[index] = '\'' || html[index] = '"')
                let quote = if quoted then html[index] else '\000'

                if quoted then
                    index <- index + 1

                let value = index

                while index < ending
                      && (if quoted then
                              html[index] <> quote
                          else
                              not (Char.IsWhiteSpace html[index])) do
                    index <- index + 1

                if
                    length = 4
                    && html.AsSpan(name, length).Equals("href".AsSpan(), StringComparison.OrdinalIgnoreCase)
                then
                    found <- Some(WebUtility.HtmlDecode(html.Substring(value, index - value)) |> nonNull)

                if quoted && index < ending then
                    index <- index + 1

        found

    let private link (baseUri: Uri) (value: string) =
        match Uri.TryCreate(baseUri, value.Trim()) with
        | true, NonNull uri when (uri.Scheme = "http" || uri.Scheme = "https") && uri.UserInfo = "" ->
            Some(uri.AbsoluteUri.Replace("<", "%3C").Replace(">", "%3E").Replace("\\", "%5C"))
        | _ -> None

    type private Markdown() =
        let output = StringBuilder()
        let lists = ResizeArray<int option>()
        let links = Stack<string option>()
        let code = StringBuilder()
        let mutable pre = false
        let mutable inlineCode = false
        let mutable quote = 0
        let mutable table = false
        let mutable rowCells = 0
        let mutable firstRow = true
        let mutable cell = false
        let mutable whitespace = false
        let mutable visibleChars = 0
        let mutable overflow = false

        let append (value: string) =
            let available = maximumChars + 1 - output.Length
            output.Append(value, 0, min available value.Length) |> ignore
            overflow <- overflow || value.Length > available

        let beginning () =
            output.Length = 0 || output[output.Length - 1] = '\n'

        let write value =
            if beginning () && quote > 0 then
                append (String.replicate quote "> ")

            append value

        let raw value =
            if whitespace && not (beginning ()) && output[output.Length - 1] <> ' ' then
                append " "

            whitespace <- false
            write value

        let breaks count =
            whitespace <- false

            if not cell then
                if output.Length > 0 then
                    let mutable trailing = 0

                    while trailing < count
                          && trailing < output.Length
                          && output[output.Length - 1 - trailing] = '\n' do
                        trailing <- trailing + 1

                    append (String('\n', count - trailing))
            else
                whitespace <- true

        let finishCell () =
            if cell then
                cell <- false
                whitespace <- false
                append " |"

        let finishRow () =
            finishCell ()

            if rowCells > 0 then
                breaks 1

                if firstRow then
                    write ("|" + String.replicate rowCells " --- |")
                    breaks 1
                    firstRow <- false

                rowCells <- 0

        let flushCode () =
            if pre || inlineCode then
                let value = code.ToString()
                code.Clear() |> ignore

                if pre then
                    pre <- false
                    breaks 2
                    let delimiter = fence 3 value

                    write (
                        delimiter
                        + "\n"
                        + value
                        + (if value.EndsWith '\n' then "" else "\n")
                        + delimiter
                    )

                    breaks 2
                else
                    inlineCode <- false
                    let value = value.ReplaceLineEndings " "
                    let delimiter = fence 1 value

                    let pad =
                        if value.StartsWith '`' || value.EndsWith '`' then
                            " "
                        else
                            ""

                    raw (delimiter + pad + value + pad + delimiter)

        member _.VisibleChars = visibleChars

        member _.Text(value: string) =
            if not overflow then
                let value = WebUtility.HtmlDecode value |> nonNull
                visibleChars <- visibleChars + value.Trim().Length

                if pre || inlineCode then
                    let available = maximumChars + 1 - code.Length
                    code.Append(value, 0, min available value.Length) |> ignore
                else
                    let mutable index = 0

                    while index < value.Length && not overflow do
                        let c = value[index]

                        if Char.IsWhiteSpace c then
                            whitespace <- true
                        elif not (Char.IsControl c) then
                            if whitespace && not (beginning ()) && output[output.Length - 1] <> ' ' then
                                append " "

                            whitespace <- false

                            if beginning () && quote > 0 then
                                append (String.replicate quote "> ")

                            if "\\`*_[]<>#~|!&".Contains c || (beginning () && "-+>".Contains c) then
                                append "\\"

                            if output.Length <= maximumChars then
                                output.Append(c) |> ignore
                            else
                                overflow <- true

                        index <- index + 1

        member _.Tag(name, closing, target) =
            if not overflow then
                if pre then
                    if closing && name = "pre" then
                        flushCode ()
                    elif not closing && name = "br" && code.Length <= maximumChars then
                        code.Append('\n') |> ignore
                elif inlineCode then
                    if closing && name = "code" then
                        flushCode ()
                else
                    match name, closing with
                    | ("p" | "div" | "section"), _ -> breaks 2
                    | "br", false -> breaks 1
                    | "hr", false ->
                        breaks 2
                        write "---"
                        breaks 2
                    | "pre", false -> pre <- true
                    | "code", false -> inlineCode <- true
                    | "a", false when links.Count < 128 ->
                        links.Push target

                        if target.IsSome then
                            raw "["
                    | "a", true when links.Count > 0 ->
                        match links.Pop() with
                        | Some link ->
                            whitespace <- false
                            append ("](<" + link + ">)")
                        | None -> ()
                    | ("strong" | "b"), false -> raw "**"
                    | ("strong" | "b"), true ->
                        whitespace <- false
                        append "**"
                    | ("em" | "i"), false -> raw "*"
                    | ("em" | "i"), true ->
                        whitespace <- false
                        append "*"
                    | "blockquote", false ->
                        breaks 2
                        quote <- min (quote + 1) 32
                    | "blockquote", true ->
                        breaks 2
                        quote <- max 0 (quote - 1)
                    | ("ul" | "ol"), false when lists.Count < 64 ->
                        breaks (if lists.Count = 0 then 2 else 1)
                        lists.Add(if name = "ol" then Some 1 else None)
                    | ("ul" | "ol"), true when lists.Count > 0 ->
                        lists.RemoveAt(lists.Count - 1)
                        breaks (if lists.Count = 0 then 2 else 1)
                    | "li", false ->
                        breaks 1
                        write (String(' ', 4 * max 0 (lists.Count - 1)))

                        match Seq.tryLast lists |> Option.flatten with
                        | Some number ->
                            append $"%d{number}. "
                            lists[lists.Count - 1] <- Some(number + 1)
                        | None -> append "- "
                    | "table", false when not table ->
                        breaks 2
                        table <- true
                        firstRow <- true
                    | "table", true when table ->
                        finishRow ()
                        table <- false
                        breaks 2
                    | "tr", _ when table -> finishRow ()
                    | ("td" | "th"), false when table ->
                        finishCell ()

                        if rowCells = 0 then
                            write "|"

                        rowCells <- rowCells + 1
                        append " "
                        cell <- true
                    | ("td" | "th"), true when table -> finishCell ()
                    | heading, _ when heading.Length = 2 && heading[0] = 'h' && heading[1] >= '1' && heading[1] <= '6' ->
                        breaks 2

                        if not closing then
                            write (String('#', int heading[1] - int '0') + " ")
                    | _ -> ()

        member _.Finish() =
            flushCode ()
            finishRow ()
            let value = output.ToString().Trim()

            if overflow && value.Length <= maximumChars then
                truncate maximumChars value
            else
                bound maximumChars value

    let private discarded =
        set [ "script"; "style"; "svg"; "noscript"; "template"; "nav"; "footer"; "head" ]

    let private rawText = set [ "script"; "style" ]

    let private containers =
        set
            [ "body"
              "main"
              "article"
              "pre"
              "code"
              "a"
              "strong"
              "b"
              "em"
              "i"
              "blockquote"
              "ul"
              "ol"
              "table"
              "td"
              "th"
              "h1"
              "h2"
              "h3"
              "h4"
              "h5"
              "h6"
              "li"
              "tr" ]

    let convert (baseUri: Uri) (html: string) =
        let document = Markdown()
        let mutable body: Markdown option = None
        let mutable inBody = false
        let mutable preferred = None
        let mutable candidate: (string * int * Markdown) option = None
        let hidden = Stack<string>()
        let hiddenCounts = Dictionary<string, int>()
        let mutable index = 0

        let send action =
            action document

            if inBody then
                Option.iter action body

            candidate |> Option.iter (fun (_, _, renderer) -> action renderer)

        let closeRaw name start =
            let closing = "</" + name
            let mutable found = html.IndexOf(closing, start, StringComparison.OrdinalIgnoreCase)

            while found >= 0
                  && found + closing.Length < html.Length
                  && not (
                      Char.IsWhiteSpace html[found + closing.Length]
                      || html[found + closing.Length] = '>'
                      || html[found + closing.Length] = '/'
                  ) do
                found <- html.IndexOf(closing, found + closing.Length, StringComparison.OrdinalIgnoreCase)

            if found < 0 then
                html.Length
            else
                let ending = html.IndexOf('>', found + closing.Length)
                if ending < 0 then html.Length else ending + 1

        while index < html.Length do
            let start = html.IndexOf('<', index)
            let ending = if start < 0 then html.Length else start

            if ending > index && hidden.Count = 0 then
                let value = html.Substring(index, ending - index)
                send (fun renderer -> renderer.Text value)

            if start < 0 then
                index <- html.Length
            elif html.AsSpan(start).StartsWith("<!--".AsSpan(), StringComparison.Ordinal) then
                let ending = html.IndexOf("-->", start + 4, StringComparison.Ordinal)
                index <- if ending < 0 then html.Length else ending + 3
            else
                let closing = start + 1 < html.Length && html[start + 1] = '/'
                let nameStart = start + (if closing then 2 else 1)
                let mutable nameEnd = nameStart

                while nameEnd < html.Length
                      && (Char.IsAsciiLetterOrDigit html[nameEnd] || html[nameEnd] = '-') do
                    nameEnd <- nameEnd + 1

                if nameEnd = nameStart || not (Char.IsAsciiLetter html[nameStart]) then
                    if nameStart < html.Length && (html[nameStart] = '!' || html[nameStart] = '?') then
                        index <- min html.Length (tagEnd html (nameStart + 1) + 1)
                    else
                        if hidden.Count = 0 then
                            send (fun renderer -> renderer.Text "<")

                        index <- start + 1
                else
                    let ending = tagEnd html nameEnd

                    let name =
                        if nameEnd - nameStart > 32 then
                            ""
                        else
                            html.Substring(nameStart, nameEnd - nameStart).ToLowerInvariant()

                    let selfClosing = ending > nameEnd && html[ending - 1] = '/'
                    index <- min html.Length (ending + 1)

                    if rawText.Contains name && not closing && not selfClosing then
                        index <- closeRaw name index
                    elif discarded.Contains name then
                        if not closing && not selfClosing then
                            hidden.Push name
                            let _, count = hiddenCounts.TryGetValue name
                            hiddenCounts[name] <- count + 1
                        elif closing && hiddenCounts.ContainsKey name then
                            let mutable matched = false

                            while not matched do
                                let popped = hidden.Pop()
                                let count = hiddenCounts[popped] - 1

                                if count = 0 then
                                    hiddenCounts.Remove popped |> ignore
                                else
                                    hiddenCounts[popped] <- count

                                matched <- popped = name
                    elif
                        hidden.Count = 0
                        && (closing || not selfClosing || not (containers.Contains name))
                    then
                        if name = "body" then
                            inBody <- not closing

                            if inBody && body.IsNone then
                                body <- Some(Markdown())

                        if preferred.IsNone && (name = "main" || name = "article") then
                            match candidate with
                            | None when not closing -> candidate <- Some(name, 1, Markdown())
                            | Some(tag, depth, renderer) when name = tag ->
                                if closing && depth = 1 then
                                    if renderer.VisibleChars >= 200 then
                                        preferred <- Some(renderer.Finish())

                                    candidate <- None
                                else
                                    candidate <- Some(tag, depth + (if closing then -1 else 1), renderer)
                            | _ -> ()

                        let target =
                            if name = "a" && not closing then
                                href html nameEnd ending |> Option.bind (link baseUri)
                            else
                                None

                        send (fun renderer -> renderer.Tag(name, closing, target))

        preferred
        |> Option.orElseWith (fun () ->
            candidate
            |> Option.bind (fun (_, _, renderer) ->
                if renderer.VisibleChars >= 200 then
                    Some(renderer.Finish())
                else
                    None))
        |> Option.defaultWith (fun () -> (defaultArg body document).Finish())
