namespace Galatea.Tui

open System
open System.Collections.Generic
open System.Globalization
open Galatea.Terminal
open Markdig
open Markdig.Syntax
open Markdig.Syntax.Inlines

module internal TranscriptLayout =
    open TranscriptMarkdown
    open TranscriptSummaryLayout

    let private row entry glyphs hardBreak horizontal style start finish =
        TranscriptRow(entry.id, entry.kind, glyphs, 0, hardBreak, horizontal, style, start, finish)

    // Capture values here rather than the mutable update workspace.
    let prepareCached simpleSymbols (entry: TranscriptEntry) =
        TranscriptPrepared(entry.text, fun () -> prepareEntry simpleSymbols entry)

    let private preparePlainTail (entry: TranscriptEntry) =
        TranscriptPrepared(entry.text, fun () -> [ clusters entry.text 0, false, false, Prose, 0, entry.text.Length ])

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
                copyText = ""
                sourceStart = -1
                sourceEnd = -1 })
        |> TranscriptSlice.Direct

    let private headerRows simpleSymbols width spineRole (entry: TranscriptEntry) showDisclosure =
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
                    | SpineRole.Start -> if simpleSymbols then "+- " else "╭─ "
                    | SpineRole.Middle -> if simpleSymbols then "|- " else "├─ "
                    | SpineRole.End -> if simpleSymbols then "+- " else "╰─ "
                    | SpineRole.Single -> if simpleSymbols then "-- " else "╶─ "
                    | SpineRole.None -> "   "
                    |> decoration
                else
                    decoration (String.replicate inset " ")

            let continuationPrefix =
                if inset = 3 then
                    if spineRole = SpineRole.Start || spineRole = SpineRole.Middle then
                        decoration (if simpleSymbols then "|  " else "│  ")
                    else
                        decoration "   "
                else
                    firstPrefix

            let isSubagentMessage =
                entry.kind = Message
                && String.Equals(entry.label, "Agent message", StringComparison.Ordinal)

            let marker =
                if showDisclosure then
                    if entry.expanded then
                        if simpleSymbols then "[-] " else "▾ "
                    else if simpleSymbols then
                        "[+] "
                    else
                        "▸ "
                elif isSubagentMessage then
                    if simpleSymbols then "* " else "◇ "
                else
                    ""

            let markerCells =
                clusters marker 0
                |> Array.map (fun cell ->
                    { cell with
                        copyText = ""
                        sourceStart = -1
                        sourceEnd = -1 })

            let labelCells = summaryGlyphs simpleSymbols width marker entry
            let cells = Array.append markerCells labelCells
            let rows = ResizeArray<TranscriptRow>()
            let mutable first = 0
            let mutable columns = 0

            let add finish =
                let prefix = if rows.Count = 0 then firstPrefix else continuationPrefix

                rows.Add(
                    (row entry (TranscriptSlice.Direct cells[first .. finish - 1]) true false DetailHeader -1 -1)
                        .WithPrefix
                        prefix
                )

                first <- finish
                columns <- 0

            for index = 0 to cells.Length - 1 do
                if columns > 0 && columns + cells[index].width > width then
                    add index

                columns <- columns + cells[index].width

            if first < cells.Length then
                add cells.Length

            rows |> Seq.toList


    let private omissionRow simpleSymbols width entry label =
        let label =
            if label = "Recent output" && width < 13 then
                "Recent"
            elif TextWidth.measure label > width then
                if width < 6 then "…" else "…more"
            else
                label

        let label = if simpleSymbols then label.Replace("…", "...") else label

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

        row entry (TranscriptSlice.Direct cells) true false Omission -1 -1


    let layoutPrepared simpleSymbols width (entry: TranscriptEntry) (prepared: TranscriptPrepared) =
        let width = max 1 (width - bodyIndent width entry.kind)

        let rendered = ResizeArray<TranscriptRow>()

        let lines = prepared.Geometry

        for lineIndex = 0 to lines.Length - 1 do
            let cells, hardBreak, horizontal, style, start, finish = lines[lineIndex]

            let glyphs () = prepared.Glyphs lineIndex

            let slice first count =
                TranscriptSlice(cells, first, count, glyphs)

            if horizontal then
                rendered.Add(row entry (slice 0 cells.Length) hardBreak true style start finish)
            else
                let vocalMeasure =
                    if entry.kind = AssistantMessage || entry.kind = UserMessage then
                        min width 74
                    else
                        width

                let quotePrefix = style = Quote && vocalMeasure >= 6

                let lineWidth =
                    if quotePrefix then
                        max 1 (vocalMeasure - 2)
                    else
                        vocalMeasure

                let quoteRail =
                    if quotePrefix then
                        Some(decoration (if simpleSymbols then "| " else "▎ "))
                    else
                        None

                let emitSlice content breakAfter sStart sFinish =
                    let item = row entry content breakAfter false style sStart sFinish

                    match quoteRail with
                    | Some rail -> item.WithPrefix rail
                    | None -> item

                let mutable first = 0
                let mutable columns = 0
                let mutable lastSpace = -1

                let flush ending breakAfter =
                    let count = ending - first
                    let sourceStart = if count = 0 then start else cells[first].sourceStart
                    let sourceEnd = if count = 0 then finish else cells[ending - 1].sourceEnd

                    let content = slice first count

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

                            if cells[retained].IsSpace then
                                lastSpace <- retained

                    columns <- columns + cell.width

                    if cell.IsSpace then
                        lastSpace <- index

                flush cells.Length hardBreak

        let body =
            if
                (entry.kind = Tool || entry.kind = Reasoning || entry.kind = Compacted)
                && entry.text = ""
            then
                []
            else
                rendered |> Seq.toList

        let header =
            if entry.kind = Tool || entry.kind = Reasoning || entry.kind = Compacted then
                []
            else
                headerRows simpleSymbols width SpineRole.None entry (entry.kind = Shell)

        let notice = omissionRow simpleSymbols width entry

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

    let private compactedSeamRow simpleSymbols width (entry: TranscriptEntry) hasBody =
        let width = max 1 width

        let marker =
            if hasBody then
                if entry.expanded then
                    if simpleSymbols then "[-] " else "▾ "
                elif simpleSymbols then
                    "[+] "
                else
                    "▸ "
            else
                ""

        let emblem = if simpleSymbols then "* " else "✦ "

        let labelCells =
            summaryGlyphs simpleSymbols (max 1 (width - 8)) (emblem + marker) entry

        let labelWidth = labelCells |> Array.sumBy _.width

        let centerCells =
            Array.append
                (clusters (emblem + marker) 0
                 |> Array.map (fun cell ->
                     { cell with
                         copyText = ""
                         sourceStart = -1
                         sourceEnd = -1 }))
                labelCells

        let centerWidth = centerCells |> Array.sumBy _.width
        let ruleChar = if simpleSymbols then "-" else "─"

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

        row entry (TranscriptSlice.Direct fullCells) true false DetailHeader -1 -1

    // Cache the full body so streaming appends reuse geometry. Apply the display
    // limit afterwards, including when an append first crosses the limit.
    let presentRows simpleSymbols width spineRole (entry: TranscriptEntry) (body: TranscriptRow list) =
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

            let header = headerRows simpleSymbols width spineRole entry showDisclosure
            let continues = spineRole = SpineRole.Start || spineRole = SpineRole.Middle

            let first, bodyCont =
                if indent = 4 then
                    if entry.kind = Reasoning then
                        let trace =
                            decoration (
                                if continues then
                                    if simpleSymbols then "| : " else "│ ⋮ "
                                elif simpleSymbols then
                                    "  : "
                                else
                                    "  ⋮ "
                            )

                        trace, trace
                    elif continues then
                        let trunk = decoration (if simpleSymbols then "|   " else "│   ")
                        trunk, trunk
                    else
                        decoration (if simpleSymbols then "  | " else "  └ "), continuation
                else
                    continuation, continuation

            if entry.expanded || not hasBody then
                header @ withIndent first bodyCont body
            elif autoFolds then
                if header.IsEmpty then
                    withIndent first bodyCont (List.truncate 1 body)
                else
                    header
            elif List.length body <= 4 then
                header @ withIndent first bodyCont body
            else
                let hidden = List.length body - 4
                let noun = if hidden = 1 then "line" else "lines"

                let omitted =
                    (omissionRow
                        simpleSymbols
                        (max 1 (width - indent))
                        entry
                        (sprintf "… %d earlier %s (expand)" hidden noun))
                        .WithPrefix
                        first

                header @ [ omitted ] @ withIndent bodyCont bodyCont (List.skip hidden body)
        elif entry.kind = Compacted then
            let hasBody = not body.IsEmpty
            let seam = compactedSeamRow simpleSymbols width entry hasBody

            if entry.expanded && hasBody then
                seam :: withIndent continuation continuation body
            else
                [ seam ]
        elif entry.kind = UserMessage then
            let beam =
                if indent = 0 then
                    continuation
                else
                    decoration (if simpleSymbols then "| " else "▐ ")

            // Delivery labels remain above the literal input; its body gets a left beam.
            let headers, content = body |> List.partition (fun row -> row.style = DetailHeader)
            headers @ withIndent beam beam content
        elif entry.kind = AssistantMessage then
            withIndent continuation continuation body
        elif entry.kind = Source && not (CodeHighlight.isDiff entry.text) && width >= 16 then
            let digits = max 2 (string<int> body.Length).Length
            let sep = if simpleSymbols then "| " else "│ "

            body
            |> List.mapi (fun index (row: TranscriptRow) ->
                if row.style = Code then
                    let gutter = sprintf "%*d %s" digits (index + 1) sep
                    row.WithPrefix(decoration gutter)
                else
                    row)
        else
            body

    let private minOption left right =
        match left, right with
        | Some a, Some b -> Some(min a b)
        | Some value, None
        | None, Some value -> Some value
        | None, None -> None

    let private containsLabel labels label =
        labels
        |> List.exists (fun existing -> String.Equals(existing, label, StringComparison.OrdinalIgnoreCase))

    let private plainTailInfo (source: string) =
        let mutable index = 0
        let mutable plain = true

        while plain && index < source.Length do
            let value = source[index]

            if value < char 128 then
                plain <- value <> '\t' && (Char.IsLetterOrDigit value || value = ' ')
            else
                let category = Char.GetUnicodeCategory value

                plain <-
                    category <> UnicodeCategory.Control
                    && category <> UnicodeCategory.LineSeparator
                    && category <> UnicodeCategory.ParagraphSeparator

            index <- index + 1

        plain <- plain && (source.Length = 0 || source[0] <> ' ')

        if not plain then
            None
        else
            let mutable offset = 0
            let mutable lastElementStart = -1

            while offset < source.Length do
                lastElementStart <- offset
                offset <- offset + StringInfo.GetNextTextElementLength(source, offset)

            Some lastElementStart

    let private plainTailText (source: string) =
        source
        |> Seq.forall (fun value ->
            if value < char 128 then
                value <> '\t' && (Char.IsLetterOrDigit value || value = ' ')
            else
                let category = Char.GetUnicodeCategory value

                category <> UnicodeCategory.Control
                && category <> UnicodeCategory.LineSeparator
                && category <> UnicodeCategory.ParagraphSeparator)
        && not (source.Contains('\r') || source.Contains('\n'))

    let private closesFence marker minimumLength (line: string) =
        let mutable index = 0

        while index < line.Length && index < 4 && line[index] = ' ' do
            index <- index + 1

        if index > 3 then
            false
        else
            let start = index

            while index < line.Length && line[index] = marker do
                index <- index + 1

            let length = index - start

            length >= minimumLength
            && (line.Substring index |> Seq.forall (fun value -> value = ' ' || value = '\t'))

    let private plainFenceTail (source: string) =
        if source.Contains('\r') then
            false
        else
            let firstNewline = source.IndexOf('\n')

            if firstNewline < 0 then
                false
            else
                let opening = source.Substring(0, firstNewline)
                let mutable index = 0

                while index < opening.Length && index < 4 && opening[index] = ' ' do
                    index <- index + 1

                if
                    index > 3
                    || index >= opening.Length
                    || (opening[index] <> '`' && opening[index] <> '~')
                then
                    false
                else
                    let marker = opening[index]
                    let runStart = index

                    while index < opening.Length && opening[index] = marker do
                        index <- index + 1

                    let markerCount = index - runStart
                    let info = opening.Substring index

                    if
                        markerCount < 3
                        || (marker = '`' && info.Contains(marker))
                        || (CodeHighlight.language info |> Option.isSome)
                    then
                        false
                    else
                        let mutable lineStart = firstNewline + 1
                        let mutable closed = false

                        while lineStart <= source.Length && not closed do
                            let lineEnd = source.IndexOf('\n', lineStart)
                            let finish = if lineEnd < 0 then source.Length else lineEnd
                            closed <- closesFence marker markerCount (source.Substring(lineStart, finish - lineStart))

                            if lineEnd < 0 then
                                lineStart <- source.Length + 1
                            else
                                lineStart <- lineEnd + 1

                        not closed

    let private createParsedAppendState (source: string) =
        let parsed = Markdown.Parse(source, TranscriptMarkdown.pipeline)
        let blocks = parsed |> Seq.toArray
        let lines = splitLines source |> List.toArray
        let offsets = lines |> Array.map (fun (_, offset, _) -> offset)
        let ignored = Array.create source.Length false
        let labels = ResizeArray<string>()
        let labelSet = HashSet<string>(StringComparer.OrdinalIgnoreCase)
        let mutable referenceDefinitionStart = None

        let lineAt position =
            let mutable low = 0
            let mutable high = offsets.Length - 1
            let mutable result = 0

            while low <= high do
                let middle = (low + high) / 2

                if offsets[middle] <= position then
                    result <- middle
                    low <- middle + 1
                else
                    high <- middle - 1

            result

        let blockStart (block: Block) =
            if offsets.Length = 0 then
                0
            else
                offsets[lineAt (max 0 block.Span.Start)]

        // Ranges use an exclusive end. Markdig spans have an inclusive End.
        let markSpan start finish =
            for index = max 0 start to min source.Length finish - 1 do
                ignored[index] <- true

        let markCodeLines (block: Block) =
            if lines.Length > 0 then
                let first = lineAt (max 0 block.Span.Start)
                let last = lineAt (max 0 (blockEnd block))

                for index = first to last do
                    let line, offset, _ = lines[index]
                    markSpan offset (offset + line.Length)

        let rec walkInline (item: Inline) =
            match item with
            | :? LinkInline as link ->
                // Resolved inline and reference links cannot be affected by an
                // appended definition, so their brackets are not candidates.
                markSpan link.Span.Start (link.Span.End + 1)

                for child in link do
                    walkInline child
            | :? CodeInline as code -> markSpan code.Span.Start (code.Span.End + 1)
            | :? ContainerInline as container ->
                for child in container do
                    walkInline child
            | _ -> ()

        let rec walkBlock rootStart (block: Block) =
            match block with
            | :? FencedCodeBlock
            | :? CodeBlock -> markCodeLines block
            | :? LinkReferenceDefinition as definition ->
                markSpan definition.Span.Start (definition.Span.End + 1)
                referenceDefinitionStart <- minOption referenceDefinitionStart (Some rootStart)

                definition.Label
                |> Option.ofObj
                |> Option.iter (fun label ->
                    if labelSet.Add label then
                        labels.Add label)
            | :? LinkReferenceDefinitionGroup as definitions ->
                for child in definitions do
                    walkBlock rootStart child
            | :? LeafBlock as leaf ->
                leaf.Inline
                |> Option.ofObj
                |> Option.iter (fun inlineBlock ->
                    for child in inlineBlock do
                        walkInline child)
            | :? ContainerBlock as container ->
                for child in container do
                    walkBlock rootStart child
            | _ -> ()

        for block in blocks do
            walkBlock (blockStart block) block

        // Store the root block start rather than the '[' offset: a reference can
        // change formatting throughout its paragraph or enclosing list/quote.
        let mutable firstReferenceBlock = None
        let mutable index = 0

        while firstReferenceBlock.IsNone && index < source.Length do
            if source[index] = '[' && not ignored[index] then
                let mutable slashes = 0
                let mutable previous = index - 1

                while previous >= 0 && source[previous] = '\\' do
                    slashes <- slashes + 1
                    previous <- previous - 1

                if slashes % 2 = 0 then
                    let root =
                        blocks
                        |> Array.tryFind (fun block -> block.Span.Start <= index && block.Span.End >= index)
                        |> Option.map blockStart
                        |> Option.defaultValue 0

                    firstReferenceBlock <- Some root

            index <- index + 1

        let stablePrefix =
            if blocks.Length = 0 then
                0
            else
                let last = blocks[blocks.Length - 1]

                match last with
                | :? FencedCodeBlock as fence when
                    fence.ClosingFencedCharCount > 0
                    && source.EndsWith("\n", StringComparison.Ordinal)
                    ->
                    source.Length
                | _ when
                    source.EndsWith("\n\n", StringComparison.Ordinal)
                    && not (last :? ContainerBlock)
                    && not (last :? HtmlBlock)
                    ->
                    source.Length
                | _ -> blockStart last

        { stablePrefix = stablePrefix
          firstReferenceBlock = firstReferenceBlock
          referenceDefinitionStart = referenceDefinitionStart
          referenceLabels = labels |> Seq.toList
          plainTail = false
          trailingElementStart = -1
          fenceTail = false }

    let createAppendState (source: string) =
        if plainFenceTail source then
            { stablePrefix = 0
              firstReferenceBlock = None
              referenceDefinitionStart = None
              referenceLabels = []
              plainTail = false
              trailingElementStart = -1
              fenceTail = true }
        else
            match plainTailInfo source with
            | Some trailingElementStart ->
                { stablePrefix = 0
                  firstReferenceBlock = None
                  referenceDefinitionStart = None
                  referenceLabels = []
                  plainTail = true
                  trailingElementStart = trailingElementStart
                  fenceTail = false }
            | None -> createParsedAppendState source

    let private plainAppendState (source: string) =
        if plainTailText source then
            let mutable offset = 0
            let mutable trailingElementStart = -1

            while offset < source.Length do
                trailingElementStart <- offset
                offset <- offset + StringInfo.GetNextTextElementLength(source, offset)

            { stablePrefix = 0
              firstReferenceBlock = None
              referenceDefinitionStart = None
              referenceLabels = []
              plainTail = true
              trailingElementStart = trailingElementStart
              fenceTail = false }
        else
            { stablePrefix = 0
              firstReferenceBlock = None
              referenceDefinitionStart = None
              referenceLabels = []
              plainTail = false
              trailingElementStart = -1
              fenceTail = false }

    let layoutAppended
        simpleSymbols
        width
        (before: TranscriptEntry)
        (beforeState: TranscriptAppendState)
        (sourceChange: TranscriptSourceChange option)
        (previous: TranscriptRow list)
        (entry: TranscriptEntry)
        =
        let samePresentation =
            before.id = entry.id
            && before.kind = entry.kind
            && before.summary = entry.summary
            && before.expanded = entry.expanded

        let appendedText =
            match sourceChange with
            | Some(TranscriptSourceChange.Append(previousLength, suffix)) when
                previousLength = before.text.Length
                && entry.text.Length = previousLength + suffix.Length
                ->
                suffix
            | Some TranscriptSourceChange.Unknown -> ""
            // A frame may consume several deferred transitions. The latest
            // proof then starts after the cached layout; validate that older
            // prefix once before reusing its geometry.
            | _ when entry.text.StartsWith(before.text, StringComparison.Ordinal) ->
                entry.text.Substring before.text.Length
            | _ -> ""

        let plainAppend = beforeState.plainTail && plainTailText appendedText

        let fenceAppend =
            beforeState.fenceTail
            && before.text.Length > 0
            && before.text[before.text.Length - 1] >= ' '
            && before.text[before.text.Length - 1] < char 127
            && appendedText.Length > 0
            && not (
                appendedText.Contains('\r')
                || appendedText.Contains('\n')
                || appendedText.Contains('\t')
                || appendedText.Contains('`')
                || appendedText.Contains('~')
            )
            && (appendedText
                |> Seq.forall (fun value -> value < char 128 && not (Char.IsControl value)))

        let plainCut =
            if plainAppend then
                previous
                |> List.fold
                    (fun candidate row ->
                        if
                            row.sourceStart >= 0
                            && row.sourceStart <= beforeState.trailingElementStart
                            && row.sourceEnd > beforeState.trailingElementStart
                        then
                            Some row.sourceStart
                        else
                            candidate)
                    None
            else
                None

        let initialCut =
            match plainCut with
            | Some cut -> cut
            | None -> beforeState.stablePrefix

        if
            before.complete
            || not samePresentation
            || before.kind = Source
            || before.kind = UserMessage
            || before.kind = Shell
            || before.text.Contains('\r')
            || entry.text.Contains('\r')
            || (beforeState.plainTail && not plainAppend)
            || (beforeState.stablePrefix = 0 && not plainAppend && not fenceAppend)
            || appendedText.Length = 0
            || (plainAppend && plainCut.IsNone)
        then
            None
        elif fenceAppend then
            match previous |> List.tryLast with
            | Some last when
                last.entryId = entry.id
                && last.sourceStart >= 0
                && last.sourceEnd = before.text.Length
                && last.horizontal
                && last.style = Code
                ->
                let updated = last.AppendCode(appendedText, entry.text.Length)
                let retained = previous |> List.take (List.length previous - 1)

                Some(
                    retained @ [ updated ],
                    { beforeState with
                        trailingElementStart = -1 }
                )
            | _ -> None
        else
            let suffixEntry =
                { entry with
                    summary = TranscriptSummary.plain ""
                    text = entry.text.Substring initialCut }

            // This is bounded by the unstable tail, not the original transcript.
            // It deliberately stores only the compact summary below.
            let suffixState =
                if plainAppend then
                    plainAppendState suffixEntry.text
                else
                    createAppendState suffixEntry.text

            let addedDefinition =
                suffixState.referenceLabels
                |> List.exists (fun label -> not (containsLabel beforeState.referenceLabels label))

            let referenceCut =
                match addedDefinition, beforeState.firstReferenceBlock, suffixState.firstReferenceBlock with
                | true, Some candidate, _ ->
                    Some(min candidate (defaultArg beforeState.referenceDefinitionStart candidate))
                | _, _, Some _ when not beforeState.referenceLabels.IsEmpty -> beforeState.referenceDefinitionStart
                | _ -> None

            let cut = min initialCut (defaultArg referenceCut initialCut)

            if cut = 0 then
                None
            else
                let suffixEntry =
                    { suffixEntry with
                        text = entry.text.Substring cut }

                let suffixPrepared =
                    if plainAppend then
                        preparePlainTail suffixEntry
                    else
                        prepareCached simpleSymbols suffixEntry

                let retained =
                    previous
                    |> List.takeWhile (fun row ->
                        row.sourceStart < 0 || (row.sourceStart < cut && row.sourceEnd <= cut))

                let shifted =
                    layoutPrepared simpleSymbols width suffixEntry suffixPrepared
                    |> List.map (fun row -> row.Shift cut)

                let finalSuffixState =
                    if cut = beforeState.stablePrefix then suffixState
                    elif plainAppend then plainAppendState suffixEntry.text
                    else createAppendState suffixEntry.text

                let retainedCandidate =
                    beforeState.firstReferenceBlock |> Option.filter (fun start -> start < cut)

                let tailCandidate = finalSuffixState.firstReferenceBlock |> Option.map ((+) cut)

                let retainedDefinition =
                    beforeState.referenceDefinitionStart |> Option.filter (fun start -> start < cut)

                let tailDefinition =
                    finalSuffixState.referenceDefinitionStart |> Option.map ((+) cut)

                let mergedLabels =
                    beforeState.referenceLabels
                    @ (finalSuffixState.referenceLabels
                       |> List.filter (fun label -> not (containsLabel beforeState.referenceLabels label)))

                let nextState =
                    { stablePrefix = cut + finalSuffixState.stablePrefix
                      firstReferenceBlock = minOption retainedCandidate tailCandidate
                      referenceDefinitionStart = minOption retainedDefinition tailDefinition
                      referenceLabels = mergedLabels
                      plainTail = plainAppend
                      fenceTail = false
                      trailingElementStart =
                        if plainAppend then
                            cut + finalSuffixState.trailingElementStart
                        else
                            -1 }

                Some(retained @ shifted, nextState)
