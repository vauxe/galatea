namespace Galatea.Terminal

open System
open System.Collections.Generic
open System.Collections.Immutable
open System.Runtime.CompilerServices

/// One visual row of an editor: the UTF-16 range it shows.
[<Struct>]
type EditorRow = { Start: int; Finish: int }

[<Struct>]
type internal EditorBoundary =
    { Offset: int
      Measured: int
      Cells: int }

type internal EditorGeometry =
    {
        Rows: ImmutableArray<EditorRow>
        /// Unwrapped rows have their own immutable grapheme/column index.
        Columns: ImmutableArray<ImmutableArray<EditorBoundary>> option
    }

/// Soft-wrap and hit-testing for editor text, shared by drawing and input.
module EditorLayout =
    type private CacheEntry() =
        let gate = obj ()
        let mutable latest: (int * bool * EditorGeometry) option = None

        member _.Get columns wrap create =
            lock gate (fun () ->
                match latest with
                | Some(width, wrapped, value) when width = columns && wrapped = wrap -> value
                | _ ->
                    let value = create ()
                    latest <- Some(columns, wrap, value)
                    value)

    // Each live immutable text has at most one width/wrap result. The weak key
    // drops old revisions when no editor or snapshot retains their text.
    let private cache = ConditionalWeakTable<string, CacheEntry>()

    /// Visual rows for text at a width. Wrapping splits between grapheme
    /// clusters; a full last row gets an empty row for the insertion cursor.
    let private build (text: string) (columns: int) (wrap: bool) =
        let columns = max 1 columns
        let result = List<EditorRow>()
        let lineColumns = List<ImmutableArray<EditorBoundary>>()
        let mutable lineStart = 0

        while lineStart <= text.Length do
            let found = text.IndexOf('\n', lineStart)
            let lineEnd = if found < 0 then text.Length else found

            if not wrap then
                result.Add { Start = lineStart; Finish = lineEnd }
                let boundaries = List<EditorBoundary>()
                let mutable position = lineStart
                let mutable measured = 0
                let mutable cells = 0

                boundaries.Add
                    { Offset = position
                      Measured = 0
                      Cells = 0 }

                while position < lineEnd do
                    let length =
                        min (lineEnd - position) (Globalization.StringInfo.GetNextTextElementLength(text, position))

                    let width = TextWidth.cluster text position length
                    measured <- measured + width
                    cells <- cells + max 1 width
                    position <- position + length

                    boundaries.Add
                        { Offset = position
                          Measured = measured
                          Cells = cells }

                lineColumns.Add(ImmutableArray.CreateRange boundaries)
            else
                let mutable start = lineStart
                let mutable cells = 0
                let mutable position = lineStart

                while position < lineEnd do
                    let length =
                        min (lineEnd - position) (Globalization.StringInfo.GetNextTextElementLength(text, position))

                    let size = max 1 (TextWidth.cluster text position length)

                    if cells > 0 && cells + size > columns then
                        result.Add { Start = start; Finish = position }
                        start <- position
                        cells <- 0

                    cells <- cells + size
                    position <- position + length

                if cells >= columns then
                    result.Add { Start = start; Finish = lineEnd }
                    start <- lineEnd

                result.Add { Start = start; Finish = lineEnd }

            lineStart <- lineEnd + 1

        { Rows = ImmutableArray.CreateRange result
          Columns =
            if wrap then
                None
            else
                Some(ImmutableArray.CreateRange lineColumns) }

    let internal geometry (text: string) (columns: int) (wrap: bool) =
        let columns = max 1 columns
        cache.GetValue(text, fun _ -> CacheEntry()).Get columns wrap (fun () -> build text columns wrap)

    /// Return a caller-owned array; changing it cannot change cached layout.
    let rows (text: string) (columns: int) (wrap: bool) =
        (geometry text columns wrap).Rows |> Seq.toArray

    /// The row showing an offset; an offset at a wrap point belongs to the later row.
    let rowOf (rows: IReadOnlyList<EditorRow>) offset =
        let mutable low = 0
        let mutable high = rows.Count

        while low < high do
            let middle = (low + high) / 2

            if rows[middle].Start <= offset then
                low <- middle + 1
            else
                high <- middle

        max 0 (low - 1)

    /// The display column of an offset within its row.
    let columnOf (text: string) (row: EditorRow) offset =
        TextWidth.measure (text.Substring(row.Start, max 0 (min offset row.Finish - row.Start)))

    /// The offset at a display column of a row, rounding to the nearer side of a cluster.
    let hit (text: string) (row: EditorRow) column =
        let mutable position = row.Start
        let mutable cells = 0
        let mutable result = -1

        while result < 0 && position < row.Finish do
            let length =
                min (row.Finish - position) (Globalization.StringInfo.GetNextTextElementLength(text, position))

            let size = max 1 (TextWidth.cluster text position length)

            if column < cells + size then
                result <-
                    if column - cells >= (size + 1) / 2 && size > 1 then
                        position + length
                    else
                        position
            else
                cells <- cells + size
                position <- position + length

        if result < 0 then row.Finish else result

    let private findOffset (boundaries: ImmutableArray<EditorBoundary>) offset =
        let mutable low = 0
        let mutable high = boundaries.Length - 1

        while low < high do
            let middle = (low + high + 1) / 2

            if boundaries[middle].Offset <= offset then
                low <- middle
            else
                high <- middle - 1

        low

    let internal columnAt (geometry: EditorGeometry) rowIndex offset (text: string) =
        match geometry.Columns with
        | Some lines ->
            let boundaries = lines[rowIndex]

            let finish =
                max geometry.Rows[rowIndex].Start (min geometry.Rows[rowIndex].Finish offset)

            let index = findOffset boundaries finish
            let boundary = boundaries[index]

            // An insertion can join the following text into a grapheme. Keep
            // the same prefix-column semantics until the next cursor movement
            // snaps that insertion point to a complete boundary.
            boundary.Measured
            + (if finish = boundary.Offset then
                   0
               else
                   TextWidth.measure (text.Substring(boundary.Offset, finish - boundary.Offset)))
        | None -> columnOf text geometry.Rows[rowIndex] offset

    let internal visibleStart (geometry: EditorGeometry) rowIndex left =
        match geometry.Columns with
        | None -> struct (geometry.Rows[rowIndex].Start, 0)
        | Some lines ->
            let boundaries = lines[rowIndex]
            let mutable low = 0
            let mutable high = boundaries.Length - 1

            while low < high do
                let middle = (low + high) / 2

                if boundaries[middle].Cells < left then
                    low <- middle + 1
                else
                    high <- middle

            struct (boundaries[low].Offset, boundaries[low].Cells)

    let internal hitAt (geometry: EditorGeometry) rowIndex column (text: string) =
        match geometry.Columns with
        | None -> hit text geometry.Rows[rowIndex] column
        | Some lines ->
            let boundaries = lines[rowIndex]
            let mutable low = 0
            let mutable high = boundaries.Length - 1

            while low < high do
                let middle = (low + high) / 2

                if boundaries[middle].Cells <= column then
                    low <- middle + 1
                else
                    high <- middle

            if low = 0 then
                boundaries[0].Offset
            elif low = boundaries.Length - 1 && boundaries[low].Cells <= column then
                boundaries[low].Offset
            else
                let previous = boundaries[low - 1]
                let current = boundaries[low]
                let width = current.Cells - previous.Cells

                if column - previous.Cells >= (width + 1) / 2 && width > 1 then
                    current.Offset
                else
                    previous.Offset

    let internal moveVertical columns wrap delta extend (editor: TextEditor) =
        let geometry = geometry editor.Text columns wrap
        let row = rowOf geometry.Rows editor.Cursor
        let target = row + delta

        let column =
            editor.PreferredColumn
            |> Option.defaultWith (fun () -> columnAt geometry row editor.Cursor editor.Text)

        let offset =
            if target < 0 then 0
            elif target >= geometry.Rows.Length then editor.Length
            else hitAt geometry target column editor.Text

        editor.SetVerticalCursor(offset, column, extend)

/// A laid-out element with its screen bounds.
type Arranged =
    {
        Element: Element
        Bounds: Rect
        /// The visible part of the bounds, after scrolling and clipping.
        Clip: Rect
        Children: Arranged list
    }

/// A focusable element in a frame, for focus requests and tests.
type FocusTarget =
    { Key: string
      Region: string
      Bounds: Rect
      IsEditor: bool
      SkipVerticalNavigation: bool }

/// View state the runtime keeps between frames, by element key: list
/// positions and scroll offsets. It is presentation only.
type UiViewState =
    { Lists: Map<string, struct (int * int)>
      Scrolls: Map<string, int>
      ManualScrolls: Set<string>
      Horizontal: Map<string, int>
      EditorColumns: Map<string, int>
      EditorSeen: Map<string, struct (int * int64 * int)> }

    static member Empty =
        { Lists = Map.empty
          Scrolls = Map.empty
          ManualScrolls = Set.empty
          Horizontal = Map.empty
          EditorColumns = Map.empty
          EditorSeen = Map.empty }

    member this.ListIndex(key: string, spec: ListSpec) =
        let key = spec.StateKey key

        let current =
            match this.Lists.TryGetValue key with
            | true, struct (owner, current) when owner = spec.Selected -> current
            | _ -> spec.Selected

        let index = max 0 (min (spec.Items.Length - 1) current)

        if spec.IsSelectable index then
            index
        else
            [ 0 .. spec.Items.Length - 1 ]
            |> List.tryFind spec.IsSelectable
            |> Option.defaultValue index

    member internal this.ListTop(key: string, spec: ListSpec, height: int) =
        let count = spec.Items.Length
        let current = this.ListIndex(key, spec)
        let height = max 1 height

        let mutable top =
            match this.Scrolls.TryGetValue(spec.StateKey key) with
            | true, value -> value
            | _ -> 0

        if current < top then
            top <- current

        if current >= top + height then
            top <- current - height + 1

        let earliest = max 0 (current - height + 1)
        let mutable heading = current

        // Reveal the heading when it fits, without pulling in its preceding divider.
        while heading > earliest && spec.SectionHeaders.Contains(heading - 1) do
            heading <- heading - 1

        top <- min top heading
        top <- max 0 (min (max 0 (count - height)) top)

        top

    member this.MoveList(key: string, spec: ListSpec, index: int) =
        let key = spec.StateKey key
        let index = max 0 (min (spec.Items.Length - 1) index)

        { this with
            Lists = this.Lists.Add(key, struct (spec.Selected, index)) },
        index

    member this.ListIndexAt(key: string, spec: ListSpec, localRow: int) =
        let top = this.Scrolls |> Map.tryFind (spec.StateKey key) |> Option.defaultValue 0
        top + localRow

    member this.WithScroll(key, offset) =
        { this with
            Scrolls = this.Scrolls.Add(key, offset) }

    member this.WithManualScroll(key, offset) =
        { this with
            Scrolls = this.Scrolls.Add(key, offset)
            ManualScrolls = this.ManualScrolls.Add key }

    member this.ClearManualScrolls() = { this with ManualScrolls = Set.empty }

/// Persistent interaction values supplied by the application. Layout preparation
/// and input publish replacements; drawing only reads the prepared snapshot.
type UiInteractionState =
    { View: UiViewState
      FocusedKey: string
      FocusedRegion: string
      FocusedBounds: Rect
      Hover: struct (int * int) voption }

    static member Empty =
        { View = UiViewState.Empty
          FocusedKey = ""
          FocusedRegion = ""
          FocusedBounds = Rect.Empty
          Hover = ValueNone }

module internal UiLayout =
    let buttonText label = "[" + label + "]"

    let lineWidth (line: Span list) =
        line |> List.sumBy (fun part -> TextWidth.measure part.Text)

    /// Wrap prose at spaces or grapheme boundaries, keeping Chinese punctuation
    /// with an adjacent character where the available cells allow it.
    let private wrapRows (line: Span list) (columns: int) =
        let columns = max 1 columns
        let rows = List<struct (Span list * int * int)>()
        let current = List<struct (int * int * Span * int)>()
        let mutable used = 0
        let source = line |> List.map _.Text |> String.concat ""

        let isOpening start =
            "（［｛「『【〈《〔｟“‘([{".Contains source[start]

        let isClosing start =
            "，。、；：？！）］｝」』】〉》〕｠”’)]},.;:!?".Contains source[start]

        let finish () =
            let spans = List<Span>()

            let mutable index = 0

            while index < current.Count do
                let struct (start, finish, span, _) = current[index]
                let mutable ending = finish
                let mutable segment = start
                let mutable pieces = ValueNone
                index <- index + 1

                while index < current.Count
                      && (let struct (_, _, next, _) = current[index] in
                          next.Style = span.Style && next.NoSelect = span.NoSelect) do
                    let struct (nextStart, finish, _, _) = current[index]

                    if nextStart <> ending then
                        let builder =
                            match pieces with
                            | ValueSome builder -> builder
                            | ValueNone ->
                                let builder = Text.StringBuilder()
                                pieces <- ValueSome builder
                                builder

                        builder.Append(source, segment, ending - segment) |> ignore
                        segment <- nextStart

                    ending <- finish
                    index <- index + 1

                let text =
                    match pieces with
                    | ValueSome builder -> builder.Append(source, segment, ending - segment).ToString()
                    | ValueNone -> source.Substring(start, ending - start)

                spans.Add { span with Text = text }

            let start, ending =
                if current.Count = 0 then
                    0, 0
                else
                    let struct (first, _, _, _) = current[0]
                    let struct (_, ending, _, _) = current[current.Count - 1]
                    first, ending

            rows.Add(struct (List.ofSeq spans, start, ending))
            current.Clear()
            used <- 0

        let add (struct (_, _, _, width) as cluster) =
            current.Add cluster
            used <- used + width

        let place (struct (start, _, _, width) as cluster) =
            if used + width > columns && current.Count > 0 then
                let struct (lastStart, _, _, lastWidth) = current[current.Count - 1]

                if
                    current.Count > 1
                    && lastWidth + width <= columns
                    && (isOpening lastStart || isClosing start)
                then
                    let last = current[current.Count - 1]
                    current.RemoveAt(current.Count - 1)
                    used <- used - lastWidth
                    finish ()
                    add last
                else
                    finish ()

            add cluster

        // Cluster the full source before applying span styles: a style boundary
        // may fall inside a joined or combining sequence.
        let mutable endOffset = 0

        let styleRanges =
            [| for part in line do
                   endOffset <- endOffset + part.Text.Length

                   if part.Text <> "" then
                       yield struct (endOffset, part) |]

        let styleEnds = styleRanges |> Array.map (fun struct (ending, _) -> ending)

        // Split at whole graphemes, including spaces followed by combining marks.
        let pieces =
            [ let group = List<struct (int * int * Span * int)>()
              let mutable spaces = false
              let mutable groupSpan = Ui.span "" Style.Default
              let mutable range = 0

              for struct (start, length) in TextWidth.clusters source do
                  while range < styleRanges.Length - 1 && start >= styleEnds[range] do
                      range <- range + 1

                  let struct (_, span) = styleRanges[range]
                  let isSpace = length = 1 && source[start] = ' '

                  if
                      group.Count > 0
                      && (isSpace <> spaces
                          || span.Style <> groupSpan.Style
                          || span.NoSelect <> groupSpan.NoSelect)
                  then
                      yield List.ofSeq group, spaces
                      group.Clear()

                  group.Add(struct (start, start + length, span, TextWidth.cluster source start length))
                  spaces <- isSpace
                  groupSpan <- span

              if group.Count > 0 then
                  yield List.ofSeq group, spaces ]

        for clusters, spaces in pieces do
            let width = clusters |> List.sumBy (fun struct (_, _, _, size) -> size)

            if spaces then
                if used + width <= columns then
                    clusters |> List.iter add
                elif used > 0 then
                    finish ()
            else
                let struct (first, _, _, _) = List.head clusters

                let endsOpening =
                    if current.Count > 0 then
                        let struct (last, _, _, _) = current[current.Count - 1]
                        isOpening last
                    else
                        false

                if
                    used > 0
                    && used + width > columns
                    && width <= columns
                    && not endsOpening
                    && not (isClosing first)
                then
                    finish ()

                clusters |> List.iter place

        if current.Count > 0 || rows.Count = 0 then
            finish ()

        List.ofSeq rows

    let wrapLine (line: Span list) columns =
        wrapRows line columns |> List.map (fun struct (spans, _, _) -> spans)

    let wrappedLines lines columns =
        lines
        |> List.collect (fun line ->
            let rec breaks =
                function
                | struct (spans, _, ending) :: ((struct (_, start, _) :: _) as rest) ->
                    (spans, ValueSome(max 0 (start - ending))) :: breaks rest
                | [ struct (spans, _, _) ] -> [ spans, ValueNone ]
                | [] -> []

            breaks (wrapRows line columns))

    let rec naturalWidth (element: Element) =
        match element.Width with
        | Size.Fixed cells -> cells
        | _ ->
            match element.Node with
            | Empty -> 0
            | Label(lines, _) -> lines |> List.fold (fun widest line -> max widest (lineWidth line)) 0
            | Stack(Horizontal, children) -> children |> List.sumBy naturalWidth
            | Stack(Vertical, children)
            | Flow children -> children |> List.fold (fun widest child -> max widest (naturalWidth child)) 0
            | Layers layers ->
                layers
                |> List.fold (fun widest layer -> max widest (naturalWidth layer.Content)) 0
            | Padded(left, right, _, _, child) -> left + right + naturalWidth child
            | Bordered(spec, child) -> 2 + max (naturalWidth child) (TextWidth.measure spec.Title)
            | Painted(_, child)
            | FrostedScrim(_, _, child)
            | Scroll child
            | Placed(_, _, child) -> naturalWidth child
            | Canvas _ -> 0
            | Button spec -> TextWidth.measure (buttonText spec.Label)
            | ListBox spec ->
                2
                + (spec.Items
                   |> List.fold (fun widest item -> max widest (TextWidth.measure item)) 0)
            | Edit spec -> TextWidth.measure spec.Prompt + 1

    /// Sizes along an axis: fixed and content sizes first, then shares of the
    /// rest for fill sizes. When space runs out, later elements shrink first.
    let distribute (total: int) (sizes: (Size * (unit -> int)) list) =
        let requested =
            sizes
            |> List.map (fun (size, measure) ->
                match size with
                | Size.Fixed cells -> max 0 cells
                | Size.Content -> max 0 (measure ())
                | Size.Fill _ -> 0)

        let weights =
            sizes
            |> List.map (fun (size, _) ->
                match size with
                | Size.Fill weight -> max 1 weight
                | _ -> 0)

        let remaining = max 0 (total - List.sum requested)
        let weightTotal = List.sum weights
        let mutable given = 0
        let mutable seen = 0

        let assigned =
            List.map2
                (fun request weight ->
                    if weight = 0 then
                        request
                    else
                        seen <- seen + weight
                        // Cumulative rounding gives every cell to some fill element.
                        let share = remaining * seen / weightTotal - given
                        given <- given + share
                        share)
                requested
                weights

        let mutable left = total

        assigned
        |> List.map (fun size ->
            let size = min size (max 0 left)
            left <- left - size
            size)

    let rec heightFor (element: Element) (width: int) =
        match element.Height with
        | Size.Fixed cells -> cells
        | _ ->
            match element.Node with
            | Empty -> 0
            | Label(lines, Wrap) -> lines |> List.sumBy (fun line -> (wrapLine line width).Length)
            | Label(lines, _) -> lines.Length
            | Stack(Vertical, children) ->
                children
                |> List.sumBy (fun child ->
                    match child.Height with
                    | Size.Fixed cells -> cells
                    | _ -> heightFor child width)
            | Stack(Horizontal, children) ->
                let widths =
                    distribute width (children |> List.map (fun child -> child.Width, (fun () -> naturalWidth child)))

                List.map2 heightFor children widths |> List.fold max 0
            | Flow children ->
                let mutable rows = 0
                let mutable used = 0
                let mutable rowHeight = 0

                for child in children do
                    let childWidth = min width (naturalWidth child)

                    if used > 0 && used + 1 + childWidth > width then
                        rows <- rows + rowHeight
                        used <- 0
                        rowHeight <- 0

                    used <- used + (if used > 0 then 1 else 0) + childWidth
                    rowHeight <- max rowHeight (heightFor child childWidth)

                rows + rowHeight
            | Layers layers ->
                layers
                |> List.fold (fun tallest layer -> max tallest (heightFor layer.Content width)) 0
            | Padded(left, right, top, bottom, child) -> top + bottom + heightFor child (width - left - right)
            | Bordered(_, child) -> 2 + heightFor child (width - 2)
            | Painted(_, child)
            | FrostedScrim(_, _, child)
            | Scroll child
            | Placed(_, _, child) -> heightFor child width
            | Canvas spec -> spec.Measure width
            | Button _ -> 1
            | ListBox spec -> max 1 spec.Items.Length
            | Edit spec ->
                let columns = width - TextWidth.measure spec.Prompt
                let count = (EditorLayout.geometry spec.Editor.Text columns spec.Wrap).Rows.Length
                max 1 (min spec.MaximumRows (max spec.MinimumRows count))

    let rec translate dy (arranged: Arranged) =
        { arranged with
            Bounds =
                { arranged.Bounds with
                    Y = arranged.Bounds.Y + dy }
            Clip =
                { arranged.Clip with
                    Y = arranged.Clip.Y + dy }
            Children = arranged.Children |> List.map (translate dy) }

    let rec clipTo (clip: Rect) (arranged: Arranged) =
        let visible = arranged.Clip.Intersect clip

        { arranged with
            Clip = visible
            Children = arranged.Children |> List.map (clipTo visible) }

    let rec tryFind predicate (arranged: Arranged) =
        if predicate arranged then
            Some arranged
        else
            arranged.Children |> List.tryPick (tryFind predicate)

    let isFocusable (element: Element) =
        match element.Node with
        | Button _
        | ListBox _
        | Edit _ -> element.Key <> ""
        | Canvas spec -> spec.Focusable && element.Key <> ""
        | _ -> element.Focusable && element.Key <> ""

    /// Lay out an element in bounds. `focused` keeps a focused element inside
    /// a scrolling area visible.
    let rec arrange (state: UiViewState) (focused: string) (element: Element) (bounds: Rect) (clip: Rect) =
        let node children =
            { Element = element
              Bounds = bounds
              Clip = bounds.Intersect clip
              Children = children }

        let inner = bounds.Intersect clip

        match element.Node with
        | Stack(axis, children) ->
            let total = if axis = Vertical then bounds.Height else bounds.Width

            let sizes =
                children
                |> List.map (fun child ->
                    if axis = Vertical then
                        child.Height, (fun () -> heightFor child bounds.Width)
                    else
                        child.Width, (fun () -> naturalWidth child))
                |> distribute total

            let mutable offset = 0

            List.map2
                (fun child size ->
                    let area =
                        if axis = Vertical then
                            { bounds with
                                Y = bounds.Y + offset
                                Height = size }
                        else
                            { bounds with
                                X = bounds.X + offset
                                Width = size }

                    offset <- offset + size
                    arrange state focused child area inner)
                children
                sizes
            |> node
        | Flow children ->
            let mutable x, y, rowHeight = 0, 0, 0

            [ for child in children do
                  let childWidth = min bounds.Width (naturalWidth child)

                  if x > 0 && x + 1 + childWidth > bounds.Width then
                      y <- y + rowHeight
                      x <- 0
                      rowHeight <- 0

                  if x > 0 then
                      x <- x + 1

                  let childHeight = heightFor child childWidth

                  yield
                      arrange
                          state
                          focused
                          child
                          { X = bounds.X + x
                            Y = bounds.Y + y
                            Width = childWidth
                            Height = childHeight }
                          inner

                  x <- x + childWidth
                  rowHeight <- max rowHeight childHeight ]
            |> node
        | Layers layers ->
            layers
            |> List.map (fun layer -> arrange state focused layer.Content bounds clip)
            |> node
        | Padded(left, right, top, bottom, child) ->
            [ arrange
                  state
                  focused
                  child
                  { X = bounds.X + left
                    Y = bounds.Y + top
                    Width = max 0 (bounds.Width - left - right)
                    Height = max 0 (bounds.Height - top - bottom) }
                  inner ]
            |> node
        | Bordered(_, child) ->
            [ arrange
                  state
                  focused
                  child
                  { X = bounds.X + 1
                    Y = bounds.Y + 1
                    Width = max 0 (bounds.Width - 2)
                    Height = max 0 (bounds.Height - 2) }
                  inner ]
            |> node
        | Painted(_, child)
        | FrostedScrim(_, _, child) -> [ arrange state focused child bounds clip ] |> node
        | Placed(column, row, child) ->
            let width =
                match child.Width with
                | Size.Fixed cells -> cells
                | Size.Fill _ -> bounds.Width - column
                | Size.Content -> naturalWidth child
                |> min (bounds.Width - column)

            let height =
                match child.Height with
                | Size.Fixed cells -> cells
                | _ -> heightFor child width

            [ arrange
                  state
                  focused
                  child
                  { X = bounds.X + column
                    Y = bounds.Y + row
                    Width = max 0 width
                    Height = max 0 height }
                  clip ]
            |> node
        | Scroll child ->
            let contentHeight = max bounds.Height (heightFor child bounds.Width)
            let contentBounds = { bounds with Height = contentHeight }

            let content = arrange state focused child contentBounds contentBounds

            let maximum = max 0 (contentHeight - bounds.Height)

            let mutable offset =
                match state.Scrolls.TryGetValue element.Key with
                | true, value -> value
                | _ -> 0

            // Focus navigation reveals its target. A wheel offset remains in
            // place until focus changes, even when the focused control leaves
            // the viewport.
            if not (state.ManualScrolls.Contains element.Key) then
                match
                    content
                    |> tryFind (fun arranged -> arranged.Element.Key = focused && focused <> "")
                with
                | Some target ->
                    let top = target.Bounds.Y - bounds.Y
                    let bottom = top + target.Bounds.Height

                    if top < offset then
                        offset <- top
                    elif bottom > offset + bounds.Height then
                        offset <- bottom - bounds.Height
                | None -> ()

            offset <- max 0 (min maximum offset)

            [ translate -offset content |> clipTo inner ] |> node
        | _ -> node []

    /// Every focusable element in tree order.
    let focusables (arranged: Arranged) (region: string) =
        let rec collect insideScroll (arranged: Arranged) region =
            let region =
                if arranged.Element.Region <> "" then
                    arranged.Element.Region
                else
                    region

            let scrollContent =
                insideScroll
                || match arranged.Element.Node with
                   | Scroll _ -> true
                   | _ -> false

            [ if
                  isFocusable arranged.Element
                  && (insideScroll || arranged.Clip.Width > 0 && arranged.Clip.Height > 0)
              then
                  yield
                      { Key = arranged.Element.Key
                        Region = region
                        Bounds = arranged.Bounds
                        IsEditor =
                          match arranged.Element.Node with
                          | Edit _ -> true
                          | _ -> false
                        SkipVerticalNavigation = arranged.Element.SkipVerticalNavigation }
              for child in arranged.Children do
                  yield! collect scrollContent child region ]

        collect false arranged region

    /// The chain of elements from the root to the element with a key.
    let rec path (key: string) (arranged: Arranged) =
        if arranged.Element.Key = key && key <> "" then
            Some [ arranged ]
        else
            arranged.Children
            |> List.tryPick (path key)
            |> Option.map (fun rest -> arranged :: rest)

    /// Containers without drawing of their own let the pointer through to
    /// lower layers.
    let private transparent (element: Element) =
        match element.Node with
        | Empty
        | Stack _
        | Flow _
        | Layers _
        | Padded _
        | Scroll _
        | Placed _ -> true
        | _ -> false

    /// The chain from the root to the deepest element at a point.
    let rec pathAt column row (arranged: Arranged) =
        if arranged.Element.PointerTransparent || not (arranged.Clip.Contains(column, row)) then
            None
        else
            match arranged.Element.Node with
            | Layers layers ->
                // The last layer is on top. A modal layer takes every point; a
                // plain layer takes only points on something it draws.
                let pairs = List.zip layers arranged.Children |> List.rev
                let bottom = List.length pairs - 1

                pairs
                |> List.indexed
                |> List.tryPick (fun (index, (layer, child)) ->
                    match pathAt column row child with
                    | Some found when layer.Modal || index = bottom -> Some found
                    | Some found when found |> List.exists (fun node -> not (transparent node.Element)) -> Some found
                    | None when layer.Modal -> Some [ child ]
                    | _ -> None)
                |> Option.map (fun rest -> arranged :: rest)
                |> Option.orElse (Some [ arranged ])
            | _ ->
                arranged.Children
                |> List.rev
                |> List.tryPick (pathAt column row)
                |> Option.map (fun rest -> arranged :: rest)
                |> Option.orElse (Some [ arranged ])

    let rec hitsHoverTarget column row (arranged: Arranged) =
        arranged.Clip.Contains(column, row)
        && (match arranged.Element.Node with
            | Button _
            | ListBox _ -> true
            | _ -> List.exists (hitsHoverTarget column row) arranged.Children)

/// Calculate interaction layout state explicitly before drawing. The input
/// snapshot and arranged tree remain unchanged and can be rendered repeatedly.
module internal UiPrepare =
    let rec update (state: UiViewState) (arranged: Arranged) =
        let element = arranged.Element

        let state =
            match element.Node with
            | ListBox spec ->
                let key = spec.StateKey element.Key
                let current = state.ListIndex(element.Key, spec)
                let height = max 1 arranged.Bounds.Height

                let top = state.ListTop(element.Key, spec, height)

                { state with
                    Lists = state.Lists.Add(key, struct (spec.Selected, current))
                    Scrolls = state.Scrolls.Add(key, top) }

            | Edit spec ->
                let editor = spec.Editor
                let text = editor.Text
                let promptWidth = TextWidth.measure spec.Prompt
                let columns = max 1 (arranged.Bounds.Width - promptWidth)
                let geometry = EditorLayout.geometry text columns spec.Wrap
                let rows = geometry.Rows
                let height = max 1 arranged.Bounds.Height
                let cursorRow = EditorLayout.rowOf rows editor.Cursor

                let mutable top =
                    match state.Scrolls.TryGetValue element.Key with
                    | true, value -> value
                    | _ -> 0

                // Reveal the cursor only when it or the text moved, so wheel scrolling stays put.
                let seen = struct (editor.Cursor, editor.Version, columns)

                let changed =
                    match state.EditorSeen.TryGetValue element.Key with
                    | true, previous -> previous <> seen
                    | _ -> true

                if changed then
                    if cursorRow < top then
                        top <- cursorRow

                    if cursorRow >= top + height then
                        top <- cursorRow - height + 1

                top <- max 0 (min (max 0 (rows.Length - height)) top)

                // Horizontal scrolling keeps the cursor visible on unwrapped rows.
                let cursorColumn = EditorLayout.columnAt geometry cursorRow editor.Cursor text

                let mutable left =
                    match state.Horizontal.TryGetValue element.Key with
                    | true, value when not spec.Wrap -> value
                    | _ -> 0

                if not spec.Wrap then
                    if cursorColumn < left then
                        left <- cursorColumn

                    if cursorColumn >= left + columns then
                        left <- cursorColumn - columns + 1


                { state with
                    EditorColumns = state.EditorColumns.Add(element.Key, columns)
                    EditorSeen = state.EditorSeen.Add(element.Key, seen)
                    Scrolls = state.Scrolls.Add(element.Key, top)
                    Horizontal = state.Horizontal.Add(element.Key, left) }
            | Scroll _ when element.Key <> "" ->
                match arranged.Children with
                | child :: _ -> state.WithScroll(element.Key, arranged.Bounds.Y - child.Bounds.Y)
                | [] -> state
            | _ -> state

        List.fold update state arranged.Children

/// Drawing of arranged elements.
module internal UiDraw =
    let private resolve (inherited: Style) (style: Style) =
        { style with
            Foreground =
                if style.Foreground = Default then
                    inherited.Foreground
                else
                    style.Foreground
            Background =
                if style.Background = Default then
                    inherited.Background
                else
                    style.Background }

    let private borderGlyphs = "╭", "╮", "╰", "╯", "─", "│"

    let private fittingPrefix (text: string) limit =
        let mutable finish = 0
        let mutable used = 0
        let mutable fitting = true

        while fitting && finish < text.Length do
            let length = Globalization.StringInfo.GetNextTextElementLength(text, finish)
            let size = TextWidth.cluster text finish length

            if used + size <= limit then
                finish <- finish + length
                used <- used + size
            else
                fitting <- false

        struct (finish, used)

    let private ellipsize (line: Span list) width =
        if UiLayout.lineWidth line <= width then
            line
        else
            let marker = if width > 0 then "…" else ""
            let mutable remaining = max 0 (width - TextWidth.measure marker)

            let kept =
                [ for part in line do
                      if remaining > 0 then
                          let struct (finish, used) = fittingPrefix part.Text remaining

                          if finish = part.Text.Length then
                              remaining <- remaining - used

                              if finish > 0 then
                                  yield part
                          else
                              remaining <- 0

                              if finish > 0 then
                                  yield
                                      { part with
                                          Text = part.Text.Substring(0, finish) } ]

            let style =
                match List.tryLast line with
                | Some part -> part.Style
                | None -> Style.Default

            if marker <> "" then
                kept @ [ Ui.span marker style ]
            else
                kept

    /// Draw the tree. Returns the terminal cursor position for a focused editor.
    let rec draw
        (theme: Theme)
        (state: UiViewState)
        (focused: string)
        (focusWithin: HashSet<Arranged>)
        (hover: struct (int * int) voption)
        (inherited: Style)
        (buffer: CellBuffer)
        (arranged: Arranged)
        : struct (int * int) voption =
        let element = arranged.Element
        let painter = Painter(buffer, arranged.Bounds, arranged.Clip)

        let hovered =
            hover |> ValueOption.exists (fun struct (x, y) -> arranged.Clip.Contains(x, y))

        let isFocused = element.Key <> "" && element.Key = focused

        let children inheritedStyle =
            arranged.Children
            |> List.fold
                (fun cursor child ->
                    match draw theme state focused focusWithin hover inheritedStyle buffer child with
                    | ValueSome position -> ValueSome position
                    | ValueNone -> cursor)
                ValueNone

        match element.Node with
        | Empty -> ValueNone
        | Label(lines, mode) ->
            let writeRow y (softWrap: int voption) (line: Span list) =
                let mutable x = 0

                for part in line do
                    x <- painter.Write(x, y, part.Text, resolve inherited part.Style, noSelect = part.NoSelect)

                match softWrap with
                | ValueSome spaces when x > 0 -> painter.MarkSoftWrap(x - 1, y, spaces)
                | _ when
                    buffer.HasBackdrop
                    && not element.NoSelect
                    && (line |> List.forall (fun span -> String.IsNullOrWhiteSpace span.Text))
                    ->
                    painter.MarkBlankLine y
                | _ -> ()

            match mode with
            | Wrap ->
                UiLayout.wrappedLines lines painter.Width
                |> List.iteri (fun y (line, softWrap) -> writeRow y softWrap line)
            | Ellipsis ->
                lines
                |> List.iteri (fun y line -> ellipsize line painter.Width |> writeRow y ValueNone)
            | Clip -> lines |> List.iteri (fun y line -> writeRow y ValueNone line)

            if element.NoSelect then
                painter.MarkNoSelect()

            ValueNone
        | Painted(style, _) ->
            let style = resolve inherited style
            painter.FillAll style
            children style
        | FrostedScrim(tint, amount, _) ->
            let area = arranged.Clip
            buffer.DimRect(area.X, area.Y, area.Width, area.Height, tint, amount)
            children inherited
        | Bordered(spec, _) ->
            let style =
                match spec.FocusedStyle with
                | Some focusedStyle when focusWithin.Contains arranged -> focusedStyle
                | _ -> spec.Style
                |> resolve inherited

            let topLeft, topRight, bottomLeft, bottomRight, horizontal, vertical = borderGlyphs

            let width, height = painter.Width, painter.Height

            if width >= 2 && height >= 2 then
                let line = String.replicate (width - 2) horizontal
                painter.Write(0, 0, topLeft + line + topRight, style, noSelect = true) |> ignore

                painter.Write(0, height - 1, bottomLeft + line + bottomRight, style, noSelect = true)
                |> ignore

                for y = 1 to height - 2 do
                    painter.Write(0, y, vertical, style, noSelect = true) |> ignore
                    painter.Write(width - 1, y, vertical, style, noSelect = true) |> ignore

                if spec.Title <> "" && width > 4 then
                    let title = ellipsize [ Ui.span (" " + spec.Title + " ") style ] (width - 4)

                    let mutable x = 2

                    for part in title do
                        x <- painter.Write(x, 0, part.Text, style)

            children inherited
        | Button spec ->
            if isFocused then
                let style = resolve inherited theme.Selected

                let label =
                    if theme.Surface <> Default then
                        " " + spec.Label + " "
                    else
                        UiLayout.buttonText spec.Label

                painter.Write(0, 0, label, style) |> ignore
            elif hovered then
                let style = resolve inherited theme.Hover
                painter.Write(0, 0, UiLayout.buttonText spec.Label, style) |> ignore
            elif theme.Accent.Foreground <> Default then
                let labelStyle = defaultArg spec.Style theme.Text |> resolve inherited
                let bracketStyle = resolve inherited theme.Muted

                let col1 = painter.Write(0, 0, "[", bracketStyle)
                let col2 = painter.Write(col1, 0, spec.Label, labelStyle)
                painter.Write(col2, 0, "]", bracketStyle) |> ignore
            else
                let style = defaultArg spec.Style theme.Text |> resolve inherited
                painter.Write(0, 0, UiLayout.buttonText spec.Label, style) |> ignore

            ValueNone
        | ListBox spec ->
            let count = spec.Items.Length
            let current = state.ListIndex(element.Key, spec)
            let height = max 1 painter.Height

            let top =
                state.Scrolls
                |> Map.tryFind (spec.StateKey element.Key)
                |> Option.defaultValue 0

            for y = 0 to height - 1 do
                let index = top + y

                if index < count && spec.Dividers.Contains index then
                    painter.Write(
                        0,
                        y,
                        String.replicate painter.Width "─",
                        resolve inherited theme.Border,
                        noSelect = true
                    )
                    |> ignore
                elif index < count then
                    let header = spec.SectionHeaders.Contains index
                    let selected = not header && index = current

                    let rowHovered =
                        not header
                        && (hover
                            |> ValueOption.exists (fun struct (x, row) ->
                                arranged.Clip.Contains(x, row) && row = arranged.Bounds.Y + y))

                    let style =
                        if header then
                            { theme.Muted with
                                Attributes = theme.Muted.Attributes ||| TextAttributes.Bold }
                        elif selected && isFocused then
                            theme.ListSelected
                        elif rowHovered then
                            theme.Hover
                        elif selected then
                            Style.withAttributes TextAttributes.Bold theme.Text
                        else
                            theme.Text
                        |> resolve inherited

                    if (selected && isFocused || rowHovered) && style.Background <> Default then
                        painter.Fill(0, y, painter.Width, 1, style)

                    let showActiveBeam = isFocused || spec.ActiveWhenUnfocused

                    let marker =
                        if not selected then "  "
                        elif showActiveBeam then "❯ "
                        else "• "

                    painter.Write(
                        0,
                        y,
                        marker,
                        { style with
                            Foreground = theme.Accent.Foreground
                            Attributes = style.Attributes &&& ~~~TextAttributes.Reverse }
                    )
                    |> ignore

                    let itemText = spec.Items[index]

                    let valueSplit = spec.ValueColumns |> List.tryItem index |> Option.flatten

                    match valueSplit with
                    | Some(valStart, tone) when
                        valStart > 0 && valStart < itemText.Length && theme.Accent.Foreground <> Default
                        ->
                        let leftPart = itemText.Substring(0, valStart)
                        let valPart = itemText.Substring valStart

                        let valStyle =
                            if selected && isFocused then
                                if style.Background <> Default || style.Attributes.HasFlag TextAttributes.Reverse then
                                    style
                                elif tone = ListValueTone.Attention then
                                    { (resolve inherited theme.Attention) with
                                        Attributes = TextAttributes.Bold }
                                elif theme.SecondaryAccent.Foreground <> Default then
                                    { (resolve inherited theme.SecondaryAccent) with
                                        Attributes = TextAttributes.Bold }
                                else
                                    style
                            elif rowHovered then
                                style
                            else
                                match tone with
                                | ListValueTone.Attention -> resolve inherited theme.Attention
                                | ListValueTone.Muted -> resolve inherited theme.Muted
                                | ListValueTone.SecondaryAccent when theme.SecondaryAccent.Foreground <> Default ->
                                    resolve inherited theme.SecondaryAccent
                                | _ -> resolve inherited theme.Accent

                        let x1 = painter.Write(2, y, leftPart, style)
                        painter.Write(x1, y, valPart, valStyle) |> ignore
                    | _ -> painter.Write(2, y, itemText, style) |> ignore

            ValueNone
        | Edit spec ->
            let editor = spec.Editor
            let text = editor.Text
            let promptWidth = TextWidth.measure spec.Prompt
            let columns = max 1 (painter.Width - promptWidth)
            let geometry = EditorLayout.geometry text columns spec.Wrap
            let rows = geometry.Rows
            let height = max 1 painter.Height
            let cursorRow = EditorLayout.rowOf rows editor.Cursor
            let cursorColumn = EditorLayout.columnAt geometry cursorRow editor.Cursor text
            let top = state.Scrolls |> Map.tryFind element.Key |> Option.defaultValue 0
            let left = state.Horizontal |> Map.tryFind element.Key |> Option.defaultValue 0

            let textStyle = resolve inherited theme.Text

            painter.FillAll
                { textStyle with
                    Attributes = TextAttributes.None }

            painter.Write(0, 0, spec.Prompt, resolve inherited spec.PromptStyle) |> ignore
            let struct (selectionStart, selectionEnd) = editor.Selection
            let selectedStyle = resolve inherited theme.Selected

            for y = 0 to height - 1 do
                let index = top + y

                if index < rows.Length then
                    let row = rows[index]
                    let struct (positionStart, cells) = EditorLayout.visibleStart geometry index left
                    let mutable x = promptWidth + cells - left
                    let mutable position = positionStart

                    while position < row.Finish && x < painter.Width do
                        let length =
                            min
                                (row.Finish - position)
                                (Globalization.StringInfo.GetNextTextElementLength(text, position))

                        let style =
                            if position >= selectionStart && position < selectionEnd then
                                selectedStyle
                            else
                                textStyle

                        let cluster = text.Substring(position, length)

                        if x >= promptWidth then
                            x <- painter.Write(x, y, cluster, style)
                        else
                            x <- x + max 1 (TextWidth.measure cluster)

                        position <- position + length

            if text = "" && spec.Placeholder <> "" && columns > 1 then
                let struct (finish, _) = fittingPrefix spec.Placeholder columns
                let hint = spec.Placeholder.Substring(0, finish)

                painter.Write(promptWidth, 0, hint, resolve inherited theme.Placeholder)
                |> ignore

            if isFocused && cursorRow >= top && cursorRow < top + height then
                let x = arranged.Bounds.X + promptWidth + cursorColumn - left
                let y = arranged.Bounds.Y + cursorRow - top

                if
                    arranged.Clip.Contains(x, y)
                    || (x = arranged.Clip.Right && arranged.Clip.Contains(x - 1, y))
                then
                    ValueSome(struct (min x (buffer.Width - 1), y))
                else
                    ValueNone
            else
                ValueNone
        | Canvas spec ->
            spec.Draw painter

            if element.NoSelect then
                painter.MarkNoSelect()

            ValueNone
        | Layers layers ->
            List.zip layers arranged.Children
            |> List.fold
                (fun cursor (layer, child) ->
                    if layer.Modal && not buffer.HasBackdrop then
                        buffer.Dim(theme.Scrim, 0.52)

                    let position = draw theme state focused focusWithin hover inherited buffer child

                    match layer.Kind with
                    | LayerKind.Backdrop -> buffer.CaptureBackdrop()
                    | _ -> ()

                    match position with
                    | ValueSome _ -> position
                    | ValueNone -> cursor)
                ValueNone
        | Stack _
        | Flow _
        | Padded _
        | Scroll _
        | Placed _ -> children inherited

module UiMeasure =
    /// The rows an element needs at a width, as a stack would give it.
    let height (element: Element) (width: int) = UiLayout.heightFor element width

    /// The columns an element needs without wrapping.
    let width (element: Element) = UiLayout.naturalWidth element
