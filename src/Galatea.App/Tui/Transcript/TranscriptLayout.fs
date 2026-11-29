namespace Galatea.Tui

open System
open System.Collections.Generic
open Galatea.Terminal

module internal TranscriptLayout =
    open TranscriptMarkdown
    open TranscriptSummaryLayout

    let private row entry glyphs hardBreak horizontal style start finish =
        TranscriptRow(entry.id, entry.kind, glyphs, hardBreak, horizontal, style, start, finish)

    let prepareCached previous (entry: TranscriptEntry) : TranscriptPrepared = lazy (prepareEntry previous entry)

    let private bodyIndent width kind =
        match kind with
        | Tool
        | Reasoning when width >= 6 -> 4
        | Tool
        | Reasoning
        | UserMessage
        | AssistantMessage when width >= 4 -> 2
        | _ -> 0

    let private decoration text =
        clusters text 0
        |> Array.map (fun cell ->
            { cell with
                role = CellRole.Decoration
                copyText = ""
                sourceStart = -1
                sourceEnd = -1 })

    let private headerRows width spineRole (entry: TranscriptEntry) showDisclosure =
        if String.IsNullOrWhiteSpace entry.label then
            []
        else
            let toolOrReasoning = entry.kind = Tool || entry.kind = Reasoning

            let inset =
                if toolOrReasoning && width >= 6 then 3
                elif toolOrReasoning && width >= 4 then 2
                else 0

            let width = max 1 (width - inset)

            let firstPrefix =
                if inset = 3 then
                    match spineRole with
                    | SpineRole.Start -> "╭─ "
                    | SpineRole.Middle -> "├─ "
                    | SpineRole.End -> "╰─ "
                    | SpineRole.Single -> "╶─ "
                    | SpineRole.None -> "   "
                    |> decoration
                else
                    decoration (String.replicate inset " ")

            let continuationPrefix =
                if inset = 3 then
                    if spineRole = SpineRole.Start || spineRole = SpineRole.Middle then
                        decoration "│  "
                    else
                        decoration "   "
                else
                    firstPrefix

            let isSubagentMessage =
                entry.kind = Message
                && String.Equals(entry.label, "Agent message", StringComparison.Ordinal)

            let marker =
                if showDisclosure then
                    if entry.expanded then "▾ " else "▸ "
                elif isSubagentMessage then
                    "◇ "
                else
                    ""

            let markerCells =
                clusters marker 0
                |> Array.map (fun cell ->
                    { cell with
                        role =
                            if showDisclosure then
                                CellRole.Disclosure
                            else
                                CellRole.Decoration
                        copyText = ""
                        sourceStart = -1
                        sourceEnd = -1 })

            let labelCells = summaryGlyphs width marker entry
            let cells = Array.append markerCells labelCells
            let rows = ResizeArray<TranscriptRow>()
            let mutable first = 0
            let mutable columns = 0

            let add finish =
                let prefix = if rows.Count = 0 then firstPrefix else continuationPrefix

                let content = Array.append prefix cells[first .. finish - 1]
                rows.Add(row entry content true false DetailHeader -1 -1)

                first <- finish
                columns <- 0

            for index = 0 to cells.Length - 1 do
                if columns > 0 && columns + cells[index].width > width then
                    add index

                columns <- columns + cells[index].width

            if first < cells.Length then
                add cells.Length

            rows |> Seq.toList


    let private omissionRow width entry label =
        let label =
            if label = "Recent output" && width < 13 then
                "Recent"
            elif TextWidth.measure label > width then
                if width < 6 then "…" else "…more"
            else
                label

        let label =
            if label.Length > width then
                label.Substring(0, width)
            else
                label

        let cells =
            clusters label 0
            |> Array.map (fun cell ->
                { cell with
                    sourceStart = -1
                    sourceEnd = -1 })

        row entry cells true false Omission -1 -1


    let private streamingIndent width role (entry: TranscriptEntry) =
        let indent = bodyIndent width entry.kind

        if entry.kind = Reasoning && indent = 4 then
            decoration (
                if role = SpineRole.Start || role = SpineRole.Middle then
                    "│ ⋮ "
                else
                    "  ⋮ "
            )
        elif entry.kind = Reasoning || entry.kind = AssistantMessage then
            decoration (String.replicate indent " ")
        else
            [||]

    let private layoutLines width indent (entry: TranscriptEntry) (lines: TranscriptLine array) =
        let rendered = ResizeArray<TranscriptRow>()

        for line in lines do
            let { cells = cells
                  breakAfter = hardBreak
                  horizontal = horizontal
                  style = style
                  lineStart = start
                  lineEnd = finish
                  tableSubRow = tableSubRow } =
                line

            let vocalMeasure =
                if entry.kind = AssistantMessage || entry.kind = UserMessage then
                    min width 74
                else
                    width

            if style = Rule then
                let cells = decoration (String.replicate (max 1 vocalMeasure) "─")
                rendered.Add((row entry cells false false Rule -1 -1).WithPrefix indent)
            elif horizontal then
                let item =
                    TranscriptRow(
                        entry.id,
                        entry.kind,
                        cells,
                        hardBreak,
                        true,
                        style,
                        start,
                        finish,
                        ?tableSubRow = tableSubRow
                    )

                let item =
                    if style = TranscriptStyle.Math && width >= 3 then
                        item.WithPrefix(decoration "  ")
                    else
                        item

                rendered.Add(item.WithPrefix indent)
            else
                let quotePrefix =
                    vocalMeasure >= 6
                    && (match style with
                        | Quote
                        | AlertHeader _
                        | AlertBody _ -> true
                        | _ -> false)

                let lineWidth =
                    if quotePrefix then
                        max 1 (vocalMeasure - 2)
                    else
                        vocalMeasure

                let quoteRail =
                    if quotePrefix then
                        Some(
                            decoration "▎ "
                            |> Array.map (fun cell -> { cell with role = CellRole.QuoteRail })
                        )
                    else
                        None

                let emitSlice content breakAfter sStart sFinish =
                    let item = row entry content breakAfter false style sStart sFinish

                    let item =
                        match quoteRail with
                        | Some rail -> item.WithPrefix rail
                        | None -> item

                    item.WithPrefix indent

                let mutable first = 0
                let mutable columns = 0
                let mutable lastSpace = -1

                let flush ending breakAfter =
                    let count = ending - first
                    let sourceStart = if count = 0 then start else cells[first].sourceStart
                    let sourceEnd = if count = 0 then finish else cells[ending - 1].sourceEnd

                    let content =
                        if count = cells.Length then
                            cells
                        else
                            cells[first .. ending - 1]

                    rendered.Add(emitSlice content breakAfter sourceStart sourceEnd)

                    first <- ending

                for index = 0 to cells.Length - 1 do
                    let cell = cells[index]

                    if columns > 0 && columns + cell.width > lineWidth then
                        let breakAt = lastSpace + 1

                        let ending =
                            if breakAt > first + 1 && breakAt < index then
                                breakAt
                            else
                                index

                        flush ending false
                        columns <- 0
                        lastSpace <- -1

                        for retained = first to index - 1 do
                            columns <- columns + cells[retained].width

                            if cells[retained].text = " " then
                                lastSpace <- retained

                    columns <- columns + cell.width

                    if cell.text = " " then
                        lastSpace <- index

                flush cells.Length hardBreak

        rendered |> Seq.toList

    let layoutPrepared
        width
        role
        (entry: TranscriptEntry)
        (prepared: TranscriptPrepared)
        (previous: IReadOnlyDictionary<TranscriptLine array, TranscriptRow list> option)
        =
        let indent = streamingIndent width role entry
        let width = max 1 (width - bodyIndent width entry.kind)
        let chunks = prepared.Value

        let wrapped =
            Dictionary<TranscriptLine array, TranscriptRow list>(HashIdentity.Reference)

        let render lines =
            let rows =
                match previous with
                | Some cache ->
                    match cache.TryGetValue lines with
                    | true, rows -> rows
                    | _ -> layoutLines width indent entry lines
                | None -> layoutLines width indent entry lines

            wrapped[lines] <- rows
            rows

        let body =
            if
                (entry.kind = Tool || entry.kind = Reasoning || entry.kind = Compacted)
                && entry.text = ""
            then
                []
            else
                (chunks.tail :: chunks.finalized) |> List.rev |> List.collect render

        let header =
            if entry.kind = Tool || entry.kind = Reasoning || entry.kind = Compacted then
                []
            else
                headerRows width SpineRole.None entry (entry.kind = Shell)
                |> List.map (fun row -> row.WithPrefix indent)

        let notice = omissionRow width entry

        let rows =
            if entry.kind = Shell && not entry.expanded then
                if String.IsNullOrEmpty entry.text then
                    header
                else
                    // The bounded preview shows a live tail or a completed
                    // head and tail. The full literal output remains in text.
                    let channel = notice (if entry.complete then "Output" else "Recent output")

                    if body.Length <= 5 then
                        header @ [ channel ] @ body
                    elif entry.complete then
                        header
                        @ [ channel ]
                        @ (body |> List.take 2)
                        @ [ notice "… output omitted (expand)" ]
                        @ (body |> List.skip (body.Length - 2))
                    else
                        header @ [ channel ] @ (body |> List.skip (body.Length - 5))
            else
                header @ body

        rows, (wrapped :> IReadOnlyDictionary<_, _>)

    let private compactedSeamRow width (entry: TranscriptEntry) hasBody =
        let width = max 1 width

        let marker =
            if hasBody then
                if entry.expanded then "▾ " else "▸ "
            else
                ""

        let emblem = "✦ "

        let labelCells = summaryGlyphs (max 1 (width - 8)) (emblem + marker) entry

        let labelWidth = labelCells |> Array.sumBy _.width

        let centerCells =
            Array.append
                (clusters (emblem + marker) 0
                 |> Array.mapi (fun index cell ->
                     { cell with
                         role =
                             if index = 0 then
                                 CellRole.CompactionEmblem
                             else
                                 CellRole.Decoration
                         copyText = ""
                         sourceStart = -1
                         sourceEnd = -1 }))
                labelCells

        let centerWidth = centerCells |> Array.sumBy _.width
        let ruleChar = "─"

        let fullCells =
            if width >= centerWidth + 6 && labelWidth > 0 then
                let rem = width - centerWidth - 2
                let leftLen = max 2 (rem / 2)
                let rightLen = max 2 (rem - leftLen)

                let makeRule text =
                    clusters text 0
                    |> Array.map (fun cell ->
                        { cell with
                            copyText = ""
                            sourceStart = -1
                            sourceEnd = -1 })

                Array.concat
                    [ makeRule (String.replicate leftLen ruleChar + " ")
                      centerCells
                      makeRule (" " + String.replicate rightLen ruleChar) ]
            else
                centerCells

        row entry fullCells true false DetailHeader -1 -1

    let presentRows width spineRole (entry: TranscriptEntry) (body: TranscriptRow list) =
        let indent = bodyIndent width entry.kind
        let continuation = decoration (String.replicate indent " ")

        let withIndent first cont rows =
            rows
            |> List.mapi (fun index (row: TranscriptRow) -> row.WithPrefix(if index = 0 then first else cont))

        if entry.kind = Tool || entry.kind = Reasoning then
            let hasBody = not body.IsEmpty

            let autoFolds =
                entry.complete && (TranscriptPresentation.summaryBadge entry.state).IsNone

            let showDisclosure = hasBody && (autoFolds || List.length body > 4)

            let header = headerRows width spineRole entry showDisclosure
            let continues = spineRole = SpineRole.Start || spineRole = SpineRole.Middle

            let first, bodyCont =
                if indent = 4 then
                    if entry.kind = Reasoning then
                        let trace = decoration (if continues then "│ ⋮ " else "  ⋮ ")

                        trace, trace
                    elif continues then
                        let trunk = decoration "│   "
                        trunk, trunk
                    else
                        decoration "  └ ", continuation
                else
                    continuation, continuation

            let indentBody first continuation rows =
                if entry.kind = Reasoning then
                    rows
                else
                    withIndent first continuation rows

            if entry.expanded || not hasBody then
                header @ indentBody first bodyCont body
            elif autoFolds then
                if header.IsEmpty then
                    indentBody first bodyCont (List.truncate 1 body)
                else
                    header
            elif List.length body <= 4 then
                header @ indentBody first bodyCont body
            else
                let hidden = List.length body - 4
                let noun = if hidden = 1 then "line" else "lines"

                let omitted =
                    (omissionRow (max 1 (width - indent)) entry (sprintf "… %d earlier %s (expand)" hidden noun))
                        .WithPrefix
                        first

                header @ [ omitted ] @ indentBody bodyCont bodyCont (List.skip hidden body)
        elif entry.kind = Compacted then
            let hasBody = not body.IsEmpty
            let seam = compactedSeamRow width entry hasBody

            if entry.expanded && hasBody then
                seam :: withIndent continuation continuation body
            else
                [ seam ]
        elif entry.kind = UserMessage then
            let beam = if indent = 0 then continuation else decoration "▐ "

            // Delivery labels remain above the literal input; its body gets a left beam.
            let headers, content = body |> List.partition (fun row -> row.style = DetailHeader)
            headers @ withIndent beam beam content
        else
            body
