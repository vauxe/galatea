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
                sourceEnd = -1
            })

    let private headerRows width (entry: TranscriptEntry) showDisclosure hidden =
        let toolOrReasoning = entry.kind = Tool || entry.kind = Reasoning

        if not toolOrReasoning && String.IsNullOrWhiteSpace entry.label then
            []
        else
            let badgeWidth =
                entry.summary.parts
                |> List.tryPick (fun (role, text) ->
                    if role = StatusPart then
                        Some(TextWidth.measure text)
                    else
                        None)
                |> Option.defaultValue 0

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
                        sourceEnd = -1
                    })

            let minimum = TextWidth.measure marker + max 1 badgeWidth

            let success =
                if
                    toolOrReasoning
                    && badgeWidth = 0
                    && width > minimum + 2
                    && (entry.state = ItemState.Complete || entry.state = ItemState.Returned)
                then
                    decoration " ✓"
                    |> Array.map (fun cell ->
                        { cell with
                            role = CellRole.DetailSuccess
                        })
                else
                    [||]

            let width = width - success.Length

            let omission =
                if hidden = 0 then
                    ""
                else
                    let count = sprintf " … %d" hidden

                    if width - TextWidth.measure count >= minimum then count
                    elif width > minimum then "…"
                    else ""

            let labelWidth = width - TextWidth.measure omission
            let labelCells = summaryGlyphs labelWidth marker entry
            let cells = Array.concat [ markerCells; labelCells; decoration omission; success ]
            let width = width + success.Length
            let rows = ResizeArray<TranscriptRow>()
            let mutable first = 0
            let mutable columns = 0

            let add finish =
                rows.Add(row entry cells[first .. finish - 1] true false DetailHeader -1 -1)

                first <- finish
                columns <- 0

            if toolOrReasoning && not (entry.kind = Tool && entry.expanded) then
                let mutable finish = 0

                while finish < cells.Length && columns + cells[finish].width <= width do
                    columns <- columns + cells[finish].width
                    finish <- finish + 1

                add finish
            else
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
                    sourceEnd = -1
                })

        row entry cells true false Omission -1 -1


    let private detailRail indent =
        if indent = 0 then
            [||]
        else
            decoration "┆ "
            |> Array.map (fun cell -> { cell with role = CellRole.DetailRail })

    let private layoutLines width indent (entry: TranscriptEntry) (lines: TranscriptLine array) =
        let rendered = ResizeArray<TranscriptRow>()

        for line in lines do
            let {
                    cells = cells
                    breakAfter = hardBreak
                    horizontal = horizontal
                    style = style
                    lineStart = start
                    lineEnd = finish
                    tableSubRow = tableSubRow
                } =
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
                let railCount =
                    if vocalMeasure < 6 then
                        0
                    else
                        min line.quoteDepth ((vocalMeasure - 2) / 2)

                let lineWidth = vocalMeasure - 2 * railCount

                let quoteRail =
                    [|
                        for depth in 0 .. railCount - 1 do
                            for cell in decoration "▎ " do
                                yield
                                    { cell with
                                        role = CellRole.QuoteRail depth
                                    }
                    |]

                let emitSlice content breakAfter sStart sFinish =
                    let item = row entry content breakAfter false style sStart sFinish

                    let item = if railCount > 0 then item.WithPrefix quoteRail else item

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
        (entry: TranscriptEntry)
        (prepared: TranscriptPrepared)
        (previous: IReadOnlyDictionary<TranscriptLine array, TranscriptRow list> option)
        =
        let widthOfIndent = bodyIndent width entry.kind

        let indent =
            match entry.kind with
            | Tool
            | Reasoning -> detailRail widthOfIndent
            | AssistantMessage -> decoration (String.replicate widthOfIndent " ")
            | _ -> [||]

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
                headerRows width entry (entry.kind = Shell) 0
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
                         sourceEnd = -1
                     }))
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
                            sourceEnd = -1
                        })

                Array.concat
                    [
                        makeRule (String.replicate leftLen ruleChar + " ")
                        centerCells
                        makeRule (" " + String.replicate rightLen ruleChar)
                    ]
            else
                centerCells

        row entry fullCells true false DetailHeader -1 -1

    let presentRows width (entry: TranscriptEntry) (body: TranscriptRow list) =
        let indent = bodyIndent width entry.kind
        let continuation = decoration (String.replicate indent " ")

        let withIndent first cont rows =
            rows
            |> List.mapi (fun index (row: TranscriptRow) -> row.WithPrefix(if index = 0 then first else cont))

        let retry =
            if entry.readFailed then
                layoutLines
                    (max 1 (width - indent))
                    (if entry.kind = Tool || entry.kind = Reasoning then
                         detailRail indent
                     else
                         continuation)
                    entry
                    [|
                        {
                            quoteDepth = 0
                            cells = decoration "Full text could not be loaded. Press Enter on this message to retry."
                            breakAfter = true
                            horizontal = false
                            style = ReadFailure
                            lineStart = -1
                            lineEnd = -1
                            tableSubRow = None
                        }
                    |]
            else
                []

        if entry.kind = Tool || entry.kind = Reasoning then
            let hidden = if entry.expanded then 0 else max 0 (body.Length - 3)
            headerRows width entry true hidden @ List.skip hidden body @ retry
        elif entry.kind = Compacted then
            let hasBody = not body.IsEmpty
            let seam = compactedSeamRow width entry hasBody

            if entry.expanded && hasBody then
                seam :: withIndent continuation continuation body
            else
                [ seam ]
        elif entry.kind = UserMessage then
            let headers, content = body |> List.partition (fun row -> row.style = DetailHeader)

            let divider =
                row entry (decoration (String.replicate width "─")) true false UserDivider -1 -1

            let beam =
                if indent = 0 then
                    continuation
                else
                    decoration "▐ "
                    |> Array.map (fun cell -> { cell with role = CellRole.UserBeam })

            divider :: (headers @ withIndent beam beam content @ retry @ [ divider ])
        else
            body @ retry
