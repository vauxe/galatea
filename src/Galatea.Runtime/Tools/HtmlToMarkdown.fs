namespace Galatea.App.Tools

open System
open System.Collections.Generic
open System.Text
open AngleSharp.Dom
open AngleSharp.Html.Parser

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
        let mutable itemTextStart = false
        let mutable visibleChars = 0
        let mutable overflow = false

        let append (value: string) =
            let available = maximumChars + 1 - output.Length
            output.Append(value, 0, min available value.Length) |> ignore
            overflow <- overflow || value.Length > available

        let beginning () =
            output.Length = 0 || output[output.Length - 1] = '\n'

        let prefix () =
            if beginning () then
                if quote > 0 then
                    append (String.replicate quote "> ")

                if lists.Count > 0 && not itemTextStart then
                    append (String(' ', 4 * lists.Count))

        let write value =
            prefix ()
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

        member _.IsFull =
            overflow || output.Length > maximumChars || code.Length > maximumChars

        member _.Truncate() = overflow <- true

        member _.Text(value: string) =
            if not overflow then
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
                            let lineStart = beginning () || itemTextStart
                            prefix ()
                            itemTextStart <- false

                            let inWord =
                                c = '_'
                                && output.Length > 0
                                && Char.IsLetterOrDigit output[output.Length - 1]
                                && index + 1 < value.Length
                                && Char.IsLetterOrDigit value[index + 1]

                            if
                                "\\`*[]<>~|!&".Contains c
                                || (c = '_' && not inWord)
                                || (lineStart && "#-+>".Contains c)
                            then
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
                    | ("p" | "div" | "section"), false when itemTextStart -> ()
                    | ("p" | "div" | "section"), _ -> breaks (if lists.Count > 0 then 1 else 2)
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
                        itemTextStart <- true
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

    let convertWithVisits (baseUri: Uri) (html: string) : string * int =
        use parsed = (HtmlParser()).ParseDocument(html)

        let maxVisits = 100_000
        let maxDepth = 256
        let mutable visitLimit = maxVisits / 2
        let mutable visits = 0
        let mutable truncated = false

        let render (root: INode) rootDepth =
            let markdown = Markdown()
            let pending = Stack<INode * bool * int>()
            pending.Push(root, false, rootDepth)

            while pending.Count > 0 && not markdown.IsFull && visits < visitLimit do
                let node, closing, depth = pending.Pop()
                visits <- visits + 1

                if not closing && depth > rootDepth then
                    match node.NextSibling with
                    | null -> ()
                    | sibling -> pending.Push(sibling, false, depth)

                match node with
                | :? IText as text -> markdown.Text text.Data
                | :? IElement as element when discarded.Contains element.LocalName -> ()
                | _ ->
                    match node with
                    | :? IElement as element ->
                        let target =
                            element.GetAttribute("href") |> Option.ofObj |> Option.bind (link baseUri)

                        markdown.Tag(element.LocalName, closing, target)
                    | _ -> ()

                    if not closing then
                        if depth >= maxDepth then
                            truncated <- true
                            markdown.Truncate()
                        else
                            pending.Push(node, true, depth)

                            match node.FirstChild with
                            | null -> ()
                            | child -> pending.Push(child, false, depth + 1)

            if pending.Count > 0 then
                truncated <- true

            if truncated then
                markdown.Truncate()

            markdown.VisibleChars, markdown.Finish()

        let root =
            parsed.Body
            |> Option.ofObj
            |> Option.map (fun body -> body :> INode)
            |> Option.defaultValue parsed

        let pending = Stack<INode * int>()
        pending.Push(root, 0)
        let mutable preferred = None

        while pending.Count > 0 && visits < visitLimit && preferred.IsNone do
            let node, depth = pending.Pop()
            visits <- visits + 1

            if depth > 0 then
                match node.NextSibling with
                | null -> ()
                | sibling -> pending.Push(sibling, depth)

            match node with
            | :? IElement as element when discarded.Contains element.LocalName -> ()
            | :? IElement as element when element.LocalName = "main" || element.LocalName = "article" ->
                let visible, value = render element depth

                if visible >= 200 then
                    preferred <- Some value
            | _ ->
                if depth >= maxDepth then
                    truncated <- true
                else
                    match node.FirstChild with
                    | null -> ()
                    | child -> pending.Push(child, depth + 1)

        if visits = visitLimit && pending.Count > 0 then
            truncated <- true

        let markdown =
            preferred
            |> Option.defaultWith (fun () ->
                visitLimit <- maxVisits
                render root 0 |> snd)

        markdown, visits

    let convert baseUri html = convertWithVisits baseUri html |> fst
