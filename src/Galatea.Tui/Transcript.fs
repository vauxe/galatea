namespace Galatea.Tui

open System
open System.Collections.Generic
open System.Globalization
open Hex1b
open Hex1b.Markdown

type TranscriptKind =
    | Message
    | Tool
    | Reasoning
    | Notice
    | Source

/// The caller owns ordering and stable IDs. Reuse an ID when confirming a stream.
type TranscriptEntry =
    { id: string
      kind: TranscriptKind
      label: string
      text: string
      state: string
      target: string option
      complete: bool
      expanded: bool }

type TranscriptStatePolicy =
    { badge: string option
      active: bool
      needsAttention: bool }

module TranscriptPresentation =
    let statePolicy (state: string) =
        match state with
        | ""
        | "complete"
        | "returned"
        | "settled"
        | "admitted" ->
            { badge = None
              active = false
              needsAttention = false }
        | "running"
        | "streaming" ->
            { badge = Some state
              active = true
              needsAttention = false }
        // Local admission labels already describe their delivery state.
        | "sending"
        | "sharing" ->
            { badge = None
              active = true
              needsAttention = false }
        | "unconfirmed" ->
            { badge = None
              active = false
              needsAttention = true }
        | "interrupted"
        | "failed"
        | "blocked"
        | "waiting"
        | "retry"
        | "unknown"
        | "refused"
        | "indeterminate"
        | "needs_attention" ->
            { badge =
                Some(
                    if state = "needs_attention" then
                        "needs attention"
                    else
                        state
                )
              active = false
              needsAttention = true }
        | _ ->
            // An unrecognized state is still visible and warrants inspection.
            { badge = Some state
              active = false
              needsAttention = true }

    let label (label: string) (state: string) =
        match (statePolicy state).badge with
        | Some badge when String.IsNullOrEmpty label -> badge
        | Some badge -> sprintf "%s · %s" label badge
        | None -> label

    let isReadTarget =
        function
        | Some "open"
        | Some "search" -> true
        | _ -> false

    let groupReadTools (expanded: Set<string>) (reveal: string option) (entries: TranscriptEntry list) =
        let rec group entries =
            let isRead (entry: TranscriptEntry) =
                entry.kind = TranscriptKind.Tool && isReadTarget entry.target

            match entries with
            | first :: _ when isRead first ->
                let reads = entries |> List.takeWhile isRead
                let rest = entries |> List.skip reads.Length

                if reads.Length < 2 then
                    first :: group rest
                else
                    let id = "group:" + first.id

                    let expanded =
                        expanded.Contains id
                        || reads |> List.exists (fun entry -> reveal = Some entry.id)

                    let active = reads |> List.exists (fun entry -> (statePolicy entry.state).active)

                    let attention =
                        reads |> List.exists (fun entry -> (statePolicy entry.state).needsAttention)

                    let groupState =
                        if attention then "needs_attention"
                        elif active then "running"
                        else "complete"

                    let header =
                        { id = id
                          kind = TranscriptKind.Tool
                          label = label (sprintf "%d reads and searches" reads.Length) groupState
                          text = ""
                          state = groupState
                          target = None
                          complete = not active
                          expanded = expanded }

                    header :: ((if expanded then reads else []) @ group rest)
            | first :: rest -> first :: group rest
            | [] -> []

        group entries

type TextPosition = { entryId: string; offset: int }

/// Stable source-position token for returning from a temporary conversation jump.
type TranscriptBookmark =
    private
        { topAnchor: TextPosition option
          cursor: TextPosition option
          selection: (TextPosition * TextPosition) option
          follow: bool
          horizontal: int
          keyboardSelecting: bool }

type TranscriptCell =
    { text: string
      copyText: string
      width: int
      sourceStart: int
      sourceEnd: int }

type TranscriptStyle =
    | Prose
    | Heading
    | Quote
    | Code
    | Table
    | DetailHeader

type TranscriptRow =
    { entryId: string
      kind: TranscriptKind
      cells: TranscriptCell list
      text: string
      hardBreakAfter: bool
      horizontal: bool
      style: TranscriptStyle
      sourceStart: int
      sourceEnd: int }

module private TranscriptLayout =
    let clusters (text: string) baseOffset =
        let elements = StringInfo.GetTextElementEnumerator text

        [ while elements.MoveNext() do
              let value = string elements.Current
              let width = max 1 (DisplayWidth.GetGraphemeWidth value)
              let start = baseOffset + elements.ElementIndex
              let finish = start + value.Length

              if value = "\t" then
                  for _ = 1 to 4 do
                      yield
                          { text = " "
                            copyText = " "
                            width = 1
                            sourceStart = start
                            sourceEnd = finish }
              else
                  yield
                      { text = if value |> Seq.exists Char.IsControl then "�" else value
                        copyText = if value |> Seq.exists Char.IsControl then "�" else value
                        width = width
                        sourceStart = start
                        sourceEnd = finish } ]

    let private lineCells (line: string) baseOffset =
        let result = ResizeArray<TranscriptCell>()
        let hidden = Array.create line.Length false

        let mark start count =
            for j = start to min (line.Length - 1) (start + count - 1) do
                hidden[j] <- true

        // Paired delimiters are presentation syntax. Unpaired delimiters remain
        // visible, which makes an unfinished streaming tail readable.
        for marker in [ "**"; "~~"; "*"; "_"; "`" ] do
            let mutable search = 0

            while search < line.Length do
                let mutable first = line.IndexOf(marker, search, StringComparison.Ordinal)

                let invalid i =
                    hidden[i]
                    || (marker.Length = 1
                        && (marker = "*" || marker = "_")
                        && ((i > 0 && line[i - 1] = line[i])
                            || (i + 1 < line.Length && line[i + 1] = line[i])))

                while first >= 0 && invalid first do
                    first <- line.IndexOf(marker, first + marker.Length, StringComparison.Ordinal)

                if first < 0 then
                    search <- line.Length
                else
                    let mutable last =
                        line.IndexOf(marker, first + marker.Length, StringComparison.Ordinal)

                    while last >= 0 && invalid last do
                        last <- line.IndexOf(marker, last + marker.Length, StringComparison.Ordinal)

                    if last < 0 then
                        search <- line.Length
                    else
                        mark first marker.Length
                        mark last marker.Length
                        search <- last + marker.Length

        let mutable linkStart = 0

        while linkStart < line.Length do
            let openBracket = line.IndexOf('[', linkStart)

            if openBracket < 0 then
                linkStart <- line.Length
            else
                let separator = line.IndexOf("](", openBracket + 1, StringComparison.Ordinal)

                let closing =
                    if separator < 0 then
                        -1
                    else
                        line.IndexOf(')', separator + 2)

                if separator > openBracket && closing > separator then
                    mark openBracket 1
                    mark separator (closing - separator + 1)
                    linkStart <- closing + 1
                else
                    linkStart <- openBracket + 1

        let mutable i = 0

        while i < line.Length do
            if hidden[i] then
                i <- i + 1
            else
                let next = StringInfo.GetNextTextElement(line, i)
                let width = max 1 (DisplayWidth.GetGraphemeWidth next)

                let displayed =
                    if next = "\t" then " "
                    elif next |> Seq.exists (fun c -> Char.IsControl c) then "�"
                    else next

                let count = if next = "\t" then 4 else 1

                for _ = 1 to count do
                    result.Add
                        { text = displayed
                          copyText = displayed
                          width = if next = "\t" then 1 else width
                          sourceStart = baseOffset + i
                          sourceEnd = baseOffset + i + next.Length }

                i <- i + next.Length

        result |> Seq.toList

    let private splitLines (source: string) =
        let lines = ResizeArray<string * int * bool>()
        let mutable start = 0

        for i = 0 to source.Length - 1 do
            if source[i] = '\n' then
                lines.Add(source.Substring(start, i - start), start, true)
                start <- i + 1

        lines.Add(source.Substring(start), start, false)
        lines |> Seq.toList

    let private tableSegments (line: string) =
        let parts = ResizeArray<string * int>()
        let mutable start = 0

        for i = 0 to line.Length - 1 do
            if line[i] = '|' then
                parts.Add(line.Substring(start, i - start), start)
                start <- i + 1

        parts.Add(line.Substring(start), start)
        let all = parts |> Seq.toList
        let all = if line.TrimStart().StartsWith('|') then all.Tail else all

        let all =
            if line.TrimEnd().EndsWith('|') then
                all |> List.take (max 0 (all.Length - 1))
            else
                all

        all
        |> List.map (fun (value, position) ->
            let trimmed = value.Trim()
            let leading = value.Length - value.TrimStart().Length
            trimmed, position + leading)

    let private tableDelimiter (line: string) =
        let segments = tableSegments line

        segments.Length >= 2
        && segments
           |> List.forall (fun (value, _) ->
               value.Length >= 3
               && value |> Seq.forall (fun c -> c = '-' || c = ':')
               && value |> Seq.filter ((=) '-') |> Seq.length >= 3)

    let private tableCells (line: string) offset (widths: int array) =
        let parts = tableSegments line |> List.toArray

        [ for column = 0 to parts.Length - 1 do
              let value, relative = parts[column]
              yield! clusters value (offset + relative)

              let target =
                  if column < widths.Length then
                      widths[column]
                  else
                      DisplayWidth.GetStringWidth value

              let padding = max 0 (target - DisplayWidth.GetStringWidth value)

              for _ = 1 to padding do
                  yield
                      { text = " "
                        copyText = ""
                        width = 1
                        sourceStart = -1
                        sourceEnd = -1 }

              if column + 1 < parts.Length then
                  let pipe = line.IndexOf('|', relative + value.Length)
                  let source = offset + max 0 pipe

                  yield
                      { text = " "
                        copyText = ""
                        width = 1
                        sourceStart = -1
                        sourceEnd = -1 }

                  yield
                      { text = "│"
                        copyText = "\t"
                        width = 1
                        sourceStart = source
                        sourceEnd = source + 1 }

                  yield
                      { text = " "
                        copyText = ""
                        width = 1
                        sourceStart = -1
                        sourceEnd = -1 } ]

    let private classifyLines (source: string) =
        // Parse through the library first. The source walker below retains offsets
        // that the parser's presentation AST intentionally does not expose.
        let parsed = MarkdownParser.Parse source
        let hasTables = parsed.Blocks |> Seq.exists (fun block -> block :? TableBlock)
        let mutable fenced = false
        let lines = splitLines source |> List.toArray

        let fences =
            lines
            |> Array.mapi (fun index (line, _, _) -> index, line.TrimStart())
            |> Array.choose (fun (index, line) ->
                if
                    line.StartsWith("```", StringComparison.Ordinal)
                    || line.StartsWith("~~~", StringComparison.Ordinal)
                then
                    Some index
                else
                    None)

        let unclosedFence =
            if fences.Length % 2 = 1 then
                Some fences[fences.Length - 1]
            else
                None

        let tables = Dictionary<int, int array>()
        let skipped = HashSet<int>()
        let mutable inFence = false

        for i = 0 to lines.Length - 2 do
            let line, _, _ = lines[i]
            let next, _, _ = lines[i + 1]

            let fence =
                line.TrimStart().StartsWith("```", StringComparison.Ordinal)
                || line.TrimStart().StartsWith("~~~", StringComparison.Ordinal)

            if fence then
                inFence <- not inFence

            if
                hasTables
                && not inFence
                && not fence
                && line.Contains('|')
                && tableDelimiter next
                && not (tables.ContainsKey i)
            then
                let mutable last = i + 2

                while last < lines.Length && (let value, _, _ = lines[last] in value.Contains('|')) do
                    last <- last + 1

                let rows =
                    [| yield i
                       for j = i + 2 to last - 1 do
                           yield j |]

                let widths =
                    rows
                    |> Array.collect (fun index ->
                        let value, _, _ = lines[index]

                        tableSegments value
                        |> List.mapi (fun column (content, _) -> column, DisplayWidth.GetStringWidth content)
                        |> List.toArray)
                    |> Array.groupBy fst
                    |> Array.sortBy fst
                    |> Array.map (fun (_, sizes) -> sizes |> Array.map snd |> Array.max)

                for index in rows do
                    tables[index] <- widths

                skipped.Add(i + 1) |> ignore

        lines
        |> Array.mapi (fun index (line, offset, hardBreak) ->
            let trim = line.TrimStart()

            let fence =
                trim.StartsWith("```", StringComparison.Ordinal)
                || trim.StartsWith("~~~", StringComparison.Ordinal)

            let code = fenced || fence || line.StartsWith("    ", StringComparison.Ordinal)

            if fence then
                fenced <- not fenced

            if (fence && unclosedFence <> Some index) || skipped.Contains index then
                None
            else
                let table = not code && tables.ContainsKey index
                let heading = trim |> Seq.takeWhile ((=) '#') |> Seq.length

                let sourceLine =
                    if
                        not code
                        && heading > 0
                        && heading <= 6
                        && trim.Length > heading
                        && trim[heading] = ' '
                    then
                        line.Substring(line.IndexOf('#') + heading + 1)
                    elif not code && trim.StartsWith("> ", StringComparison.Ordinal) then
                        line.Substring(line.IndexOf('>') + 2)
                    else
                        line

                let visibleOffset = offset + line.Length - sourceLine.Length

                let style =
                    if table then
                        Table
                    elif code then
                        Code
                    elif heading > 0 && heading <= 6 && trim.Length > heading && trim[heading] = ' ' then
                        Heading
                    elif trim.StartsWith("> ", StringComparison.Ordinal) then
                        Quote
                    else
                        Prose

                let cells =
                    if table then tableCells line offset tables[index]
                    elif code then clusters line offset
                    else lineCells sourceLine visibleOffset

                Some(cells, hardBreak, code || table, style, offset, offset + line.Length))
        |> Array.choose id
        |> Array.toList

    let private row entry cells hardBreak horizontal style start finish =
        { entryId = entry.id
          kind = entry.kind
          cells = cells
          text = cells |> List.map _.text |> String.concat ""
          hardBreakAfter = hardBreak
          horizontal = horizontal
          style = style
          sourceStart = start
          sourceEnd = finish }

    let layoutEntry width (entry: TranscriptEntry) =
        let width = max 1 width

        let header =
            if String.IsNullOrWhiteSpace entry.label then
                []
            else
                let marker =
                    if entry.kind = Tool || entry.kind = Reasoning then
                        if entry.expanded then "▾ " else "▸ "
                    else
                        ""

                let cells =
                    clusters (marker + entry.label) 0
                    |> List.map (fun cell ->
                        { cell with
                            sourceStart = -1
                            sourceEnd = -1 })

                [ row entry cells true false DetailHeader -1 -1 ]

        if (entry.kind = Tool || entry.kind = Reasoning) && not entry.expanded then
            header
        else
            let rendered = ResizeArray<TranscriptRow>()

            let lines =
                if entry.kind = Source then
                    let source = entry.text.Split('\n')
                    let mutable offset = 0

                    source
                    |> Array.mapi (fun index line ->
                        let start = offset
                        offset <- offset + line.Length + 1
                        clusters line start, index < source.Length - 1, true, Code, start, start + line.Length)
                    |> Array.toList
                else
                    classifyLines entry.text

            for cells, hardBreak, horizontal, style, start, finish in lines do
                if horizontal then
                    rendered.Add(row entry cells hardBreak true style start finish)
                else
                    let mutable pending = ResizeArray<TranscriptCell>()
                    let mutable columns = 0

                    let flush breakAfter =
                        let chunk = pending |> Seq.toList

                        let first =
                            chunk |> List.tryHead |> Option.map _.sourceStart |> Option.defaultValue start

                        let last =
                            chunk |> List.tryLast |> Option.map _.sourceEnd |> Option.defaultValue finish

                        rendered.Add(row entry chunk breakAfter false style first last)
                        pending <- ResizeArray()
                        columns <- 0

                    for cell in cells do
                        if columns > 0 && columns + cell.width > width then
                            let breakAt = pending.FindLastIndex(fun item -> item.text = " ") + 1

                            if breakAt > 1 && breakAt < pending.Count then
                                let word = pending.GetRange(breakAt, pending.Count - breakAt)
                                pending.RemoveRange(breakAt, word.Count)
                                flush false
                                pending <- word
                                columns <- word |> Seq.sumBy _.width
                            else
                                flush false

                        pending.Add cell
                        columns <- columns + cell.width

                    flush hardBreak

            header @ (rendered |> Seq.toList)

/// Mutable per-Session reading state. Entries may be replaced by recall pages or stream updates.
type TranscriptState() =
    let mutable entries: TranscriptEntry list = []
    let cache = Dictionary<string, TranscriptEntry * int * TranscriptRow list>()
    let mutable rows: TranscriptRow array = [||]
    let mutable width = 80
    let mutable height = 20
    let mutable top = 0
    let mutable follow = true
    let mutable anchor: TextPosition option = None
    let mutable selection: (TextPosition * TextPosition) option = None
    let mutable cursor: TextPosition option = None
    let mutable keyboardSelecting = false
    let mutable horizontal = 0
    let mutable layoutDirty = true

    let findEntry id =
        entries |> List.tryFind (fun e -> e.id = id)

    let rowPosition (row: TranscriptRow) =
        match row.cells with
        | cell :: _ ->
            { entryId = row.entryId
              offset = cell.sourceStart }
        | [] ->
            { entryId = row.entryId
              offset = row.sourceStart }

    let findRow (position: TextPosition) =
        rows
        |> Array.tryFindIndex (fun row ->
            row.entryId = position.entryId
            && row.sourceEnd >= position.offset
            && (row.sourceStart <= position.offset || row.sourceStart = 0))

    let relayout () =
        if layoutDirty then
            let oldAnchor =
                if top >= 0 && top < rows.Length then
                    Some(rowPosition rows[top])
                else
                    anchor

            rows <-
                entries
                |> List.mapFold
                    (fun previous entry ->
                        let rendered =
                            match cache.TryGetValue entry.id with
                            | true, (old, cachedWidth, rendered) when old = entry && cachedWidth = width -> rendered
                            | _ ->
                                let rendered = TranscriptLayout.layoutEntry width entry
                                cache[entry.id] <- entry, width, rendered
                                rendered

                        let detail (item: TranscriptEntry) =
                            item.kind = Tool || item.kind = Reasoning

                        let spaced =
                            match previous, rendered with
                            | Some prior, first :: _ when
                                not (String.IsNullOrWhiteSpace entry.label)
                                && not (String.IsNullOrWhiteSpace prior.label)
                                && not (detail entry && detail prior)
                                ->
                                { first with
                                    cells = []
                                    text = ""
                                    style = Prose
                                    sourceStart = -1
                                    sourceEnd = -1 }
                                :: rendered
                            | _ -> rendered

                        spaced, Some entry)
                    None
                |> fst
                |> List.concat
                |> List.toArray

            if follow then
                top <- max 0 (rows.Length - height)
            else
                top <- oldAnchor |> Option.bind findRow |> Option.defaultValue top
                top <- min top (max 0 (rows.Length - height))

            layoutDirty <- false

    let ordered (a: TextPosition) (b: TextPosition) =
        let index id =
            entries |> List.findIndex (fun e -> e.id = id)

        if
            index a.entryId < index b.entryId
            || (a.entryId = b.entryId && a.offset <= b.offset)
        then
            a, b
        else
            b, a

    let keepCursorInHorizontalView () =
        match cursor |> Option.bind findRow with
        | Some index when rows[index].horizontal ->
            let row = rows[index]
            let position = cursor.Value.offset
            let mutable column = 0
            let mutable target = None

            for cell in row.cells do
                if
                    cell.sourceStart >= 0
                    && cell.sourceStart <= position
                    && position < cell.sourceEnd
                then
                    target <- Some(column, cell.width)

                column <- column + cell.width

            let extent = column
            let column, cellWidth = target |> Option.defaultValue (column, 1)
            horizontal <- min horizontal (max 0 (max extent (column + cellWidth) - width))

            if column < horizontal then
                horizontal <- column
            elif column + cellWidth > horizontal + width then
                horizontal <- max 0 (column + cellWidth - width)
        | Some _ -> horizontal <- 0
        | None -> ()

    member _.Entries = entries

    member _.Rows =
        relayout ()
        rows

    member _.VisibleRows =
        relayout ()
        rows |> Array.skip top |> Array.truncate height

    member _.Top =
        relayout ()
        top

    member _.Follow = follow

    member _.HasNewContent =
        relayout ()
        not follow && top + height < rows.Length

    member _.Selection = selection
    member _.Cursor = cursor
    member _.KeyboardSelecting = keyboardSelecting
    member _.HorizontalOffset = horizontal

    member _.FocusedEntryId =
        relayout ()

        cursor
        |> Option.map _.entryId
        |> Option.orElseWith (fun () -> if top < rows.Length then Some rows[top].entryId else None)

    member _.AtStart =
        relayout ()
        top = 0

    member _.Bookmark() =
        relayout ()

        { topAnchor =
            if top < rows.Length then
                Some(rowPosition rows[top])
            else
                anchor
          cursor = cursor
          selection = selection
          follow = follow
          horizontal = horizontal
          keyboardSelecting = keyboardSelecting }

    member _.RestoreBookmark(saved: TranscriptBookmark) =
        relayout ()

        let valid (position: TextPosition) =
            findEntry position.entryId
            |> Option.exists (fun entry -> position.offset >= 0 && position.offset <= entry.text.Length)

        follow <- saved.follow
        horizontal <- saved.horizontal
        cursor <- saved.cursor |> Option.filter valid

        selection <-
            saved.selection
            |> Option.filter (fun (first, last) -> valid first && valid last)

        keyboardSelecting <- saved.keyboardSelecting && selection.IsSome

        top <-
            if follow then
                max 0 (rows.Length - height)
            else
                saved.topAnchor
                |> Option.bind findRow
                |> Option.defaultValue top
                |> max 0
                |> min (max 0 (rows.Length - height))

        anchor <-
            if top < rows.Length then
                Some(rowPosition rows[top])
            else
                None

        keepCursorInHorizontalView ()

    member _.SetEntries(next: TranscriptEntry list) =
        if next <> entries then
            let old = entries |> List.map (fun e -> e.id, e) |> Map.ofList

            let touched (pos: TextPosition) =
                match old.TryFind pos.entryId, next |> List.tryFind (fun e -> e.id = pos.entryId) with
                | Some before, Some after when after.text.StartsWith(before.text, StringComparison.Ordinal) -> false
                | Some before, Some after -> pos.offset > 0 && pos.offset <= max before.text.Length after.text.Length
                | _ -> true

            if selection |> Option.exists (fun (a, b) -> touched a || touched b) then
                selection <- None

            entries <- next
            let ids = next |> List.map _.id |> Set.ofList

            for id in cache.Keys |> Seq.toArray do
                if not (ids.Contains id) then
                    cache.Remove id |> ignore

            layoutDirty <- true

    member _.Layout(columns, lines) =
        let columns = max 1 columns
        let lines = max 1 lines
        let resized = width <> columns || height <> lines

        if resized then
            width <- columns
            height <- lines
            layoutDirty <- true

        relayout ()

        if resized then
            keepCursorInHorizontalView ()

    member _.Scroll(delta) =
        relayout ()
        top <- max 0 (min (max 0 (rows.Length - height)) (top + delta))
        follow <- top + height >= rows.Length

        anchor <-
            if top < rows.Length then
                Some(rowPosition rows[top])
            else
                None

    member _.JumpToLatest() =
        relayout ()
        follow <- true
        top <- max 0 (rows.Length - height)

    member _.Reveal(entryId: string) =
        relayout ()

        match rows |> Array.tryFindIndex (fun row -> row.entryId = entryId) with
        | None -> false
        | Some index ->
            top <- min index (max 0 (rows.Length - height))
            follow <- top + height >= rows.Length
            anchor <- Some(rowPosition rows[top])
            cursor <- Some(rowPosition rows[index])
            keepCursorInHorizontalView ()
            true

    member _.ScrollHorizontal(delta) =
        relayout ()

        let longest =
            rows
            |> Array.skip top
            |> Array.truncate height
            |> Array.filter _.horizontal
            |> Array.fold (fun longest row -> max longest (row.cells |> List.sumBy _.width)) 0

        horizontal <- max 0 (min (max 0 (longest - width)) (horizontal + delta))

    member _.HitTest(column, line) =
        relayout ()
        let index = top + line

        if index < 0 || index >= rows.Length then
            None
        else
            let row = rows[index]
            let target = max 0 (column + if row.horizontal then horizontal else 0)
            let mutable x = 0
            let mutable result = row.sourceEnd
            let mutable found = false
            let mutable lastEnd = row.sourceStart

            for cell in row.cells do
                if not found then
                    if target < x + cell.width then
                        result <- if cell.sourceStart >= 0 then cell.sourceStart else lastEnd
                        found <- true
                    elif cell.sourceEnd >= 0 then
                        lastEnd <- cell.sourceEnd

                    x <- x + cell.width

            Some
                { entryId = row.entryId
                  offset = result }

    member this.HitTestAfter(column, line) =
        this.HitTest(column, line)
        |> Option.map (fun position ->
            match findEntry position.entryId with
            | None -> position
            | Some entry ->
                { position with
                    offset =
                        min
                            rows[top + line].sourceEnd
                            (GraphemeHelper.GetNextClusterBoundary(entry.text, position.offset)) })

    member _.BeginSelection(position) =
        selection <- Some(position, position)
        cursor <- Some position
        follow <- false

    member _.ExtendSelection(position) =
        selection <- selection |> Option.map (fun (start, _) -> start, position)
        cursor <- Some position

    member _.ClearSelection() =
        selection <- None
        keyboardSelecting <- false

    member _.SetCursor(position) = cursor <- Some position

    member _.ToggleKeyboardSelection() =
        if keyboardSelecting then
            keyboardSelecting <- false
        else
            keyboardSelecting <- true

            if cursor.IsNone && rows.Length > 0 then
                cursor <- Some(rowPosition rows[min top (rows.Length - 1)])

            cursor |> Option.iter (fun pos -> selection <- Some(pos, pos))

    member _.SelectWord(position: TextPosition) =
        match findEntry position.entryId with
        | None -> ()
        | Some entry ->
            let source = entry.text
            let mutable start = min source.Length (max 0 position.offset)
            let mutable finish = start

            while start > 0 && Char.IsLetterOrDigit source[start - 1] do
                start <- start - 1

            while finish < source.Length && Char.IsLetterOrDigit source[finish] do
                finish <- finish + 1

            start <- GraphemeHelper.SnapToClusterBoundary(source, start)
            finish <- GraphemeHelper.SnapToClusterBoundary(source, finish)
            selection <- Some({ position with offset = start }, { position with offset = finish })
            cursor <- Some { position with offset = finish }

    member this.MoveToStart() =
        relayout ()
        follow <- false
        top <- 0

        if rows.Length > 0 then
            cursor <- Some(rowPosition rows[0])
            keepCursorInHorizontalView ()

    member this.MoveToEnd() =
        this.JumpToLatest()

        if rows.Length > 0 then
            let row = rows[rows.Length - 1]

            cursor <-
                Some
                    { entryId = row.entryId
                      offset = row.sourceEnd }

            keepCursorInHorizontalView ()

    member this.MoveHorizontal(delta, extend) =
        relayout ()

        let current =
            cursor
            |> Option.orElseWith (fun () ->
                if rows.Length > 0 then
                    Some(rowPosition rows[min top (rows.Length - 1)])
                else
                    None)

        match current with
        | Some current ->
            let contentRows =
                rows
                |> Array.filter (fun row -> row.entryId = current.entryId && row.sourceStart >= 0)

            let positions =
                contentRows
                |> Array.collect (fun row ->
                    Array.append
                        (row.cells
                         |> List.filter (fun cell -> cell.sourceStart >= 0)
                         |> List.map _.sourceStart
                         |> List.toArray)
                        [| row.sourceEnd |])
                |> Array.distinct
                |> Array.sort

            let index =
                positions |> Array.tryFindIndex ((=) current.offset) |> Option.defaultValue -1

            let next = min (positions.Length - 1) (max 0 (index + delta))

            if next >= 0 then
                let position =
                    { current with
                        offset = positions[next] }

                if extend || keyboardSelecting then
                    selection <- Some((selection |> Option.map fst |> Option.defaultValue current), position)

                cursor <- Some position
                keepCursorInHorizontalView ()

                findRow position
                |> Option.iter (fun row ->
                    if row < top then
                        this.Scroll(row - top)
                    elif row >= top + height then
                        this.Scroll(row - top - height + 1))
        | None -> ()

    member this.MoveCursor(delta, extend) =
        relayout ()

        let current =
            cursor
            |> Option.defaultWith (fun () ->
                if rows.Length = 0 then
                    { entryId = ""; offset = 0 }
                else
                    rowPosition rows[min top (rows.Length - 1)])

        let row = findRow current |> Option.defaultValue 0
        let next = min (rows.Length - 1) (max 0 (row + delta))

        if next >= 0 then
            let position = rowPosition rows[next]

            if extend || keyboardSelecting then
                selection <- Some((selection |> Option.map fst |> Option.defaultValue current), position)

            cursor <- Some position
            keepCursorInHorizontalView ()

            if next < top then
                this.Scroll(next - top)
            elif next >= top + height then
                this.Scroll(next - top - height + 1)

    member _.SelectedText =
        relayout ()

        match selection with
        | None -> ""
        | Some(a, b) when a = b -> ""
        | Some(a, b) ->
            let a, b = ordered a b
            let chunks = ResizeArray<string>()

            for entry in entries do
                let inRange =
                    let ids = entries |> List.map _.id
                    let i = ids |> List.findIndex ((=) entry.id)

                    i >= (ids |> List.findIndex ((=) a.entryId))
                    && i <= (ids |> List.findIndex ((=) b.entryId))

                if inRange then
                    let start = if entry.id = a.entryId then a.offset else 0
                    let finish = if entry.id = b.entryId then b.offset else entry.text.Length

                    let text =
                        rows
                        |> Array.filter (fun row ->
                            row.entryId = entry.id
                            && row.sourceStart >= 0
                            && row.sourceEnd >= start
                            && row.sourceStart <= finish)
                        |> Array.map (fun row ->
                            let content =
                                row.cells
                                |> List.filter (fun cell -> cell.sourceStart < finish && cell.sourceEnd > start)
                                |> List.map _.copyText
                                |> String.concat ""

                            content
                            + if row.hardBreakAfter && row.sourceEnd < finish then
                                  "\n"
                              else
                                  "")
                        |> String.concat ""

                    if text <> "" then
                        chunks.Add text

            String.concat "\n\n" chunks

    member _.SelectedMarkdown =
        match selection with
        | None -> ""
        | Some(a, b) when a = b -> ""
        | Some(a, b) ->
            let a, b = ordered a b

            entries
            |> List.skipWhile (fun e -> e.id <> a.entryId)
            |> List.takeWhile (fun e -> e.id <> b.entryId)
            |> fun middle -> middle @ (findEntry b.entryId |> Option.toList)
            |> List.map (fun entry ->
                let start = if entry.id = a.entryId then a.offset else 0
                let finish = if entry.id = b.entryId then b.offset else entry.text.Length
                entry.text.Substring(max 0 start, max 0 (min entry.text.Length finish - max 0 start)))
            |> String.concat "\n\n"
