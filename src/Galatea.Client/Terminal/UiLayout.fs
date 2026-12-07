namespace Galatea.Terminal

open System
open System.Buffers
open System.Collections.Generic

/// A laid-out element with its screen bounds.
[<NoEquality; NoComparison>]
type Arranged =
    {
        Element: Element
        Bounds: Rect
        /// The visible part of the bounds, after scrolling and clipping.
        Clip: Rect
        /// Styled label rows and the source spaces skipped at each soft break.
        WrappedRows: (Span list * int voption) list
        Children: Arranged list
    }

/// A focusable element in a frame, for focus requests and tests.
type FocusTarget =
    {
        Key: string
        Region: string
        Bounds: Rect
        IsEditor: bool
        SkipVerticalNavigation: bool
    }

/// View state the runtime keeps between frames, by element key: list
/// positions and scroll offsets. It is presentation only.
type UiViewState =
    {
        Lists: Map<string, struct (int * int)>
        Scrolls: Map<string, int>
        ManualScrolls: Set<string>
        Horizontal: Map<string, int>
        EditorColumns: Map<string, int>
        EditorSeen: Map<string, struct (int * int64 * int)>
    }

    static member Empty =
        {
            Lists = Map.empty
            Scrolls = Map.empty
            ManualScrolls = Set.empty
            Horizontal = Map.empty
            EditorColumns = Map.empty
            EditorSeen = Map.empty
        }

    member this.Prune(keep: string -> bool) =
        let filter values =
            Map.filter (fun key _ -> keep key) values

        {
            Lists = filter this.Lists
            Scrolls = filter this.Scrolls
            ManualScrolls = Set.filter keep this.ManualScrolls
            Horizontal = filter this.Horizontal
            EditorColumns = filter this.EditorColumns
            EditorSeen = filter this.EditorSeen
        }

    member this.ListIndex(key: string, spec: ListSpec) =
        let key = spec.StateKey key

        let current =
            match this.Lists.TryGetValue key with
            | true, struct (owner, current) when owner = spec.Selected -> current
            | _ -> spec.Selected

        let index = max 0 (min (spec.Items.Length - 1) current)

        if current = -1 then
            -1
        elif spec.IsSelectable index then
            index
        else
            let mutable first = 0

            while first < spec.Items.Length && not (spec.IsSelectable first) do
                first <- first + 1

            if first < spec.Items.Length then first else index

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
            Lists = this.Lists.Add(key, struct (spec.Selected, index))
        },
        index

    member this.ListIndexAt(key: string, spec: ListSpec, localRow: int) =
        let top = this.Scrolls |> Map.tryFind (spec.StateKey key) |> Option.defaultValue 0
        top + localRow

    member this.WithScroll(key, offset) =
        { this with
            Scrolls = this.Scrolls.Add(key, offset)
        }

    member this.WithManualScroll(key, offset) =
        { this with
            Scrolls = this.Scrolls.Add(key, offset)
            ManualScrolls = this.ManualScrolls.Add key
        }

    member this.ClearManualScrolls() = { this with ManualScrolls = Set.empty }

/// Persistent interaction values supplied by the application. Layout preparation
/// and input publish replacements; drawing only reads the prepared snapshot.
type UiInteractionState =
    {
        View: UiViewState
        FocusedKey: string
        FocusedRegion: string
        FocusedBounds: Rect
        Hover: struct (int * int) voption
    }

    static member Empty =
        {
            View = UiViewState.Empty
            FocusedKey = ""
            FocusedRegion = ""
            FocusedBounds = Rect.Empty
            Hover = ValueNone
        }

module internal UiLayout =
    let private openingPunctuation = SearchValues.Create("（［｛「『【〈《〔｟“‘([{".AsSpan())

    let private closingPunctuation =
        SearchValues.Create("，。、；：？！）］｝」』】〉》〕｠”’)]},.;:!?".AsSpan())

    let buttonText label = "[" + label + "]"

    let lineWidth (line: Span list) =
        line |> List.map _.Text |> String.concat "" |> TextWidth.measure

    // A style boundary may split a grapheme; the leading span owns the whole cluster.
    let private styledClusters (line: Span list) =
        let source = line |> List.map _.Text |> String.concat ""
        let mutable endOffset = 0

        let ranges =
            [|
                for part in line do
                    endOffset <- endOffset + part.Text.Length

                    if part.Text <> "" then
                        yield struct (endOffset, part)
            |]

        let clusters =
            [|
                let mutable range = 0

                for struct (start, length) in TextWidth.clusters source do
                    while range < ranges.Length - 1
                          && (let struct (ending, _) = ranges[range] in start >= ending) do
                        range <- range + 1

                    let struct (_, span) = ranges[range]
                    yield struct (start, start + length, span, TextWidth.cluster source start length)
            |]

        source, clusters

    let graphemeSpans line =
        let source, clusters = styledClusters line

        [
            for struct (start, finish, span, _) in clusters ->
                { span with
                    Text = source.Substring(start, finish - start)
                }
        ]

    /// Wrap prose at spaces or grapheme boundaries, keeping Chinese punctuation
    /// with an adjacent character where the available cells allow it.
    let private wrapRows (line: Span list) (columns: int) =
        let columns = max 1 columns
        let rows = List<struct (Span list * int * int)>()
        let current = List<struct (int * int * Span * int)>()
        let mutable used = 0
        let source, clusters = styledClusters line

        let isOpening start =
            openingPunctuation.Contains source[start]

        let isClosing start =
            closingPunctuation.Contains source[start]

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

        let pieces =
            [
                let group = List<struct (int * int * Span * int)>()
                let mutable spaces = false
                let mutable groupSpan = Ui.span "" Style.Default

                for struct (start, finish, span, width) in clusters do
                    let isSpace = finish - start = 1 && source[start] = ' '

                    if
                        group.Count > 0
                        && (isSpace <> spaces
                            || span.Style <> groupSpan.Style
                            || span.NoSelect <> groupSpan.NoSelect)
                    then
                        yield List.ofSeq group, spaces
                        group.Clear()

                    group.Add(struct (start, finish, span, width))
                    spaces <- isSpace
                    groupSpan <- span

                if group.Count > 0 then
                    yield List.ofSeq group, spaces
            ]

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

        rows

    let wrappedLines lines columns =
        [
            for line in lines do
                let rows = wrapRows line columns

                for index = 0 to rows.Count - 1 do
                    let struct (spans, _, ending) = rows[index]

                    if index + 1 < rows.Count then
                        let struct (_, start, _) = rows[index + 1]
                        yield spans, ValueSome(max 0 (start - ending))
                    else
                        yield spans, ValueNone
        ]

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
            | Button spec -> TextWidth.measure (if spec.Framed then buttonText spec.Label else spec.Label)
            | ListBox spec ->
                2
                + (spec.Items
                   |> Seq.fold (fun widest item -> max widest (TextWidth.measure item)) 0)
            | Edit(spec, _) -> TextWidth.measure spec.Prompt + 1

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

    let rec private measureHeight wrap (element: Element) (width: int) =
        match element.Height with
        | Size.Fixed cells -> cells
        | _ ->
            match element.Node with
            | Empty -> 0
            | Label(lines, Wrap) -> wrap lines width |> List.length
            | Label(lines, _) -> lines.Length
            | Stack(Vertical, children) ->
                children
                |> List.sumBy (fun child ->
                    match child.Height with
                    | Size.Fixed cells -> cells
                    | _ -> measureHeight wrap child width)
            | Stack(Horizontal, children) ->
                let widths =
                    distribute width (children |> List.map (fun child -> child.Width, (fun () -> naturalWidth child)))

                List.map2 (measureHeight wrap) children widths |> List.fold max 0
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
                    rowHeight <- max rowHeight (measureHeight wrap child childWidth)

                rows + rowHeight
            | Layers layers ->
                layers
                |> List.fold (fun tallest layer -> max tallest (measureHeight wrap layer.Content width)) 0
            | Padded(left, right, top, bottom, child) -> top + bottom + measureHeight wrap child (width - left - right)
            | Bordered(_, child) -> 2 + measureHeight wrap child (width - 2)
            | Painted(_, child)
            | FrostedScrim(_, _, child)
            | Scroll child
            | Placed(_, _, child) -> measureHeight wrap child width
            | Canvas spec -> spec.Measure width
            | Button _ -> 1
            | ListBox spec -> max 1 spec.Items.Length
            | Edit(spec, masked) ->
                let columns = width - TextWidth.measure spec.Prompt

                let count =
                    (EditorLayout.geometryFor spec.Editor.Text columns spec.Wrap masked).Rows.Length

                max 1 (min spec.MaximumRows (max spec.MinimumRows count))

    let heightFor element width =
        measureHeight wrappedLines element width

    let rec translate dy (arranged: Arranged) =
        { arranged with
            Bounds =
                { arranged.Bounds with
                    Y = arranged.Bounds.Y + dy
                }
            Clip =
                { arranged.Clip with
                    Y = arranged.Clip.Y + dy
                }
            Children = arranged.Children |> List.map (translate dy)
        }

    let rec clipTo (clip: Rect) (arranged: Arranged) =
        let visible = arranged.Clip.Intersect clip

        { arranged with
            Clip = visible
            Children = arranged.Children |> List.map (clipTo visible)
        }

    let rec tryFind predicate (arranged: Arranged) =
        if predicate arranged then
            Some arranged
        else
            arranged.Children |> List.tryPick (tryFind predicate)

    let isFocusable (element: Element) =
        match element.Node with
        | ListBox _
        | Edit _ -> element.Key <> ""
        | Button spec -> spec.Focusable && element.Key <> ""
        | Canvas spec -> spec.Focusable && element.Key <> ""
        | _ -> element.Focusable && element.Key <> ""

    /// Lay out an element in bounds. `focused` keeps a focused element inside
    /// a scrolling area visible.
    let rec private arrangeWith
        wrap
        (state: UiViewState)
        (focused: string)
        (element: Element)
        (bounds: Rect)
        (clip: Rect)
        =
        let arrange = arrangeWith wrap
        let heightFor = measureHeight wrap

        let node children =
            {
                Element = element
                Bounds = bounds
                Clip = bounds.Intersect clip
                WrappedRows =
                    match element.Node with
                    | Label(lines, Wrap) -> wrap lines bounds.Width
                    | _ -> []
                Children = children
            }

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
                                Height = size
                            }
                        else
                            { bounds with
                                X = bounds.X + offset
                                Width = size
                            }

                    offset <- offset + size
                    arrange state focused child area inner)
                children
                sizes
            |> node
        | Flow children ->
            let mutable x, y, rowHeight = 0, 0, 0

            [
                for child in children do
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
                            {
                                X = bounds.X + x
                                Y = bounds.Y + y
                                Width = childWidth
                                Height = childHeight
                            }
                            inner

                    x <- x + childWidth
                    rowHeight <- max rowHeight childHeight
            ]
            |> node
        | Layers layers ->
            layers
            |> List.map (fun layer -> arrange state focused layer.Content bounds clip)
            |> node
        | Padded(left, right, top, bottom, child) ->
            [
                arrange
                    state
                    focused
                    child
                    {
                        X = bounds.X + left
                        Y = bounds.Y + top
                        Width = max 0 (bounds.Width - left - right)
                        Height = max 0 (bounds.Height - top - bottom)
                    }
                    inner
            ]
            |> node
        | Bordered(_, child) ->
            [
                arrange
                    state
                    focused
                    child
                    {
                        X = bounds.X + 1
                        Y = bounds.Y + 1
                        Width = max 0 (bounds.Width - 2)
                        Height = max 0 (bounds.Height - 2)
                    }
                    inner
            ]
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

            [
                arrange
                    state
                    focused
                    child
                    {
                        X = bounds.X + column
                        Y = bounds.Y + row
                        Width = max 0 width
                        Height = max 0 height
                    }
                    clip
            ]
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

    let arrange state focused element bounds clip =
        // Layout can measure a label several times through enclosing stacks or scrolls.
        // Only the arranged rows survive this pass, including their soft-break metadata.
        let widths =
            Dictionary<int, Dictionary<Span list list, (Span list * int voption) list>>()

        let wrap lines columns =
            let width = max 1 columns

            let labels =
                match widths.TryGetValue width with
                | true, labels -> labels
                | _ ->
                    let labels = Dictionary<_, _>(HashIdentity.Reference)
                    widths.Add(width, labels)
                    labels

            match labels.TryGetValue lines with
            | true, rows -> rows
            | _ ->
                let rows = wrappedLines lines width
                labels.Add(lines, rows)
                rows

        arrangeWith wrap state focused element bounds clip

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

            [
                if
                    isFocusable arranged.Element
                    && (insideScroll || arranged.Clip.Width > 0 && arranged.Clip.Height > 0)
                then
                    yield
                        {
                            Key = arranged.Element.Key
                            Region = region
                            Bounds = arranged.Bounds
                            IsEditor =
                                match arranged.Element.Node with
                                | Edit _ -> true
                                | _ -> false
                            SkipVerticalNavigation = arranged.Element.SkipVerticalNavigation
                        }
                for child in arranged.Children do
                    yield! collect scrollContent child region
            ]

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

    let hoverTarget (view: UiViewState) column row (arranged: Arranged) =
        let bounds = arranged.Bounds
        let key = arranged.Element.Key

        let hit =
            match arranged.Element.Node with
            | Button _ -> ValueSome(struct ("", 0))
            | ListBox spec ->
                let index = view.ListIndexAt(key, spec, row - bounds.Y)

                if spec.IsSelectable index then
                    ValueSome(struct ("", index))
                else
                    ValueNone
            | Canvas _ ->
                match arranged.Element.HoverHit with
                | Some hit -> hit bounds (column - bounds.X) (row - bounds.Y)
                | None -> ValueNone
            | _ -> ValueNone

        hit |> ValueOption.map (fun item -> struct (key, bounds, item))

    /// Calculate interaction layout state explicitly before drawing. The input
    /// snapshot and arranged tree remain unchanged and can be rendered repeatedly.
    let rec controlMetadata (view: UiViewState) (arranged: Arranged) =
        let ranges, selections =
            match arranged.Element.Node with
            | ListBox spec ->
                let rows = max 1 arranged.Bounds.Height

                if spec.Items.Length > rows then
                    let top = view.ListTop(arranged.Element.Key, spec, rows)
                    [ (top + 1, min spec.Items.Length (top + rows), spec.Items.Length) ], []
                else
                    [], []
            | Edit(spec, false) when spec.Editor.HasSelection -> [], [ arranged.Element.Key, spec.Editor.SelectedText ]
            | _ -> [], []

        ((ranges, selections), arranged.Children)
        ||> List.fold (fun (ranges, selections) child ->
            let childRanges, childSelections = controlMetadata view child
            ranges @ childRanges, selections @ childSelections)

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
                    Scrolls = state.Scrolls.Add(key, top)
                }

            | Edit(spec, masked) ->
                let editor = spec.Editor
                let text = editor.Text
                let promptWidth = TextWidth.measure spec.Prompt
                let columns = max 1 (arranged.Bounds.Width - promptWidth)
                let geometry = EditorLayout.geometryFor text columns spec.Wrap masked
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
                    Horizontal = state.Horizontal.Add(element.Key, left)
                }
            | Scroll _ when element.Key <> "" ->
                match arranged.Children with
                | child :: _ -> state.WithScroll(element.Key, arranged.Bounds.Y - child.Bounds.Y)
                | [] -> state
            | _ -> state

        List.fold update state arranged.Children

module UiMeasure =
    /// The rows an element needs at a width, as a stack would give it.
    let height (element: Element) (width: int) = UiLayout.heightFor element width

    /// The columns an element needs without wrapping.
    let width (element: Element) = UiLayout.naturalWidth element
