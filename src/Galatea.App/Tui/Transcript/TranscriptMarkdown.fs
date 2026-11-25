namespace Galatea.Tui

open System
open System.Collections.Generic
open System.Globalization
open Galatea.Terminal
open Markdig
open Markdig.Syntax
open Markdig.Syntax.Inlines

module internal TranscriptMarkdown =
    let pipeline =
        MarkdownPipelineBuilder().UsePipeTables().UseEmphasisExtras().UseAutoLinks().UsePreciseSourceLocation().Build()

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

    // An unfinished fenced block can keep only its opener in Span. Its
    // retained physical lines are the authoritative extent of a top-level code
    // body. Container code needs its own prefix mapping; keep that parser path.
    let private blockEnd (block: Block) =
        match block with
        | :? FencedCodeBlock as fence when fence.Lines.Count > 0 && (fence.Parent :? MarkdownDocument) ->
            let last = fence.Lines.Lines[fence.Lines.Count - 1]
            max block.Span.End (max last.Position last.Slice.End)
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

        [| while elements.MoveNext() do
               let value = elementAt text elements.ElementIndex
               let measured = TextWidth.measure value
               let copy = if value |> Seq.exists Char.IsControl then "�" else value
               let start = baseOffset + elements.ElementIndex
               let finish = start + value.Length

               if value = "\t" then
                   for index = 1 to 4 do
                       yield
                           { text = " "
                             copyText = if index = 1 then "\t" else ""
                             width = 1
                             sourceStart = start
                             sourceEnd = finish
                             emphasis = InlineStyle.None
                             token = Plain
                             link = "" }
               else
                   yield
                       { text = if measured = 0 then " " else copy
                         copyText = copy
                         width = max 1 measured
                         sourceStart = start
                         sourceEnd = finish
                         emphasis = InlineStyle.None
                         token = Plain
                         link = "" } |]

    /// Cells of a code line with the token of each character.
    let private codeCells (line: string) baseOffset (tokens: TokenKind array) =
        clusters line baseOffset
        |> Array.map (fun cell ->
            let index = cell.sourceStart - baseOffset

            if index >= 0 && index < tokens.Length then
                { cell with token = tokens[index] }
            else
                cell)

    type private InlineMap =
        { hidden: bool array
          styles: InlineStyle array
          links: string array
          localBrackets: HashSet<int> }

    let private inlineMap (source: string) (parsed: MarkdownDocument) =
        let hidden = Array.create source.Length false
        let styles = Array.create source.Length InlineStyle.None
        let links = Array.create source.Length ""
        let localBrackets = HashSet<int>()

        let mark start finish =
            for index = max 0 start to min source.Length finish - 1 do
                hidden[index] <- true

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

        // Markdig's source spans include syntax delimiters. Its full-document
        // tree resolves reference links and markup spanning physical lines.
        let pending = System.Collections.Generic.Stack<Inline>()

        let pushChildren (container: ContainerInline) =
            let mutable child = container.LastChild

            while not (isNull child) do
                pending.Push(nonNull child)
                child <- (nonNull child).PreviousSibling

        let walk (item: Inline) =
            match item with
            | :? EmphasisInline as emphasis ->
                let count = emphasis.DelimiterCount
                mark emphasis.Span.Start (emphasis.Span.Start + count)
                mark (emphasis.Span.End - count + 1) (emphasis.Span.End + 1)

                let style =
                    if emphasis.DelimiterChar = '~' then InlineStyle.Strike
                    elif count >= 2 then InlineStyle.Strong
                    else InlineStyle.Emphasis

                apply (emphasis.Span.Start + count) (emphasis.Span.End - count + 1) style
                pushChildren emphasis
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

                    for index = start to finish do
                        if source[index] = '[' then
                            localBrackets.Add index |> ignore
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

                    mark link.Span.Start first.Span.Start
                    mark (last.Span.End + 1) (link.Span.End + 1)
                    apply first.Span.Start (last.Span.End + 1) InlineStyle.Link
                    linkText first.Span.Start (last.Span.End + 1) (link.Url |> Option.ofObj |> Option.defaultValue "")
                    pushChildren link
                | [] -> ()
            | :? LiteralInline as literal ->
                // Consume an escape pair together so a run of backslashes
                // retains one visible backslash for each pair.
                let mutable index = max 0 literal.Span.Start
                let finish = min source.Length (literal.Span.End + 1)

                while index < finish do
                    if index + 1 < source.Length && source[index] = '\\' && escapable source[index + 1] then
                        mark index (index + 1)

                        if source[index + 1] = '[' then
                            localBrackets.Add(index + 1) |> ignore

                        index <- index + 2
                    else
                        index <- index + 1
            | :? ContainerInline as container -> pushChildren container
            | _ -> ()

        let blocks = System.Collections.Generic.Stack<Block>()

        let pushBlocks (container: ContainerBlock) =
            for index = container.Count - 1 downto 0 do
                blocks.Push container[index]

        pushBlocks parsed

        while blocks.Count > 0 do
            match blocks.Pop() with
            | :? LeafBlock as leaf ->
                leaf.Inline |> Option.ofObj |> Option.iter pushChildren

                while pending.Count > 0 do
                    walk (pending.Pop())
            | :? ContainerBlock as container -> pushBlocks container
            | _ -> ()

        { hidden = hidden
          styles = styles
          links = links
          localBrackets = localBrackets }

    let private lineCells (line: string) baseOffset (markup: InlineMap) =
        let result = ResizeArray<TranscriptCell>()
        let mutable index = 0

        while index < line.Length do
            let absolute = baseOffset + index

            if markup.hidden[absolute] then
                index <- index + 1
            else
                let element = elementAt line index

                let measured = TextWidth.measure element

                let copy =
                    if element = "\t" then " "
                    elif element |> Seq.exists Char.IsControl then "�"
                    else element

                let count = if element = "\t" then 4 else 1

                for countIndex = 1 to count do
                    result.Add
                        { text = if measured = 0 then " " else copy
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
                          link = markup.links[absolute] }

                index <- index + element.Length

        result.ToArray()

    let private splitLines (source: string) =
        let lines = ResizeArray<string * int * bool>()
        let mutable start = 0

        for i = 0 to source.Length - 1 do
            if source[i] = '\n' then
                lines.Add(source.Substring(start, i - start), start, true)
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
                sourceEnd = -1 })

    let private tableDividerCells (widths: int array) =
        let rule = "─"
        let junction = "─┼─"

        [| for column = 0 to widths.Length - 1 do
               let w = max 1 widths[column]

               for _ = 1 to w do
                   yield
                       { text = rule
                         copyText = ""
                         width = 1
                         sourceStart = -1
                         sourceEnd = -1
                         emphasis = InlineStyle.None
                         token = Plain
                         link = "" }

               if column + 1 < widths.Length then
                   for ch in junction do
                       yield
                           { text = string<char> ch
                             copyText = ""
                             width = 1
                             sourceStart = -1
                             sourceEnd = -1
                             emphasis = InlineStyle.None
                             token = Plain
                             link = "" } |]

    let private tableCells (source: string) (parts: (string * int) list) (widths: int array) (markup: InlineMap) =
        let parts = parts |> List.toArray

        [| for column = 0 to parts.Length - 1 do
               let value, position = parts[column]
               let cells = lineCells value position markup
               yield! cells

               let width = cells |> Array.sumBy _.width
               let target = if column < widths.Length then widths[column] else width

               for _ = 1 to max 0 (target - width) do
                   yield
                       { text = " "
                         copyText = ""
                         width = 1
                         sourceStart = -1
                         sourceEnd = -1
                         emphasis = InlineStyle.None
                         token = Plain
                         link = "" }

               if column + 1 < parts.Length then
                   let nextPosition = snd parts[column + 1]

                   let separator =
                       source.IndexOf('|', position + value.Length, max 0 (nextPosition - position - value.Length))

                   yield
                       { text = " "
                         copyText = ""
                         width = 1
                         sourceStart = -1
                         sourceEnd = -1
                         emphasis = InlineStyle.None
                         token = Plain
                         link = "" }

                   yield
                       { text = "│"
                         copyText = "\t"
                         width = 1
                         sourceStart = separator
                         sourceEnd = if separator < 0 then -1 else separator + 1
                         emphasis = InlineStyle.None
                         token = Plain
                         link = "" }

                   yield
                       { text = " "
                         copyText = ""
                         width = 1
                         sourceStart = -1
                         sourceEnd = -1
                         emphasis = InlineStyle.None
                         token = Plain
                         link = "" } |]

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
            [ for child in table do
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
                              [ for column, item in row |> Seq.indexed do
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
                                                source.Substring(cell.Span.Start, cell.Span.End - cell.Span.Start + 1)

                                            let leading = raw.Length - raw.TrimStart().Length
                                            yield raw.Trim(), cell.Span.Start + leading
                                    | _ -> () ]

                          yield rowIndex, parts
                  | _ -> () ]

        let widths =
            rows
            |> List.collect (fun (_, parts) ->
                parts
                |> List.mapi (fun column (value, position) ->
                    column, lineCells value position markup |> Array.sumBy _.width))
            |> List.groupBy fst
            |> List.sortBy fst
            |> List.map (fun (_, values) -> values |> List.map snd |> List.max)
            |> List.toArray

        rows, widths

    let private classifyLines baseOffset (source: string) =

        let parsed = Markdown.Parse(source, pipeline)
        let markup = inlineMap source parsed
        let lines = splitLines source |> List.toArray
        let styles = Array.create lines.Length Prose
        let code = Array.create lines.Length false
        let skipped = Array.create lines.Length false
        let tokens: TokenKind array option array = Array.create lines.Length None
        let codeHeaders = Dictionary<int, string>()
        let tables = Dictionary<int, (string * int) list * int array>()
        let tableDividers = Dictionary<int, int array>()
        let offsets = lines |> Array.map (fun (_, offset, _) -> offset)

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

        let pending = System.Collections.Generic.Stack<Block>()

        let push (container: ContainerBlock) =
            for index = container.Count - 1 downto 0 do
                pending.Push container[index]

        let classify (block: Block) =
            match block with
            | :? FencedCodeBlock as fence ->
                let first, last = lineRange fence

                for index = first to last do
                    styles[index] <- Code
                    code[index] <- true

                // Markdig distinguishes an actual closer from a different
                // marker in the body. Keep an unfinished opener readable.
                if fence.ClosingFencedCharCount > 0 then
                    skipped[first] <- false
                    styles[first] <- CodeHeader
                    code[first] <- true
                    codeHeaders[first] <- fence.Info |> Option.ofObj |> Option.defaultValue ""
                    skipped[last] <- true

                let language = fence.Info |> Option.ofObj |> Option.bind CodeHighlight.language
                let mutable highlight = CodeHighlight.Normal

                for index = first + 1 to (if fence.ClosingFencedCharCount > 0 then last - 1 else last) do
                    match language with
                    | Some lexer ->
                        let line, _, _ = lines[index]
                        let kinds, next = CodeHighlight.line lexer highlight line
                        tokens[index] <- Some kinds
                        highlight <- next
                    | None -> ()
            | :? CodeBlock ->
                let first, last = lineRange block

                for index = first to last do
                    styles[index] <- Code
                    code[index] <- true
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

                for index = first to last do
                    styles[index] <- Quote
                    let line, offset, _ = lines[index]
                    let mutable position = 0

                    while position < line.Length && (line[position] = ' ' || line[position] = '>') do
                        position <- position + 1

                    if line.Substring(0, position).Contains('>') then
                        hide offset (offset + position)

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
                && offsets[index] <= localThrough
            then
                let previous, _, _ = lines[index - 1]
                let next, _, _ = lines[index]

                if String.IsNullOrWhiteSpace previous && not (String.IsNullOrWhiteSpace next) then
                    prefixLines <- index

            through <- max through (lineAt (blockEnd block))

        let render index (line, offset, hardBreak) =
            if skipped[index] then
                None
            else
                let cells =
                    match styles[index] with
                    | CodeHeader -> codeHeaderCells codeHeaders[index]
                    | TableHeader
                    | Table ->
                        let parts, widths = tables[index]
                        tableCells source parts widths markup
                    | TableDivider -> tableDividerCells tableDividers[index]
                    | Code ->
                        match tokens[index] with
                        | Some kinds -> codeCells line offset kinds
                        | None -> clusters line offset
                    | _ -> lineCells line offset markup

                if baseOffset > 0 then
                    for index = 0 to cells.Length - 1 do
                        let cell = cells[index]

                        if cell.sourceStart >= 0 then
                            cells[index] <-
                                { cell with
                                    sourceStart = cell.sourceStart + baseOffset
                                    sourceEnd = cell.sourceEnd + baseOffset }

                let isPresentation = styles[index] = CodeHeader || styles[index] = TableDivider

                Some
                    { cells = cells
                      breakAfter = not isPresentation && hardBreak
                      horizontal =
                        code[index]
                        || styles[index] = Table
                        || styles[index] = TableHeader
                        || styles[index] = TableDivider
                      style = styles[index]
                      lineStart = if isPresentation then -1 else baseOffset + offset
                      lineEnd =
                        if isPresentation then
                            -1
                        else
                            baseOffset + offset + line.Length }

        let prefix = ResizeArray<TranscriptLine>()
        let tail = ResizeArray<TranscriptLine>()

        for index = 0 to lines.Length - 1 do
            match render index lines[index] with
            | Some line -> (if index < prefixLines then prefix else tail).Add line
            | None -> ()

        offsets[prefixLines], prefix.ToArray(), tail.ToArray()

    let prepareEntry previous (entry: TranscriptEntry) =
        if entry.kind = UserMessage || entry.kind = Shell then
            let lines = entry.text.Split('\n')
            let mutable offset = 0

            let tail =
                lines
                |> Array.mapi (fun index line ->
                    let start = offset
                    offset <- offset + line.Length + 1

                    { cells = clusters line start
                      breakAfter = index < lines.Length - 1
                      horizontal = false
                      style = Prose
                      lineStart = start
                      lineEnd = start + line.Length })

            { prefixEnd = 0
              finalized = []
              tail = tail }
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

            { prefixEnd = prefixEnd + boundary
              finalized =
                if completed.Length = 0 then
                    finalized
                else
                    completed :: finalized
              tail = tail }
