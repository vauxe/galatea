namespace Galatea.Tui

open type TokenKind

open System
open System.Collections.Generic
open System.Globalization
open Galatea.Terminal
open Markdig
open Markdig.Extensions.TaskLists
open Markdig.Parsers
open Markdig.Syntax
open Markdig.Syntax.Inlines

module internal TranscriptMarkdown =
    let private lineNumberGutter =
        System.Text.RegularExpressions.Regex(
            @"^\s*([0-9]+)(\t|\s*│\s?|\s*\|\s)",
            System.Text.RegularExpressions.RegexOptions.CultureInvariant
            ||| System.Text.RegularExpressions.RegexOptions.NonBacktracking
        )

    let private gutterPrefixes (lines: string array) =
        let gutters = lines |> Array.map lineNumberGutter.Match

        let numbered =
            gutters
            |> Array.mapi (fun index gutter -> index, gutter)
            |> Array.choose (fun (index, gutter) ->
                if gutter.Success then
                    match
                        Int64.TryParse(gutter.Groups[1].ValueSpan, NumberStyles.Integer, CultureInfo.InvariantCulture)
                    with
                    | true, number -> Some(number - int64 index, gutter.Groups[2].Value.Trim())
                    | _ -> None
                else
                    None)

        let consistent =
            numbered.Length = (lines |> Array.filter (String.IsNullOrWhiteSpace >> not) |> Array.length)
            && match Array.tryHead numbered with
               | Some(offset, separator) ->
                   (separator <> "|" || numbered.Length > 1)
                   && numbered
                      |> Array.forall (fun (nextOffset, next) -> next = separator && nextOffset = offset)
               | None -> false

        gutters |> Array.map (fun gutter -> if consistent then gutter.Length else 0)

    let private codeCopyPrefix start diff (line: string) =
        if diff && start < line.Length then
            let content = line.Substring start

            if
                (content.StartsWith('+')
                 && not (content.StartsWith("+++", StringComparison.Ordinal)))
                || (content.StartsWith('-')
                    && not (content.StartsWith("---", StringComparison.Ordinal)))
                || content.StartsWith(' ')
            then
                start + 1
            else
                start
        else
            start

    let private codeCopyPrefixes diff lines =
        gutterPrefixes lines
        |> Array.mapi (fun index start -> codeCopyPrefix start diff lines[index])

    let cleanCodeCopy diff (text: string) =
        let lines = text.Split('\n')
        let prefixes = codeCopyPrefixes diff lines

        lines
        |> Array.mapi (fun index line -> line.Substring prefixes[index])
        |> String.concat "\n"

    let private inlineOwnerKey = obj ()

    let private unescapedCloser (line: string) (closer: string) =
        let mutable index = line.IndexOf(closer, 2, StringComparison.Ordinal)

        while index >= 0 && TranscriptMath.isEscaped line index do
            index <- line.IndexOf(closer, index + 1, StringComparison.Ordinal)

        index

    type private MathBlock(parser, closer: string) =
        inherit LeafBlock(parser)
        member _.Closer = closer
        member val Closed = false with get, set
        member val Body = ResizeArray<struct (int * int)>()

    type private MathBlockParser() as this =
        inherit BlockParser()

        do this.OpeningCharacters <- [| '$'; '\\' |]

        override _.TryOpen(processor) =
            let line = processor.Line.ToString().TrimEnd()

            if processor.IsCodeIndent then
                BlockState.None
            else
                let closer =
                    if
                        line.StartsWith("$$", StringComparison.Ordinal)
                        && not (line.StartsWith("$$$", StringComparison.Ordinal))
                    then
                        "$$"
                    elif line.StartsWith("\\[", StringComparison.Ordinal) then
                        "\\]"
                    else
                        ""

                if closer = "" then
                    BlockState.None
                elif
                    match processor.CurrentBlock, processor.Context with
                    | (:? ParagraphBlock as paragraph), NonNull context ->
                        match context.Properties.TryGetValue inlineOwnerKey with
                        | true, (:? Lazy<int array> as owners) -> owners.Value[processor.Start] >= paragraph.Span.Start
                        | _ -> false
                    | _ -> false
                then
                    BlockState.None
                else
                    let start = processor.Start
                    let ending = unescapedCloser line closer

                    if
                        ending >= 0
                        && (ending = 2
                            || ending <> line.Length - closer.Length
                            || line.AsSpan(2, ending - 2).IsWhiteSpace())
                    then
                        BlockState.None
                    else
                        let block =
                            MathBlock(
                                this,
                                closer,
                                Column = processor.Column,
                                Span = SourceSpan(start, processor.Line.End)
                            )

                        processor.NewBlocks.Push block

                        if ending >= 0 then
                            block.Closed <- true
                            block.Body.Add(struct (start + 2, start + ending))
                            BlockState.BreakDiscard
                        else
                            if line.Length > 2 then
                                block.Body.Add(struct (start + 2, processor.Line.End + 1))

                            BlockState.ContinueDiscard

        override _.TryContinue(processor, block) =
            let math = block :?> MathBlock
            math.UpdateSpanEnd processor.Line.End

            let line = processor.Line.ToString().TrimEnd()
            let start = processor.StartBeforeIndent
            let ending = line.Length - math.Closer.Length

            if
                line.EndsWith(math.Closer, StringComparison.Ordinal)
                && not (TranscriptMath.isEscaped line ending)
            then
                if line.TrimStart() <> math.Closer then
                    math.Body.Add(struct (start, processor.Line.Start + ending))

                math.Closed <- true
                BlockState.BreakDiscard
            else
                math.Body.Add(struct (start, max start (processor.Line.End + 1)))
                BlockState.ContinueDiscard

    let private pipelineBuilder () =
        MarkdownPipelineBuilder()
            .UsePipeTables()
            .UseTaskLists()
            .UseEmphasisExtras()
            .UseAutoLinks()
            .UsePreciseSourceLocation()

    let private inlinePipeline = pipelineBuilder().Build()

    let private pipeline =
        let builder = pipelineBuilder ()
        builder.BlockParsers.Insert(0, MathBlockParser())
        builder.Build()

    let private linkTail (link: LinkInline) =
        match link.LastChild with
        | NonNull last when not link.IsAutoLink -> Some(SourceSpan(last.Span.End + 1, link.Span.End))
        | _ -> None

    let private markLinkDestination mark (link: LinkInline) =
        let markSpan (span: SourceSpan) =
            if span.Start >= 0 && span.End >= span.Start then
                mark span

        if not (String.IsNullOrEmpty link.Url) then
            markSpan link.UrlSpan

        if not (String.IsNullOrEmpty link.Title) then
            markSpan link.TitleSpan

    let private inlineOwners (source: string) =
        let owners = Array.create source.Length -1

        let mark owner (span: SourceSpan) =
            for index = max 0 span.Start to min (source.Length - 1) span.End do
                owners[index] <- max owners[index] owner

        let baseline = Markdown.Parse(source, inlinePipeline)

        for item in baseline.Descendants<Inline>() do
            match item with
            | :? CodeInline
            | :? AutolinkInline -> mark item.Span.Start item.Span
            | :? LinkInline as link ->
                let markOwned = mark item.Span.Start
                linkTail link |> Option.iter markOwned
                markLinkDestination markOwned link
            | _ -> ()

        owners

    let parse (source: string) =
        let context = MarkdownParserContext()

        // A block opener can interrupt a paragraph unless a preceding inline owns it.
        if source.Contains('`') || source.Contains('[') || source.Contains('<') then
            context.Properties[inlineOwnerKey] <- lazy (inlineOwners source)

        Markdown.Parse(source, pipeline, context)

    /// The grapheme boundary at or before an offset.
    let snap (text: string) offset =
        let offset = max 0 (min text.Length offset)
        let mutable position = 0
        let mutable boundary = 0

        while position < offset do
            position <- position + StringInfo.GetNextTextElementLength(text, position)

            if position <= offset then
                boundary <- position

        boundary

    let private fencedEnd (fence: FencedCodeBlock) =
        if fence.Lines.Count = 0 then
            fence.Span.End
        else
            let last = fence.Lines.Lines[fence.Lines.Count - 1]
            max fence.Span.End (max last.Position last.Slice.End)

    // Container code has its own prefix mapping.
    let private blockEnd (block: Block) =
        match block with
        | :? FencedCodeBlock as fence when (fence.Parent :? MarkdownDocument) -> fencedEnd fence
        | _ -> block.Span.End

    let private ascii = Array.init 128 (char >> string<char>)

    let private elementAt (text: string) offset =
        let length = StringInfo.GetNextTextElementLength(text, offset)

        if length = 1 && int text[offset] < ascii.Length then
            ascii[int text[offset]]
        else
            text.Substring(offset, length)

    let clusters (text: string) baseOffset : TranscriptCell array =
        let elements = StringInfo.GetTextElementEnumerator text

        [|
            while elements.MoveNext() do
                let value = elementAt text elements.ElementIndex
                let measured = TextWidth.measure value
                let copy = if value |> Seq.exists Char.IsControl then "�" else value
                let start = baseOffset + elements.ElementIndex
                let finish = start + value.Length

                if value = "\t" then
                    for index = 1 to 4 do
                        yield
                            {
                                text = " "
                                copyText = if index = 1 then "\t" else ""
                                width = 1
                                sourceStart = start
                                sourceEnd = finish
                                emphasis = InlineStyle.None
                                token = Plain
                                role = CellRole.Source
                                link = ""
                            }
                else
                    yield
                        {
                            text = if measured = 0 then " " else copy
                            copyText = copy
                            width = max 1 measured
                            sourceStart = start
                            sourceEnd = finish
                            emphasis = InlineStyle.None
                            token = Plain
                            role = CellRole.Source
                            link = ""
                        }
        |]

    /// Cells of a code line with the token of each character.
    let private codeCells (line: string) baseOffset (tokens: TokenKind array) =
        clusters line baseOffset
        |> Array.map (fun cell ->
            let index = cell.sourceStart - baseOffset

            if index >= 0 && index < tokens.Length then
                { cell with token = tokens[index] }
            else
                cell)

    let private replacement display copy start finish style =
        clusters (if display = "" then " " else display) start
        |> Array.mapi (fun index cell ->
            { cell with
                copyText = if index = 0 then copy else ""
                sourceStart = start
                sourceEnd = finish
                emphasis = style
            })

    let private markBrackets (source: string) (localBrackets: HashSet<int>) start finish =
        for index = max 0 start to min source.Length finish - 1 do
            if source[index] = '[' then
                localBrackets.Add index |> ignore

    let private breakTagEnd (source: string) start finish =
        if
            start + 3 < finish
            && source[start] = '<'
            && (source[start + 1] = 'b' || source[start + 1] = 'B')
            && (source[start + 2] = 'r' || source[start + 2] = 'R')
        then
            let mutable index = start + 3

            while index < finish
                  && (source[index] = ' ' || (source[index] >= '\t' && source[index] <= '\r')) do
                index <- index + 1

            if index < finish && source[index] = '/' then
                index <- index + 1

            if index < finish && source[index] = '>' then
                index + 1
            else
                start
        else
            start

    [<NoComparison>]
    type private InlineMap =
        {
            hidden: bool array
            styles: InlineStyle array
            links: string array
            localBrackets: HashSet<int>
            replacements: Dictionary<int, TranscriptCell array>
            tableBreaks: Dictionary<int, int>
        }

    let private inlineMap (source: string) (parsed: MarkdownDocument) =
        let hidden = Array.create source.Length false
        let styles = Array.create source.Length InlineStyle.None
        let links = Array.create source.Length ""
        let localBrackets = HashSet<int>()
        let replacements = Dictionary<int, TranscriptCell array>()
        let tableBreaks = Dictionary<int, int>()
        let excluded = Array.create source.Length false
        let math = Array.create source.Length false

        let fill (target: bool array) start finish =
            for index = max 0 start to min source.Length finish - 1 do
                target[index] <- true

        let mark = fill hidden
        let exclude = fill excluded

        let overlapsMath start finish =
            let mutable index = max 0 start
            let finish = min source.Length finish

            while index < finish && not math[index] do
                index <- index + 1

            index < finish

        let apply start finish style =
            for index = max 0 start to min source.Length finish - 1 do
                styles[index] <- styles[index] ||| style

        let linkText start finish target =
            for index = max 0 start to min source.Length finish - 1 do
                links[index] <- target

        let escapable value =
            (value >= '!' && value <= '/')
            || (value >= ':' && value <= '@')
            || (value >= '[' && value <= '`')
            || (value >= '{' && value <= '~')

        let pending = System.Collections.Generic.Stack<Inline>()
        let blocks = System.Collections.Generic.Stack<Block>()
        let nodes = ResizeArray<Inline>()
        let tableCells = ResizeArray<SourceSpan>()

        let pushChildren (container: ContainerInline) =
            let mutable child = container.LastChild

            while not (isNull child) do
                pending.Push(nonNull child)
                child <- (nonNull child).PreviousSibling

        let pushBlocks (container: ContainerBlock) =
            for index = container.Count - 1 downto 0 do
                blocks.Push container[index]

        let excludeBlock (block: Block) =
            exclude block.Span.Start (blockEnd block + 1)

        pushBlocks parsed

        while blocks.Count > 0 do
            match blocks.Pop() with
            | :? MathBlock as block -> excludeBlock block
            | :? FencedCodeBlock as fence -> exclude fence.Span.Start (fencedEnd fence + 1)
            | :? CodeBlock as block -> excludeBlock block
            | :? HtmlBlock as block -> excludeBlock block
            | :? LinkReferenceDefinitionGroup as block ->
                for child in block do
                    excludeBlock child
            | :? Extensions.Tables.TableCell as cell ->
                if
                    cell.Span.Start >= 0
                    && cell.Span.Start <= cell.Span.End
                    && cell.Span.End < source.Length
                then
                    tableCells.Add cell.Span

                pushBlocks cell
            | :? ContainerBlock as container -> pushBlocks container
            | :? LeafBlock as leaf ->
                leaf.Inline |> Option.ofObj |> Option.iter pushChildren

                while pending.Count > 0 do
                    let item = pending.Pop()
                    nodes.Add item

                    match item with
                    | :? CodeInline
                    | :? AutolinkInline -> exclude item.Span.Start (item.Span.End + 1)
                    | :? HtmlInline when breakTagEnd source item.Span.Start (item.Span.End + 1) <= item.Span.Start ->
                        exclude item.Span.Start (item.Span.End + 1)
                    | :? LinkInline as link ->
                        let excludeSpan (span: SourceSpan) = exclude span.Start (span.End + 1)

                        match linkTail link with
                        | Some span -> excludeSpan span
                        | None -> markLinkDestination excludeSpan link

                        if not link.IsImage then
                            pushChildren link
                    | :? ContainerInline as container -> pushChildren container
                    | _ -> ()
            | _ -> ()

        for cell in tableCells do
            let finish = cell.End + 1
            exclude (cell.Start - 1) cell.Start
            exclude finish (finish + 1)
            let mutable index = cell.Start

            while index < finish do
                let next =
                    if
                        source[index] = '<'
                        && not excluded[index]
                        && not (TranscriptMath.isEscaped source index)
                    then
                        breakTagEnd source index finish
                    else
                        index

                if next > index then
                    tableBreaks[index] <- next
                    exclude index next

                index <- max (index + 1) next

        for span in TranscriptMath.inlineSpans source excluded do
            let raw = source.Substring(span.start, span.finish - span.start)
            let body = source.Substring(span.bodyStart, span.bodyEnd - span.bodyStart)

            replacements[span.start] <-
                replacement (TranscriptMath.render body) raw span.start span.finish InlineStyle.Math

            fill math span.start span.finish
            markBrackets source localBrackets span.start span.finish

        // Markdig's source spans include delimiters and resolve references across blocks.
        let walk (item: Inline) =
            match item with
            | :? EmphasisInline as emphasis ->
                let count = emphasis.DelimiterCount
                let opening = emphasis.Span.Start
                let closing = emphasis.Span.End - count + 1

                if not (overlapsMath opening (opening + count) || overlapsMath closing (closing + count)) then
                    mark opening (opening + count)
                    mark closing (closing + count)

                    let style =
                        if emphasis.DelimiterChar = '~' then InlineStyle.Strike
                        elif count >= 2 then InlineStyle.Strong
                        else InlineStyle.Emphasis

                    apply (opening + count) closing style
            | :? CodeInline as code ->
                let mutable count = 0

                let start = code.Span.Start
                let finish = min (source.Length - 1) code.Span.End

                while start >= 0
                      && start <= finish
                      && count <= finish - start
                      && source[start + count] = '`' do
                    count <- count + 1

                if count > 0 then
                    mark code.Span.Start (code.Span.Start + count)
                    mark (code.Span.End - count + 1) (code.Span.End + 1)
                    apply (code.Span.Start + count) (code.Span.End - count + 1) InlineStyle.Code

                    markBrackets source localBrackets start (finish + 1)
            | :? LinkInline as link when not link.IsImage ->
                let children = [ for child in link -> child ]

                match children with
                | first :: _ ->
                    let last = List.last children
                    let opening = link.Span.Start
                    let closing = last.Span.End + 1

                    if
                        isNull link.Reference
                        && opening >= 0
                        && opening < source.Length
                        && closing > opening
                        && closing < source.Length - 1
                        && source[opening] = '['
                        && source[closing] = ']'
                        && source[closing + 1] = '('
                    then
                        localBrackets.Add opening |> ignore

                    if
                        not (
                            overlapsMath opening first.Span.Start
                            || overlapsMath closing (link.Span.End + 1)
                        )
                    then
                        mark opening first.Span.Start
                        mark closing (link.Span.End + 1)
                        apply first.Span.Start closing InlineStyle.Link
                        linkText first.Span.Start closing (link.Url |> Option.ofObj |> Option.defaultValue "")
                | [] -> ()
            | :? TaskList as task ->
                let start = task.Span.Start
                let finish = task.Span.End + 1

                let glyph, style =
                    if task.Checked then
                        "☑", InlineStyle.TaskChecked
                    else
                        "☐", InlineStyle.TaskUnchecked

                replacements[start] <- replacement glyph (source.Substring(start, finish - start)) start finish style
                localBrackets.Add start |> ignore
            | :? LiteralInline as literal ->
                // Consume an escape pair together so a run of backslashes
                // retains one visible backslash for each pair.
                let mutable index = max 0 literal.Span.Start
                let finish = min source.Length (literal.Span.End + 1)

                while index < finish do
                    if
                        index + 1 < source.Length
                        && not math[index]
                        && source[index] = '\\'
                        && escapable source[index + 1]
                    then
                        mark index (index + 1)

                        if source[index + 1] = '[' then
                            localBrackets.Add(index + 1) |> ignore

                        index <- index + 2
                    else
                        index <- index + 1
            | _ -> ()

        for item in nodes do
            walk item

        {
            hidden = hidden
            styles = styles
            links = links
            localBrackets = localBrackets
            replacements = replacements
            tableBreaks = tableBreaks
        }

    let private lineCells (line: string) baseOffset (markup: InlineMap) =
        let result = ResizeArray<TranscriptCell>()
        let mutable index = 0

        while index < line.Length do
            let absolute = baseOffset + index

            match markup.replacements.TryGetValue absolute with
            | true, cells ->
                let style = markup.styles[absolute]
                let link = markup.links[absolute]

                for cell in cells do
                    result.Add
                        { cell with
                            emphasis = cell.emphasis ||| style
                            link = link
                        }

                index <- cells[0].sourceEnd - baseOffset
            | _ when markup.hidden[absolute] -> index <- index + 1
            | _ ->
                let element = elementAt line index

                let measured = TextWidth.measure element

                let copy =
                    if element = "\t" then " "
                    elif element |> Seq.exists Char.IsControl then "�"
                    else element

                let count = if element = "\t" then 4 else 1

                for countIndex = 1 to count do
                    result.Add
                        {
                            text = if measured = 0 then " " else copy
                            copyText =
                                if element = "\t" then
                                    (if countIndex = 1 then "\t" else "")
                                else
                                    copy
                            width = if element = "\t" then 1 else max 1 measured
                            sourceStart = absolute
                            sourceEnd = absolute + element.Length
                            emphasis = markup.styles[absolute]
                            token = Plain
                            role = CellRole.Source
                            link = markup.links[absolute]
                        }

                index <- index + element.Length

        result.ToArray()

    let private splitLines (source: string) =
        let lines = ResizeArray<string * int * bool>()
        let mutable start = 0

        for i = 0 to source.Length - 1 do
            if
                source[i] = '\n'
                || (source[i] = '\r' && (i + 1 = source.Length || source[i + 1] <> '\n'))
            then
                let ending =
                    if source[i] = '\n' && i > start && source[i - 1] = '\r' then
                        i - 1
                    else
                        i

                lines.Add(source.Substring(start, ending - start), start, true)
                start <- i + 1

        lines.Add(source.Substring(start), start, false)
        lines |> Seq.toList

    let private codeHeaderCells (info: string) =
        let label = info.Trim()

        let display = "─ " + (if label = "" then "code" else label)

        clusters display 0
        |> Array.map (fun cell ->
            { cell with
                copyText = ""
                sourceStart = -1
                sourceEnd = -1
            })

    let private tableDividerCells (widths: int array) =
        let rule = "─"
        let junction = "─┼─"

        [|
            for column = 0 to widths.Length - 1 do
                let w = max 1 widths[column]

                for _ = 1 to w do
                    yield
                        {
                            text = rule
                            copyText = ""
                            width = 1
                            sourceStart = -1
                            sourceEnd = -1
                            emphasis = InlineStyle.None
                            token = Plain
                            role = CellRole.Source
                            link = ""
                        }

                if column + 1 < widths.Length then
                    for ch in junction do
                        yield
                            {
                                text = string<char> ch
                                copyText = ""
                                width = 1
                                sourceStart = -1
                                sourceEnd = -1
                                emphasis = InlineStyle.None
                                token = Plain
                                role = CellRole.Source
                                link = ""
                            }
        |]

    type private TablePart =
        {
            cells: TranscriptCell array
            width: int
            start: int
            finish: int
            followingBreak: (int * int) option
        }

    type private PhysicalTableRow =
        {
            columns: TablePart array array
            separators: int array
        }

    let private splitTableCell (value: string, position) (markup: InlineMap) =
        let parts = ResizeArray<TablePart>()

        let emit start finish followingBreak =
            let mutable first = start
            let mutable last = finish

            while first < last && Char.IsWhiteSpace value[first] do
                first <- first + 1

            while last > first && Char.IsWhiteSpace value[last - 1] do
                last <- last - 1

            let cells =
                lineCells (value.Substring(first, last - first)) (position + first) markup

            parts.Add
                {
                    cells = cells
                    width = cells |> Array.sumBy _.width
                    start = position + first
                    finish = position + last
                    followingBreak = followingBreak
                }

        let mutable start = 0
        let mutable index = 0

        while index < value.Length do
            match markup.tableBreaks.TryGetValue(position + index) with
            | true, ending ->
                emit start index (Some(position + index, ending))
                index <- ending - position
                start <- index
            | _ -> index <- index + 1

        emit start value.Length None
        parts.ToArray()

    let private tableCells (row: PhysicalTableRow) (widths: int array) subRow =
        let space =
            {
                text = " "
                copyText = ""
                width = 1
                sourceStart = -1
                sourceEnd = -1
                emphasis = InlineStyle.None
                token = Plain
                role = CellRole.Source
                link = ""
            }

        [|
            for column = 0 to row.columns.Length - 1 do
                let parts = row.columns[column]

                let width = if subRow < parts.Length then parts[subRow].width else 0

                if subRow < parts.Length then
                    yield! parts[subRow].cells

                for _ = 1 to widths[column] - width do
                    yield space

                if column < row.separators.Length then
                    let separator = if subRow = 0 then row.separators[column] else -1
                    yield space

                    yield
                        { space with
                            text = "│"
                            role = CellRole.TableSeparator
                            copyText = if subRow = 0 then "\t" else ""
                            sourceStart = separator
                            sourceEnd = if separator < 0 then -1 else separator + 1
                        }

                    yield space
        |]

    let private tableRows
        (source: string)
        (lines: (string * int * bool) array)
        lineAt
        first
        markup
        (table: Extensions.Tables.Table)
        =
        let separators (line: string) offset =
            let pipes = ResizeArray<int>()
            let mutable index = 0
            let mutable codeRun = 0

            while index < line.Length do
                if line[index] = '\\' && index + 1 < line.Length then
                    index <- index + 2
                elif line[index] = '`' then
                    let mutable run = 0

                    while index + run < line.Length && line[index + run] = '`' do
                        run <- run + 1

                    if codeRun = 0 then
                        codeRun <- run
                    elif codeRun = run then
                        codeRun <- 0

                    index <- index + run
                else
                    if line[index] = '|' && codeRun = 0 then
                        pipes.Add(offset + index)

                    index <- index + 1

            pipes |> Seq.toArray

        let mutable ordinal = -1

        let rows =
            [
                for child in table do
                    match child with
                    | :? Extensions.Tables.TableRow as row ->
                        ordinal <- ordinal + 1

                        // Markdig uses an empty span for a row whose
                        // cells contain no source text.
                        let rowIndex =
                            if row.Span.End >= row.Span.Start then lineAt row.Span.Start
                            elif ordinal = 0 then first
                            else first + ordinal + 1

                        if rowIndex >= 0 && rowIndex < lines.Length then
                            let line, offset, _ = lines[rowIndex]
                            let pipes = separators line offset
                            let leadingPipe = line.TrimStart().StartsWith('|')

                            let fallback column =
                                let pipe = if leadingPipe then column else column - 1

                                if pipe >= 0 && pipe < pipes.Length then
                                    pipes[pipe] + 1
                                else
                                    offset

                            let parts =
                                [
                                    for column, item in row |> Seq.indexed do
                                        match item with
                                        | :? Extensions.Tables.TableCell as cell ->
                                            if
                                                cell.Span.Start < 0
                                                || cell.Span.End < cell.Span.Start
                                                || cell.Span.End >= source.Length
                                            then
                                                yield "", fallback column
                                            else
                                                let raw =
                                                    source.Substring(
                                                        cell.Span.Start,
                                                        cell.Span.End - cell.Span.Start + 1
                                                    )

                                                let leading = raw.Length - raw.TrimStart().Length
                                                yield raw.Trim(), cell.Span.Start + leading
                                        | _ -> ()
                                ]

                            let parts = List.toArray parts

                            let separators =
                                Array.init (max 0 (parts.Length - 1)) (fun column ->
                                    let value, position = parts[column]
                                    let finish = position + value.Length
                                    let next = snd parts[column + 1]
                                    source.IndexOf('|', finish, max 0 (next - finish)))

                            yield
                                rowIndex,
                                {
                                    columns = parts |> Array.map (fun part -> splitTableCell part markup)
                                    separators = separators
                                }
                    | _ -> ()
            ]

        let columns =
            rows |> List.fold (fun count (_, row) -> max count row.columns.Length) 0

        let widths = Array.create columns 1

        for _, row in rows do
            for column = 0 to row.columns.Length - 1 do
                for part in row.columns[column] do
                    widths[column] <- max widths[column] part.width

        rows, widths

    let private alertMarker (line: string) offset =
        let first = line.Length - line.TrimStart().Length

        if first < line.Length && line[first] = '>' then
            let content = line.Substring(first + 1)
            let marker = content.Trim()
            let start = offset + first + 1 + content.Length - content.TrimStart().Length

            let presentation =
                match marker.ToUpperInvariant() with
                | "[!NOTE]" -> Some(AlertKind.Note, "◈ Note")
                | "[!TIP]" -> Some(AlertKind.Tip, "✦ Tip")
                | "[!IMPORTANT]" -> Some(AlertKind.Important, "◆ Important")
                | "[!WARNING]" -> Some(AlertKind.Warning, "▲ Warning")
                | "[!CAUTION]" -> Some(AlertKind.Caution, "! Caution")
                | _ -> None

            presentation |> Option.map (fun (kind, display) -> kind, display, marker, start)
        else
            None

    let private classifyLines baseOffset (source: string) =

        let parsed = parse source
        let markup = inlineMap source parsed
        let lines = splitLines source |> List.toArray
        let styles = Array.create lines.Length Prose
        let quoteDepth = Array.zeroCreate lines.Length
        let markers = Array.zeroCreate<struct (int * int)> lines.Length
        let code = Array.create lines.Length false
        let skipped = Array.create lines.Length false
        let tokens: TokenKind array option array = Array.create lines.Length None
        let copyPrefixes = Array.create lines.Length 0
        let codeHeaders = Dictionary<int, string>()
        let mathBodies = Dictionary<int, struct (int * int)>()
        let alertHeaders = Dictionary<int, TranscriptCell array>()
        let tables = Dictionary<int, PhysicalTableRow * int array>()
        let tableDividers = Dictionary<int, int array>()
        let offsets = lines |> Array.map (fun (_, offset, _) -> offset)
        let mutable unsettledMath = lines.Length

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

        let lineRange (block: Block) =
            lineAt block.Span.Start, lineAt (blockEnd block)

        let hide start finish =
            for position = max 0 start to min source.Length finish - 1 do
                markup.hidden[position] <- true

        let setCodeRange first last =
            for index = first to last do
                styles[index] <- Code
                code[index] <- true

        let setMathBody start finish =
            let index = lineAt start
            skipped[index] <- false
            styles[index] <- TranscriptStyle.Math
            mathBodies[index] <- struct (start, finish)

        let pending = System.Collections.Generic.Stack<Block>()

        let push (container: ContainerBlock) =
            for index = container.Count - 1 downto 0 do
                pending.Push container[index]

        let classify (block: Block) =
            match block with
            | :? MathBlock as math ->
                let first, last = lineRange math
                setCodeRange first last

                if math.Closed then
                    for index = first to last do
                        skipped[index] <- true

                    markBrackets source markup.localBrackets math.Span.Start (math.Span.End + 1)

                    for struct (start, finish) in math.Body do
                        setMathBody start finish
                elif last >= lines.Length - 2 then
                    unsettledMath <- min unsettledMath first
            | :? FencedCodeBlock as fence ->
                let first, last = lineRange fence
                let line, offset, _ = lines[first]
                let infoStart = fence.Span.Start - offset + fence.OpeningFencedCharCount

                let isMath =
                    fence.FencedChar = '`'
                    && line.AsSpan(infoStart).Trim().Equals("math".AsSpan(), StringComparison.OrdinalIgnoreCase)

                if isMath then
                    let last = lineAt (fencedEnd fence)

                    setCodeRange first last

                    if fence.ClosingFencedCharCount > 0 then
                        skipped[first] <- true
                        skipped[last] <- true

                        for index = 0 to fence.Lines.Count - 1 do
                            let body = fence.Lines.Lines[index]

                            if fence.Parent :? MarkdownDocument then
                                let line, start, _ = lines[lineAt body.Position]
                                setMathBody start (start + line.TrimEnd('\r').Length)
                            else
                                let start = body.Slice.Start
                                setMathBody start (max start (body.Slice.End + 1))
                    elif last >= lines.Length - 2 then
                        unsettledMath <- min unsettledMath first
                else
                    setCodeRange first last

                    // An unfinished fence keeps its opener readable.
                    if fence.ClosingFencedCharCount > 0 then
                        skipped[first] <- false
                        styles[first] <- CodeHeader
                        codeHeaders[first] <- fence.Info |> Option.ofObj |> Option.defaultValue ""
                        skipped[last] <- true

                    let language = fence.Info |> Option.ofObj |> Option.bind CodeHighlight.language
                    let mutable highlight = CodeHighlight.Normal
                    let lastBody = if fence.ClosingFencedCharCount > 0 then last - 1 else last

                    lines[first + 1 .. lastBody]
                    |> Array.map (fun (line, _, _) -> line)
                    |> codeCopyPrefixes (
                        language |> Option.exists (fun language -> language.family = CodeHighlight.Diff)
                    )
                    |> Array.iteri (fun index prefix -> copyPrefixes[first + 1 + index] <- prefix)

                    for index = first + 1 to lastBody do
                        match language with
                        | Some lexer ->
                            let line, _, _ = lines[index]
                            let kinds, next = CodeHighlight.line lexer highlight line
                            tokens[index] <- Some kinds
                            highlight <- next
                        | None -> ()
            | :? CodeBlock ->
                let first, last = lineRange block
                setCodeRange first last

                lines[first..last]
                |> Array.map (fun (line, _, _) -> line)
                |> codeCopyPrefixes false
                |> Array.iteri (fun index prefix -> copyPrefixes[first + index] <- prefix)
            | :? ThematicBreakBlock -> styles[lineAt block.Span.Start] <- Rule
            | :? HeadingBlock as heading ->
                let first, last = lineRange heading
                let headingStyle = if heading.Level <= 2 then Heading else Subheading

                for index = first to last do
                    styles[index] <- headingStyle

                match heading.Inline |> Option.ofObj with
                | Some content when content.Span.End < content.Span.Start ->
                    // Markdig gives an empty heading an invalid inline span.
                    // Hide only its marker, not earlier source text.
                    hide heading.Span.Start (heading.Span.End + 1)
                | Some content ->
                    hide heading.Span.Start content.Span.Start
                    hide (content.Span.End + 1) (heading.Span.End + 1)

                    for index = first to last do
                        let _, offset, _ = lines[index]

                        if offset > content.Span.End then
                            skipped[index] <- true
                | None -> ()
            | :? QuoteBlock as quote ->
                let first, last = lineRange quote
                let firstLine, firstOffset, _ = lines[first]

                let alert =
                    if quote.Count > 0 then
                        match quote[0] with
                        | :? ParagraphBlock as paragraph when lineAt paragraph.Span.Start = first ->
                            alertMarker firstLine firstOffset
                        | _ -> None
                    else
                        None

                let bodyStyle =
                    alert
                    |> Option.map (fun (kind, _, _, _) -> AlertBody kind)
                    |> Option.defaultValue Quote

                for index = first to last do
                    quoteDepth[index] <- quoteDepth[index] + 1
                    styles[index] <- bodyStyle

                    let line, offset, _ = lines[index]
                    let mutable position = 0

                    while position < line.Length && (line[position] = ' ' || line[position] = '>') do
                        position <- position + 1

                    if line.AsSpan(0, position).Contains('>') then
                        hide offset (offset + position)

                match alert with
                | Some(kind, display, marker, start) ->
                    styles[first] <- AlertHeader kind
                    alertHeaders[first] <- replacement display marker start (start + marker.Length) InlineStyle.None
                    markup.localBrackets.Add start |> ignore
                | None -> ()

                push quote
            | :? Extensions.Tables.Table as table ->
                let first, last = lineRange table
                let rows, widths = tableRows source lines lineAt first markup table

                for index = first to last do
                    skipped[index] <- true

                for index, parts in rows do
                    skipped[index] <- false
                    styles[index] <- if index = first then TableHeader else Table
                    tables[index] <- parts, widths

                if
                    not rows.IsEmpty
                    && widths.Length > 0
                    && first + 1 <= last
                    && first + 1 < lines.Length
                    && not (tables.ContainsKey(first + 1))
                then
                    skipped[first + 1] <- false
                    styles[first + 1] <- TableDivider
                    tableDividers[first + 1] <- widths
            | :? ListItemBlock as item ->
                let first = lineAt item.Span.Start
                let line, offset, _ = lines[first]
                let start = item.Span.Start - offset
                markers[first] <- struct (item.Span.Start, offset + CodeHighlight.listMarkerEnd line start)
                push item
            | :? LinkReferenceDefinitionGroup as definitions ->
                for child in definitions do
                    let first, last = lineRange child

                    for index = first to last do
                        skipped[index] <- true
            | :? ContainerBlock as container -> push container
            | _ -> ()

        push parsed

        while pending.Count > 0 do
            classify (pending.Pop())

        // A completed first line after a blank line proves that the parser started a new
        // top-level block. An unresolved reference can still change earlier inline markup.
        let mutable localThrough = 0

        while localThrough < source.Length
              && (source[localThrough] <> '['
                  || code[lineAt localThrough]
                  || markup.localBrackets.Contains localThrough) do
            localThrough <- localThrough + 1

        let mutable prefixLines = 0
        let mutable through = -1

        for block in parsed do
            let index = lineAt block.Span.Start

            if
                index > 0
                && index < lines.Length - 1
                && index > through
                && index <= unsettledMath
                && offsets[index] <= localThrough
            then
                let previous, _, _ = lines[index - 1]
                let next, _, _ = lines[index]

                if String.IsNullOrWhiteSpace previous && not (String.IsNullOrWhiteSpace next) then
                    prefixLines <- index

            through <- max through (lineAt (blockEnd block))

        let prefix = ResizeArray<TranscriptLine>()
        let tail = ResizeArray<TranscriptLine>()

        let render index (line: string, offset, hardBreak) =
            let style = styles[index]

            let emit (cells: TranscriptCell array) start finish hardBreak tableSubRow =
                if baseOffset > 0 then
                    for index = 0 to cells.Length - 1 do
                        let cell = cells[index]

                        if cell.sourceStart >= 0 then
                            cells[index] <-
                                { cell with
                                    sourceStart = cell.sourceStart + baseOffset
                                    sourceEnd = cell.sourceEnd + baseOffset
                                }

                let isPresentation = style = CodeHeader || style = TableDivider || style = Rule

                let line =
                    {
                        cells = cells
                        quoteDepth = quoteDepth[index]
                        breakAfter = not isPresentation && hardBreak
                        horizontal = code[index] || style = Table || style = TableHeader || style = TableDivider
                        style = style
                        lineStart = if isPresentation then -1 else baseOffset + start
                        lineEnd = if isPresentation then -1 else baseOffset + finish
                        tableSubRow = tableSubRow
                    }

                (if index < prefixLines then prefix else tail).Add line

            let emitPhysical cells =
                emit cells offset (offset + line.Length) hardBreak None

            if not skipped[index] then
                match style with
                | Rule -> emitPhysical [||]
                | AlertHeader _ -> emitPhysical alertHeaders[index]
                | CodeHeader -> emitPhysical (codeHeaderCells codeHeaders[index])
                | Math ->
                    let struct (start, finish) = mathBodies[index]

                    let cells =
                        if start < finish then
                            let raw = source.Substring(start, finish - start)
                            replacement (TranscriptMath.render (raw.Trim())) raw start finish InlineStyle.None
                        else
                            [||]

                    emit cells start finish hardBreak None
                | TableHeader
                | Table ->
                    let row, widths = tables[index]
                    let height = row.columns |> Array.fold (fun count parts -> max count parts.Length) 1

                    for subRow = 0 to height - 1 do
                        let cells = tableCells row widths subRow

                        if height = 1 then
                            emitPhysical cells
                        else
                            let parts = row.columns |> Array.choose (Array.tryItem subRow)

                            let start =
                                parts
                                |> Array.fold (fun start part -> min start part.start) (offset + line.Length)

                            let finish = parts |> Array.fold (fun finish part -> max finish part.finish) offset

                            let breaks =
                                parts
                                |> Array.choose _.followingBreak
                                |> Array.map (fun (start, finish) -> baseOffset + start, baseOffset + finish)
                                |> Array.toList

                            emit
                                cells
                                start
                                finish
                                (hardBreak && subRow = height - 1)
                                (Some
                                    {
                                        physicalEnd = baseOffset + offset + line.Length
                                        breaks = breaks
                                    })
                | TableDivider -> emitPhysical (tableDividerCells tableDividers[index])
                | Code ->
                    let prefix = copyPrefixes[index]

                    (match tokens[index] with
                     | Some kinds -> codeCells line offset kinds
                     | None -> clusters line offset)
                    |> Array.map (fun cell ->
                        if cell.sourceStart < offset + prefix then
                            { cell with copyText = "" }
                        else
                            cell)
                    |> emitPhysical
                | _ ->
                    let cells = lineCells line offset markup
                    let struct (start, finish) = markers[index]

                    if finish > start then
                        for i in 0 .. cells.Length - 1 do
                            if cells[i].sourceStart >= start && cells[i].sourceStart < finish then
                                cells[i] <-
                                    { cells[i] with
                                        role = CellRole.ListMarker
                                    }

                    emitPhysical cells

        lines |> Array.iteri render

        offsets[prefixLines], prefix.ToArray(), tail.ToArray()

    let prepareEntry previous (entry: TranscriptEntry) =
        if entry.kind = UserMessage || entry.kind = Shell then
            let tail =
                splitLines entry.text
                |> List.map (fun (line, start, hardBreak) ->
                    {
                        quoteDepth = 0
                        cells = clusters line start
                        breakAfter = hardBreak
                        horizontal = false
                        style = Prose
                        lineStart = start
                        lineEnd = start + line.Length
                        tableSubRow = None
                    })
                |> List.toArray

            {
                prefixEnd = 0
                finalized = []
                tail = tail
            }
        else
            let prefixEnd, finalized =
                match previous with
                | Some((old: TranscriptEntry), (prepared: PreparedTranscriptLines)) when
                    (entry.kind = AssistantMessage || entry.kind = Reasoning)
                    && entry.kind = old.kind
                    && entry.text.StartsWith(old.text, StringComparison.Ordinal)
                    ->
                    prepared.prefixEnd, prepared.finalized
                | _ -> 0, []

            let boundary, completed, tail =
                classifyLines prefixEnd (entry.text.Substring prefixEnd)

            {
                prefixEnd = prefixEnd + boundary
                finalized =
                    if completed.Length = 0 then
                        finalized
                    else
                        completed :: finalized
                tail = tail
            }
