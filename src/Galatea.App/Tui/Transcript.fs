namespace Galatea.Tui

open System
open System.Collections.Generic
open System.Globalization
open Galatea.Terminal
open Markdig
open Markdig.Syntax

type private SelectedSpan =
    { entryId: string
      region: TranscriptRegion
      start: int
      finish: int
      source: string
      visibleRanges: (int * int) list
      displayCopy: string option
      observedLength: int
      appendedFragments: string list
      trailingElement: string option }

type private TranscriptSelection =
    { anchor: TranscriptPosition
      active: TranscriptPosition
      spans: SelectedSpan list }

/// A reading bookmark retains the same selection contract as a live view.
type TranscriptBookmark =
    private
        { topAnchor: TranscriptPosition option
          cursor: TranscriptPosition option
          selection: TranscriptSelection option
          follow: bool
          horizontal: int
          keyboardSelecting: bool }

/// Immutable reading snapshot. Layout rows and their cache are derived values.
type private TranscriptSnapshot =
    { entries: TranscriptEntry list
      entryIndex: Map<string, TranscriptEntry>
      entryOrder: Map<string, int>
      rowIndex: IReadOnlyDictionary<string, struct (int * int)>
      cache: Map<string, TranscriptEntry * int * TranscriptPrepared * TranscriptRow list * Lazy<TranscriptAppendState>>
      rows: TranscriptRow array
      simpleSymbols: bool
      width: int
      height: int
      top: int
      follow: bool
      anchor: TranscriptPosition option
      selection: TranscriptSelection option
      cursor: TranscriptPosition option
      keyboardSelecting: bool
      horizontal: int
      layoutDirty: bool
      sourceChange: (string -> TranscriptSourceChange) option }

module private TranscriptSnapshot =
    let empty =
        { entries = []
          entryIndex = Map.empty
          entryOrder = Map.empty
          rowIndex = Dictionary<string, struct (int * int)>()
          cache = Map.empty
          rows = [||]
          simpleSymbols = false
          width = 80
          height = 20
          top = 0
          follow = true
          anchor = None
          selection = None
          cursor = None
          keyboardSelecting = false
          horizontal = 0
          layoutDirty = true
          sourceChange = None }

/// A short-lived update workspace; it never escapes a state transition.
type private TranscriptUpdate(snapshot: TranscriptSnapshot) =
    let mutable entries = snapshot.entries
    let mutable entryIndex = snapshot.entryIndex
    let mutable entryOrder = snapshot.entryOrder
    let mutable rowIndex = snapshot.rowIndex
    let mutable cache = snapshot.cache
    let mutable rows = snapshot.rows
    let mutable simpleSymbols = snapshot.simpleSymbols
    let mutable width = snapshot.width
    let mutable height = snapshot.height
    let mutable top = snapshot.top
    let mutable follow = snapshot.follow
    let mutable anchor = snapshot.anchor
    let mutable selection = snapshot.selection
    let mutable cursor = snapshot.cursor
    let mutable keyboardSelecting = snapshot.keyboardSelecting
    let mutable horizontal = snapshot.horizontal
    let mutable layoutDirty = snapshot.layoutDirty
    let mutable sourceChange = snapshot.sourceChange

    let findEntry id = entryIndex.TryFind id

    let rowPosition (row: TranscriptRow) =
        if row.sourceStart < 0 then
            TranscriptPosition.Summary
                { entryId = row.entryId
                  offset = row.FirstSource |> Option.defaultValue 0 }
        else
            TranscriptPosition.Text
                { entryId = row.entryId
                  offset = row.FirstSource |> Option.defaultValue row.sourceStart }

    let entryRows id =
        match rowIndex.TryGetValue id with
        | true, struct (first, count) -> ArraySegment(rows, first, count)
        | _ -> ArraySegment.Empty

    let findRow (position: TranscriptPosition) =
        match rowIndex.TryGetValue position.EntryId with
        | false, _ -> None
        | true, struct (first, count) ->
            let mutable found = None
            let mutable header = None
            let mutable index = first

            while index < first + count && found.IsNone do
                let row = rows[index]

                if row.style = DetailHeader then
                    header <- Some index

                match position with
                | TranscriptPosition.Summary source when
                    row.style = DetailHeader
                    && (row.cells
                        |> List.exists (fun cell ->
                            cell.sourceStart <= source.offset && source.offset <= cell.sourceEnd))
                    ->
                    found <- Some index
                | TranscriptPosition.Text source when
                    row.sourceStart >= 0
                    && row.sourceStart <= source.offset
                    && row.sourceEnd >= source.offset
                    ->
                    found <- Some index
                | _ -> ()

                index <- index + 1

            found |> Option.orElse header

    let relayout () =
        if layoutDirty then
            // Retire removed entries once per presented revision, not once
            // for each source notification in a burst.
            let ids = entries |> List.map _.id |> Set.ofList
            cache <- cache |> Map.filter (fun id _ -> ids.Contains id)

            let oldAnchor =
                if top >= 0 && top < rows.Length then
                    Some(rowPosition rows[top])
                else
                    anchor

            let isSpine (item: TranscriptEntry) =
                item.kind = Tool || item.kind = Reasoning

            let ordered = entries |> List.toArray

            let spineRole index =
                if not (isSpine ordered[index]) then
                    SpineRole.None
                else
                    let hasPrev = index > 0 && isSpine ordered[index - 1]
                    let hasNext = index + 1 < ordered.Length && isSpine ordered[index + 1]

                    match hasPrev, hasNext with
                    | false, false -> SpineRole.Single
                    | false, true -> SpineRole.Start
                    | true, true -> SpineRole.Middle
                    | true, false -> SpineRole.End

            rows <-
                ordered
                |> Array.mapi (fun index entry -> index, entry)
                |> Array.toList
                |> List.mapFold
                    (fun previous (index, entry) ->
                        let rendered =
                            match cache.TryFind entry.id with
                            | Some(old, cachedWidth, _, rendered, _) when old = entry && cachedWidth = width ->
                                rendered
                            | cached ->
                                let prepared, appendState =
                                    match cached with
                                    | Some(old, _, prepared, _, appendState) when
                                        old.text = entry.text && old.kind = entry.kind
                                        ->
                                        prepared, appendState
                                    | _ ->
                                        TranscriptLayout.prepareCached simpleSymbols entry,
                                        lazy (TranscriptLayout.createAppendState entry.text)

                                let incremental =
                                    match cached with
                                    | Some(old, cachedWidth, _, rendered, oldAppendState) when
                                        cachedWidth = width
                                        && not old.complete
                                        && old.kind <> Source
                                        && old.kind <> UserMessage
                                        && old.kind <> Shell
                                        ->
                                        TranscriptLayout.layoutAppended
                                            simpleSymbols
                                            width
                                            old
                                            oldAppendState.Value
                                            (sourceChange |> Option.map (fun transition -> transition entry.id))
                                            rendered
                                            entry
                                    | _ -> None

                                let rendered, appendState =
                                    match incremental with
                                    | Some(rendered, nextState) -> rendered, lazy nextState
                                    | None ->
                                        TranscriptLayout.layoutPrepared simpleSymbols width entry prepared, appendState

                                cache <- cache.Add(entry.id, (entry, width, prepared, rendered, appendState))
                                rendered

                        let rendered =
                            TranscriptLayout.presentRows simpleSymbols width (spineRole index) entry rendered

                        let conversationBlock (item: TranscriptEntry) =
                            match item.kind with
                            | AssistantMessage
                            | UserMessage
                            | Tool
                            | Reasoning -> true
                            | _ -> false

                        let adjacentSpine =
                            match previous with
                            | Some prior -> isSpine prior && isSpine entry
                            | None -> false

                        let spaced =
                            match previous, rendered with
                            | Some prior, first :: _ when
                                not adjacentSpine
                                && (conversationBlock entry
                                    || conversationBlock prior
                                    || (not (String.IsNullOrWhiteSpace entry.label)
                                        && not (String.IsNullOrWhiteSpace prior.label)))
                                ->
                                first.Spacer() :: rendered
                            | _ -> rendered

                        spaced, Some entry)
                    None
                |> fst
                |> List.concat
                |> List.toArray

            let index = Dictionary<string, struct (int * int)>()

            for row = 0 to rows.Length - 1 do
                let id = rows[row].entryId

                match index.TryGetValue id with
                | true, struct (first, count) -> index[id] <- struct (first, count + 1)
                | _ -> index[id] <- struct (row, 1)

            rowIndex <- index

            if follow then
                top <- max 0 (rows.Length - height)
            else
                top <- oldAnchor |> Option.bind findRow |> Option.defaultValue top
                top <- min top (max 0 (rows.Length - height))

            layoutDirty <- false
            sourceChange <- None

    let textOf (entry: TranscriptEntry) region =
        match region with
        | TranscriptRegion.Summary -> TranscriptSummaryLayout.summarySource entry
        | TranscriptRegion.Body -> entry.text

    let regionOf =
        function
        | TranscriptPosition.Summary _ -> TranscriptRegion.Summary
        | TranscriptPosition.Text _ -> TranscriptRegion.Body

    let textPosition =
        function
        | TranscriptPosition.Summary value
        | TranscriptPosition.Text value -> value

    let atRegion region position =
        match region with
        | TranscriptRegion.Summary -> TranscriptPosition.Summary position
        | TranscriptRegion.Body -> TranscriptPosition.Text position

    let sourcePosition (position: TranscriptPosition) =
        findEntry position.EntryId
        |> Option.map (fun entry ->
            let source = textOf entry (regionOf position)
            let value = textPosition position

            atRegion
                (regionOf position)
                { value with
                    offset = max 0 (min source.Length value.offset) })

    let validPosition (position: TranscriptPosition) =
        findEntry position.EntryId
        |> Option.exists (fun entry ->
            match position with
            | TranscriptPosition.Summary source ->
                let summary = TranscriptSummaryLayout.summarySource entry
                summary <> "" && source.offset >= 0 && source.offset <= summary.Length
            | TranscriptPosition.Text source -> source.offset >= 0 && source.offset <= entry.text.Length)

    let captureSelection (anchor: TranscriptPosition) (active: TranscriptPosition) =
        match sourcePosition anchor, sourcePosition active with
        | Some anchor, Some active ->
            let a, b = entryOrder[anchor.EntryId], entryOrder[active.EntryId]

            let order (position: TranscriptPosition) =
                entryOrder[position.EntryId],
                (if regionOf position = TranscriptRegion.Summary then
                     0
                 else
                     1),
                position.Offset

            let first, last =
                if order anchor <= order active then
                    anchor, active
                else
                    active, anchor

            let spans =
                entries
                |> List.skip (min a b)
                |> List.take (abs (a - b) + 1)
                |> List.collect (fun entry ->
                    [ TranscriptRegion.Summary; TranscriptRegion.Body ]
                    |> List.collect (fun region ->
                        let source = textOf entry region
                        let candidate = atRegion region { entryId = entry.id; offset = 0 }

                        if
                            source = ""
                            || (entry.kind = Compacted && region = TranscriptRegion.Summary)
                            || order candidate > order last
                            || order candidate < (entryOrder[first.EntryId],
                                                  (if regionOf first = TranscriptRegion.Summary then 0 else 1),
                                                  0)
                        then
                            []
                        else
                            let start =
                                if entry.id = first.EntryId && region = regionOf first then
                                    first.Offset
                                else
                                    0

                            let finish =
                                if entry.id = last.EntryId && region = regionOf last then
                                    last.Offset
                                else
                                    source.Length

                            if start >= finish then
                                []
                            else
                                let visibleSummary =
                                    if region = TranscriptRegion.Summary then
                                        entryRows entry.id
                                        |> Seq.filter (fun row -> row.style = DetailHeader)
                                        |> Seq.collect _.cells
                                        |> Seq.filter (fun cell ->
                                            cell.sourceStart >= start && cell.sourceEnd <= finish)
                                        |> Seq.toList
                                    else
                                        []

                                let intervals =
                                    if
                                        region = TranscriptRegion.Body
                                        && (entry.kind = Tool
                                            || entry.kind = Reasoning
                                            || entry.kind = Shell
                                            || entry.kind = Compacted)
                                        && not entry.expanded
                                    then
                                        entryRows entry.id
                                        |> Seq.filter (fun row -> row.sourceStart >= 0)
                                        |> Seq.map (fun row -> row.sourceStart, row.sourceEnd)
                                        |> Seq.fold
                                            (fun collected (lo, hi) ->
                                                match collected with
                                                | (priorLo, priorHi) :: rest when lo <= priorHi + 1 ->
                                                    (priorLo, max priorHi hi) :: rest
                                                | _ -> (lo, hi) :: collected)
                                            []
                                        |> List.rev
                                    else
                                        [ 0, source.Length ]

                                intervals
                                |> List.choose (fun (lo, hi) ->
                                    let lo = max start lo
                                    let hi = min finish hi

                                    if lo >= hi then
                                        None
                                    else
                                        Some
                                            { entryId = entry.id
                                              region = region
                                              start = lo
                                              finish = hi
                                              source = source
                                              visibleRanges =
                                                if region = TranscriptRegion.Summary then
                                                    visibleSummary
                                                    |> List.map (fun cell -> cell.sourceStart, cell.sourceEnd)
                                                else
                                                    []
                                              displayCopy =
                                                if region = TranscriptRegion.Summary then
                                                    visibleSummary |> List.map _.copyText |> String.concat "" |> Some
                                                else
                                                    None
                                              observedLength = source.Length
                                              appendedFragments = []
                                              trailingElement = None })))

            Some
                { anchor = anchor
                  active = active
                  spans = spans }
        | _ -> None

    let trailingElement (text: string) =
        let mutable offset = 0
        let mutable last = 0

        while offset < text.Length do
            last <- offset
            offset <- offset + StringInfo.GetNextTextElementLength(text, offset)

        if last < text.Length then
            Some(text.Substring last)
        else
            None

    let appendSelectionSource (span: SelectedSpan) previousLength (suffix: string) =
        if previousLength <> span.observedLength then
            None
        else
            let mutable finish = span.finish
            let mutable nextTrailingElement = None

            if suffix.Length > 0 && span.finish = previousLength && previousLength > 0 then
                let oldTrailing =
                    span.trailingElement
                    |> Option.orElseWith (fun () -> trailingElement span.source)

                match oldTrailing with
                | Some oldElement ->
                    let joined = oldElement + suffix
                    let oldBoundary = oldElement.Length
                    let boundary = TranscriptMarkdown.snap joined oldBoundary

                    if boundary < oldBoundary then
                        let elementEnd = boundary + StringInfo.GetNextTextElementLength(joined, boundary)
                        finish <- previousLength + max 0 (elementEnd - oldBoundary)

                    if finish = previousLength + suffix.Length then
                        nextTrailingElement <- trailingElement joined
                | None -> ()

            Some
                { span with
                    finish = finish
                    observedLength = previousLength + suffix.Length
                    appendedFragments =
                        if suffix.Length = 0 then
                            span.appendedFragments
                        else
                            suffix :: span.appendedFragments
                    trailingElement = nextTrailingElement }

    let matchesObservedSource (candidate: string) (span: SelectedSpan) =
        if
            candidate.Length < span.observedLength
            || span.source.Length > span.observedLength
        then
            false
        else
            let mutable offset = 0

            let mutable matches =
                String.CompareOrdinal(candidate, offset, span.source, 0, span.source.Length) = 0

            offset <- span.source.Length

            for fragment in List.rev span.appendedFragments do
                if matches then
                    matches <-
                        candidate.Length - offset >= fragment.Length
                        && String.CompareOrdinal(candidate, offset, fragment, 0, fragment.Length) = 0

                    offset <- offset + fragment.Length

            matches && offset = span.observedLength

    // Keep the original source snapshot and record trusted append fragments.
    // Unknown transitions use this history for one exact comparison, rather
    // than rebuilding a full source string on each streamed delta.
    let reconcileSelectionWith
        (transition: string -> TranscriptSourceChange)
        (lookup: string -> TranscriptEntry option)
        (summaryLookup: string -> TranscriptEntry option)
        (selected: TranscriptSelection)
        =
        let spans =
            selected.spans
            |> List.choose (fun span ->
                if span.region = TranscriptRegion.Summary then
                    summaryLookup span.entryId
                    |> Option.filter (fun entry -> TranscriptSummaryLayout.summarySource entry = span.source)
                    |> Option.map (fun _ -> span)
                else
                    match transition span.entryId with
                    | TranscriptSourceChange.Unchanged -> Some span
                    | TranscriptSourceChange.Append(previousLength, suffix) ->
                        appendSelectionSource span previousLength suffix
                    | TranscriptSourceChange.Unknown ->
                        lookup span.entryId
                        |> Option.filter (fun entry -> matchesObservedSource entry.text span)
                        |> Option.bind (fun entry ->
                            appendSelectionSource span span.observedLength (entry.text.Substring span.observedLength)))

        let validEndpoint (position: TranscriptPosition) =
            match position with
            | TranscriptPosition.Summary value ->
                summaryLookup value.entryId
                |> Option.exists (fun entry ->
                    let summary = TranscriptSummaryLayout.summarySource entry
                    summary <> "" && value.offset >= 0 && value.offset <= summary.Length)
            | TranscriptPosition.Text value ->
                match transition value.entryId with
                | TranscriptSourceChange.Unchanged ->
                    findEntry value.entryId
                    |> Option.exists (fun entry -> value.offset >= 0 && value.offset <= entry.text.Length)
                | TranscriptSourceChange.Append(previousLength, _) ->
                    value.offset >= 0 && value.offset <= previousLength
                | TranscriptSourceChange.Unknown ->
                    lookup value.entryId
                    |> Option.exists (fun entry -> value.offset >= 0 && value.offset <= entry.text.Length)

        if
            validEndpoint selected.anchor
            && validEndpoint selected.active
            && spans.Length = selected.spans.Length
        then
            Some { selected with spans = spans }
        else
            None

    let reconcileSelection (selected: TranscriptSelection) =
        reconcileSelectionWith (fun _ -> TranscriptSourceChange.Unknown) findEntry findEntry selected

    let selectedSpans () =
        selection
        |> Option.toList
        |> List.collect _.spans
        |> List.choose (fun span -> findEntry span.entryId |> Option.map (fun entry -> entry, span))

    let extendSelection position =
        selection <- selection |> Option.bind (fun saved -> captureSelection saved.anchor position)

    let keepCursorInHorizontalView () =
        match
            cursor
            |> Option.bind (fun cur -> findRow cur |> Option.map (fun index -> cur, index))
        with
        | Some(cur, index) when rows[index].horizontal ->
            let row = rows[index]
            let position = cur.Offset
            let extent = row.DisplayWidth
            let column, cellWidth = row.ColumnAtSource position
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
        Array.sub rows top (min height (rows.Length - top))

    member _.Top =
        relayout ()
        top

    member _.Follow = follow

    member _.HasNewContent =
        relayout ()
        not follow && top + height < rows.Length

    member _.Selection = selection |> Option.map (fun saved -> saved.anchor, saved.active)

    member _.SelectionRanges =
        selectedSpans ()
        |> List.choose (fun (entry, span) ->
            if span.region = TranscriptRegion.Body then
                Some(entry.id, (span.start, span.finish))
            else
                None)
        |> Map.ofList

    member _.SelectionRegionRanges =
        selectedSpans ()
        |> List.collect (fun (entry, span) ->
            if span.region = TranscriptRegion.Summary then
                span.visibleRanges |> List.map (fun range -> (entry.id, span.region), range)
            else
                [ (entry.id, span.region), (span.start, span.finish) ])

    member _.Cursor = cursor
    member _.KeyboardSelecting = keyboardSelecting
    member _.HorizontalOffset = horizontal

    member _.FocusedEntryId =
        relayout ()

        cursor
        |> Option.map _.EntryId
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

        follow <- saved.follow
        horizontal <- saved.horizontal
        cursor <- saved.cursor |> Option.filter validPosition
        selection <- saved.selection |> Option.bind reconcileSelection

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

    member _.SetEntries(next: TranscriptEntry list, ?reconcileSources: bool) =
        if next <> entries then
            let sameOrder =
                List.length next = List.length entries
                && List.forall2
                    (fun (before: TranscriptEntry) (after: TranscriptEntry) -> before.id = after.id)
                    entries
                    next

            entries <- next
            entryIndex <- next |> List.map (fun entry -> entry.id, entry) |> Map.ofList

            if not sameOrder then
                entryOrder <- next |> List.mapi (fun index entry -> entry.id, index) |> Map.ofList

            if defaultArg reconcileSources true then
                selection <- selection |> Option.bind reconcileSelection

            cursor <- cursor |> Option.filter validPosition
            layoutDirty <- true
            sourceChange <- None

    member _.SetSourceChange(change: (string -> TranscriptSourceChange) option) = sourceChange <- change

    member _.ReconcileSourceChanges
        (
            transition: string -> TranscriptSourceChange,
            lookup: string -> TranscriptEntry option,
            summaryLookup: string -> TranscriptEntry option
        ) =
        selection <-
            selection
            |> Option.bind (reconcileSelectionWith transition lookup summaryLookup)

    member _.SetSimpleSymbols(enabled) =
        if simpleSymbols <> enabled then
            simpleSymbols <- enabled
            cache <- Map.empty
            layoutDirty <- true

    member _.Layout(columns, lines) =
        let columns = max 1 columns
        let lines = max 1 lines
        let widthChanged = width <> columns
        let heightChanged = height <> lines

        if widthChanged then
            width <- columns
            layoutDirty <- true

        if heightChanged then
            height <- lines

        if heightChanged && not layoutDirty then
            top <-
                if follow then
                    max 0 (rows.Length - height)
                else
                    min top (max 0 (rows.Length - height))

            anchor <-
                if top < rows.Length then
                    Some(rowPosition rows[top])
                else
                    None

        relayout ()

        if widthChanged then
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

        match
            rows
            |> Array.tryFindIndex (fun row -> row.entryId = entryId && not (row.IsEmpty && row.sourceStart < 0))
        with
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
            |> Array.fold (fun longest row -> max longest row.DisplayWidth) 0

        horizontal <- max 0 (min (max 0 (longest - width)) (horizontal + delta))

    /// Resolve a link from the displayed cell, not a nearby source offset or trailing blank.
    member _.LinkAt(column, line) =
        relayout ()
        let index = top + line

        if
            column < 0
            || column >= width
            || line < 0
            || line >= height
            || index >= rows.Length
        then
            None
        else
            let row = rows[index]
            let left = if row.horizontal then horizontal else 0

            row.VisibleCells(left, width)
            |> Seq.tryPick (fun (x, cell) ->
                if column >= x && column < x + cell.width && cell.link <> "" then
                    Some cell.link
                else
                    None)

    member _.HitTest(column, line) =
        relayout ()
        let index = top + line

        if index < 0 || index >= rows.Length then
            None
        elif
            rows[index].sourceStart < 0
            && (rows[index].IsEmpty || rows[index].style = Omission)
        then
            None
        elif rows[index].sourceStart < 0 then
            let row = rows[index]
            let cells = row.cells |> List.toArray
            let mutable x = 0
            let mutable hit = None

            for cell in cells do
                if column >= x && column < x + cell.width && cell.sourceStart >= 0 then
                    hit <-
                        Some(
                            TranscriptPosition.Summary
                                { entryId = row.entryId
                                  offset = cell.sourceStart }
                        )

                x <- x + cell.width

            if hit.IsNone && column >= x then
                cells
                |> Array.tryFindBack (fun cell -> cell.sourceEnd >= 0)
                |> Option.map (fun cell ->
                    TranscriptPosition.Summary
                        { entryId = row.entryId
                          offset = cell.sourceEnd })
            else
                hit
        else
            let row = rows[index]
            let target = max 0 (column + if row.horizontal then horizontal else 0)
            let result = row.SourceAtColumn target

            Some(
                TranscriptPosition.Text
                    { entryId = row.entryId
                      offset = result }
            )

    member this.HitTestAfter(column, line) =
        this.HitTest(column, line)
        |> Option.map (function
            | TranscriptPosition.Summary position ->
                match findEntry position.entryId with
                | None -> TranscriptPosition.Summary position
                | Some entry ->
                    let summary = TranscriptSummaryLayout.summarySource entry

                    let finish =
                        if position.offset >= summary.Length then
                            summary.Length
                        else
                            position.offset + StringInfo.GetNextTextElementLength(summary, position.offset)

                    TranscriptPosition.Summary { position with offset = finish }
            | TranscriptPosition.Text position ->
                match findEntry position.entryId with
                | None -> TranscriptPosition.Text position
                | Some entry ->
                    let finish =
                        if position.offset >= entry.text.Length then
                            entry.text.Length
                        else
                            position.offset
                            + StringInfo.GetNextTextElementLength(entry.text, position.offset)

                    TranscriptPosition.Text
                        { position with
                            offset = min rows[top + line].sourceEnd finish })

    member _.BeginSelectionAt(position) =
        selection <- captureSelection position position
        cursor <- sourcePosition position
        follow <- false

    member _.ExtendSelectionAt(position) =
        extendSelection position
        cursor <- sourcePosition position

    member this.BeginSelection(position: TextPosition) =
        this.BeginSelectionAt(TranscriptPosition.Text position)

    member this.ExtendSelection(position: TextPosition) =
        this.ExtendSelectionAt(TranscriptPosition.Text position)

    member _.ClearSelection() =
        selection <- None
        keyboardSelecting <- false

    member _.SetCursor(position) =
        cursor <- Some position |> Option.filter validPosition

    member _.ToggleKeyboardSelection() =
        if keyboardSelecting then
            keyboardSelecting <- false
        else
            keyboardSelecting <- true

            if cursor.IsNone && rows.Length > 0 then
                cursor <- Some(rowPosition rows[min top (rows.Length - 1)])

            cursor |> Option.iter (fun pos -> selection <- captureSelection pos pos)

    member _.SelectWord(position: TranscriptPosition) =
        match findEntry position.EntryId with
        | None -> ()
        | Some entry ->
            let source = textOf entry (regionOf position)
            let mutable start = min source.Length (max 0 position.Offset)
            let mutable finish = start

            while start > 0 && Char.IsLetterOrDigit source[start - 1] do
                start <- start - 1

            while finish < source.Length && Char.IsLetterOrDigit source[finish] do
                finish <- finish + 1

            start <- TranscriptMarkdown.snap source start
            finish <- TranscriptMarkdown.snap source finish

            let at offset =
                atRegion
                    (regionOf position)
                    { entryId = position.EntryId
                      offset = offset }

            selection <- captureSelection (at start) (at finish)
            cursor <- Some(at finish)

    member _.HitDisclosure(column, line) =
        relayout ()
        let index = top + line

        if column < 0 || index < 0 || index >= rows.Length then
            None
        else
            let row = rows[index]

            if
                row.style = Omission
                && (row.kind = Tool || row.kind = Reasoning)
                && column < row.DisplayWidth
            then
                Some row.entryId
            elif
                row.style = DetailHeader
                && row.kind = Compacted
                && column < row.DisplayWidth
                && entries
                   |> List.exists (fun entry -> entry.id = row.entryId && not (String.IsNullOrEmpty entry.text))
            then
                Some row.entryId
            elif
                row.style = DetailHeader
                && (row.kind = Tool || row.kind = Reasoning || row.kind = Shell)
            then
                let marker = if simpleSymbols then 4 else 2

                let inset =
                    if (row.kind = Tool || row.kind = Reasoning) && width >= 6 then
                        3
                    elif (row.kind = Tool || row.kind = Reasoning) && width >= 4 then
                        2
                    else
                        0

                if
                    column >= inset
                    && column < inset + marker
                    && row.VisibleCells(0, width)
                       |> Seq.tryFind (fun (x, _) -> x = inset)
                       |> Option.exists (fun (_, cell) ->
                           cell.sourceStart < 0 && (cell.text = "▸" || cell.text = "▾" || cell.text = "["))
                then
                    Some row.entryId
                else
                    None
            else
                None

    member this.MoveToStart() =
        relayout ()
        follow <- false
        top <- 0

        if rows.Length > 0 then
            let firstSelectable =
                rows
                |> Array.tryFind (fun r -> r.sourceStart >= 0 || r.FirstSource.IsSome)
                |> Option.defaultValue rows[0]

            cursor <- Some(rowPosition firstSelectable)
            keepCursorInHorizontalView ()

    member this.MoveToEnd() =
        this.JumpToLatest()

        if rows.Length > 0 then
            let row = rows[rows.Length - 1]

            cursor <-
                Some(
                    if row.sourceEnd < 0 then
                        TranscriptPosition.Summary
                            { entryId = row.entryId
                              offset =
                                (findEntry row.entryId
                                 |> Option.map (fun entry -> (TranscriptSummaryLayout.summarySource entry).Length)
                                 |> Option.defaultValue 0) }
                    else
                        TranscriptPosition.Text
                            { entryId = row.entryId
                              offset = row.sourceEnd }
                )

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
        | Some(TranscriptPosition.Summary source as currentPosition) when
            (findEntry source.entryId
             |> Option.exists (fun entry ->
                 source.offset < (TranscriptSummaryLayout.summarySource entry).Length
                 || delta < 0))
            ->
            findEntry source.entryId
            |> Option.iter (fun entry ->
                let summary = TranscriptSummaryLayout.summarySource entry
                let mutable offset = source.offset

                for _ = 1 to abs delta do
                    if delta > 0 && offset < summary.Length then
                        offset <- offset + StringInfo.GetNextTextElementLength(summary, offset)
                    elif delta < 0 && offset > 0 then
                        offset <- TranscriptMarkdown.snap summary (offset - 1)

                let next = TranscriptPosition.Summary { source with offset = offset }

                if extend || keyboardSelecting then
                    selection <-
                        captureSelection (selection |> Option.map _.anchor |> Option.defaultValue currentPosition) next

                cursor <- Some next

                findRow next
                |> Option.iter (fun row ->
                    if row < top then
                        this.Scroll(row - top)
                    elif row >= top + height then
                        this.Scroll(row - top - height + 1)))
        | Some current ->
            let content = entryRows current.EntryId
            let mutable offset = current.Offset

            let mutable header =
                match current with
                | TranscriptPosition.Summary _ -> true
                | _ -> false

            let direction = if delta < 0 then -1 else 1

            for _ = 1 to (if header then max 1 (abs delta) else abs delta) do
                let mutable candidate = None
                let mutable index = if direction < 0 && not header then content.Count - 1 else 0
                let step = if direction < 0 && not header then -1 else 1

                while index >= 0 && index < content.Count && candidate.IsNone do
                    let row = content[index]

                    if row.sourceStart >= 0 then
                        if header then
                            candidate <- row.SourceBoundaries |> Seq.tryHead
                        elif
                            (direction > 0 && row.sourceEnd > offset)
                            || (direction < 0 && row.sourceStart < offset)
                        then
                            candidate <- row.AdjacentSource(offset, direction)

                    index <- index + step

                match candidate with
                | Some next ->
                    offset <- next
                    header <- false
                | None -> ()

            if not header then
                let position =
                    { entryId = current.EntryId
                      offset = offset }

                if extend || keyboardSelecting then
                    selection <-
                        captureSelection
                            (selection |> Option.map _.anchor |> Option.defaultValue current)
                            (TranscriptPosition.Text position)

                cursor <- Some(TranscriptPosition.Text position)
                keepCursorInHorizontalView ()

                findRow (TranscriptPosition.Text position)
                |> Option.iter (fun row ->
                    if row < top then
                        this.Scroll(row - top)
                    elif row >= top + height then
                        this.Scroll(row - top - height + 1))
        | None -> ()

    member this.MoveCursor(delta, extend) =
        relayout ()

        if rows.Length > 0 then
            let current =
                cursor |> Option.defaultValue (rowPosition rows[min top (rows.Length - 1)])

            let row = findRow current |> Option.defaultValue 0
            let next = min (rows.Length - 1) (max 0 (row + delta))
            let position = rowPosition rows[next]

            if extend || keyboardSelecting then
                selection <- captureSelection (selection |> Option.map _.anchor |> Option.defaultValue current) position

            cursor <- Some position
            keepCursorInHorizontalView ()

            if next < top then
                this.Scroll(next - top)
            elif next >= top + height then
                this.Scroll(next - top - height + 1)

    member _.SelectedText =
        relayout ()

        selectedSpans ()
        |> List.map (fun (entry, span) ->
            if span.region = TranscriptRegion.Summary then
                span.displayCopy |> Option.defaultValue ""
            else
                entryRows entry.id
                |> Seq.filter (fun row ->
                    row.sourceStart >= 0
                    && row.sourceEnd >= span.start
                    && row.sourceStart <= span.finish)
                |> Seq.map (fun row ->
                    let content = row.CopyText(span.start, span.finish)

                    content
                    + (if row.hardBreakAfter && row.sourceEnd < span.finish then
                           "\n"
                       else
                           ""))
                |> String.concat "")
        |> List.filter ((<>) "")
        |> String.concat "\n\n"

    member _.SelectedMarkdown =
        selectedSpans ()
        |> List.map (fun (entry, span) ->
            match span.displayCopy with
            | Some display -> display
            | None -> entry.text.Substring(span.start, span.finish - span.start))
        |> String.concat "\n\n"

    member _.Snapshot(?prepare: bool) =
        if defaultArg prepare true then
            relayout ()

        { entries = entries
          entryIndex = entryIndex
          entryOrder = entryOrder
          rowIndex = rowIndex
          cache = cache
          rows = rows
          simpleSymbols = simpleSymbols
          width = width
          height = height
          top = top
          follow = follow
          anchor = anchor
          selection = selection
          cursor = cursor
          keyboardSelecting = keyboardSelecting
          horizontal = horizontal
          layoutDirty = layoutDirty
          sourceChange = sourceChange }

/// Per-conversation reading state. Each operation returns a replacement value;
/// reading or drawing a snapshot never changes it.
type TranscriptState
    private
    (
        snapshot: TranscriptSnapshot,
        pendingEntries: Lazy<TranscriptEntry list> option,
        pendingSourceChange: (string -> TranscriptSourceChange) option
    ) =
    // Both projection and geometry are derived. Replacing a pending projection
    // keeps the last prepared snapshot, not a chain of unpresented revisions.
    let source =
        lazy
            (match pendingEntries with
             | None -> snapshot
             | Some entries ->
                 let working = TranscriptUpdate(snapshot)
                 working.SetEntries(entries.Value, reconcileSources = pendingSourceChange.IsNone)
                 working.SetSourceChange pendingSourceChange
                 working.Snapshot(prepare = false))

    let prepared = lazy (TranscriptUpdate(source.Value).Snapshot())

    new() = TranscriptState(TranscriptSnapshot.empty, None, None)

    member private _.Basis =
        if prepared.IsValueCreated then prepared.Value
        elif source.IsValueCreated then source.Value
        else snapshot

    member private _.Current =
        if prepared.IsValueCreated then
            prepared.Value
        else
            source.Value

    member private _.Read = TranscriptUpdate(prepared.Value)

    member private this.Change(action: TranscriptUpdate -> unit) =
        let working = TranscriptUpdate(this.Current)
        action working
        TranscriptState(working.Snapshot(prepare = false), None, None)

    member internal this.SetEntriesDeferred
        (
            entries: Lazy<TranscriptEntry list>,
            ?lookup: string -> TranscriptEntry option,
            ?summaryLookup: string -> TranscriptEntry option,
            ?validCursor: TranscriptPosition -> bool,
            ?sourceChange: string -> TranscriptSourceChange
        ) =
        let basis = this.Basis
        let lookupEntry = defaultArg lookup (fun _ -> None)
        let lookupSummary = defaultArg summaryLookup lookupEntry

        let pendingSourceChange =
            sourceChange
            |> Option.map (fun getChange ->
                let changes = Dictionary<string, TranscriptSourceChange>()

                fun id ->
                    match changes.TryGetValue id with
                    | true, change -> change
                    | _ ->
                        let change = getChange id
                        changes.Add(id, change)
                        change)

        match pendingSourceChange, validCursor with
        | Some transition, _ when basis.selection.IsSome || basis.cursor.IsSome ->
            let cursorIsValid position =
                match validCursor, position with
                | Some isValid, _ -> isValid position
                | None, TranscriptPosition.Summary source ->
                    lookupSummary source.entryId
                    |> Option.exists (fun entry ->
                        let summary = TranscriptSummaryLayout.summarySource entry
                        summary <> "" && source.offset >= 0 && source.offset <= summary.Length)
                | None, TranscriptPosition.Text source ->
                    match transition source.entryId with
                    | TranscriptSourceChange.Unchanged ->
                        basis.entryIndex.TryFind source.entryId
                        |> Option.exists (fun entry -> source.offset >= 0 && source.offset <= entry.text.Length)
                    | TranscriptSourceChange.Append(previousLength, _) ->
                        source.offset >= 0 && source.offset <= previousLength
                    | TranscriptSourceChange.Unknown ->
                        lookupEntry source.entryId
                        |> Option.exists (fun entry -> source.offset >= 0 && source.offset <= entry.text.Length)

            let working = TranscriptUpdate(basis)
            working.ReconcileSourceChanges(transition, lookupEntry, lookupSummary)
            let validated = working.Snapshot(prepare = false)

            TranscriptState(
                { basis with
                    selection = validated.selection
                    cursor = basis.cursor |> Option.filter cursorIsValid },
                Some entries,
                pendingSourceChange
            )
        | _, Some isValid when basis.selection.IsNone ->
            TranscriptState(
                { basis with
                    cursor = basis.cursor |> Option.filter isValid },
                Some entries,
                pendingSourceChange
            )
        | _ when basis.selection.IsSome || basis.cursor.IsSome ->
            match lookup with
            | Some lookup ->
                // Validate interaction sources immediately, without projecting unrelated history.
                let ids =
                    [ yield! basis.cursor |> Option.toList |> List.map _.EntryId
                      match basis.selection with
                      | Some selection ->
                          yield selection.anchor.EntryId
                          yield selection.active.EntryId
                          yield! selection.spans |> List.map _.entryId
                      | None -> () ]
                    |> List.distinct

                let working = TranscriptUpdate(basis)
                working.SetEntries(ids |> List.choose lookup)
                let validated = working.Snapshot(prepare = false)

                TranscriptState(
                    { basis with
                        selection = validated.selection
                        cursor = validated.cursor },
                    Some entries,
                    pendingSourceChange
                )
            | None -> this.SetEntries entries.Value
        | _ -> TranscriptState(basis, Some entries, pendingSourceChange)

    member this.Entry(id) = this.Current.entryIndex.TryFind id
    member this.Entries = this.Current.entries
    member this.Rows = this.Read.Rows |> Array.copy
    member this.VisibleRows = this.Read.VisibleRows
    member this.Top = this.Read.Top
    member this.Follow = this.Basis.follow
    member this.SimpleSymbols = this.Basis.simpleSymbols
    member this.HasNewContent = this.Read.HasNewContent
    member this.Selection = this.Read.Selection
    member this.SelectionRanges = this.Read.SelectionRanges
    member this.SelectionRegionRanges = this.Read.SelectionRegionRanges
    member this.Cursor = this.Read.Cursor
    member this.KeyboardSelecting = this.Read.KeyboardSelecting
    member this.HorizontalOffset = this.Read.HorizontalOffset
    member this.FocusedEntryId = this.Read.FocusedEntryId
    member this.AtStart = this.Read.AtStart
    member this.SelectedText = this.Read.SelectedText
    member this.SelectedMarkdown = this.Read.SelectedMarkdown

    /// Parse only when a code-copy action is requested. Cursor positions are
    /// source offsets, so display decoration and wrapping do not affect lookup.
    member this.CodeBlockAtCursor =
        let current = this.Current

        match current.cursor with
        | Some(TranscriptPosition.Text position) ->
            current.entries
            |> List.tryFind (fun entry -> entry.id = position.entryId && entry.kind <> Source)
            |> Option.bind (fun entry ->
                let parsed = Markdown.Parse(entry.text, TranscriptMarkdown.pipeline)

                let rec find (block: Block) =
                    match block with
                    | :? CodeBlock as code ->
                        let containsCursor =
                            code.Lines.Lines
                            |> Seq.take code.Lines.Count
                            |> Seq.exists (fun line ->
                                position.offset >= line.Position && position.offset <= line.Slice.End + 1)

                        if containsCursor then Some(code.Lines.ToString()) else None
                    | :? ContainerBlock as container -> container |> Seq.tryPick find
                    | _ -> None

                parsed |> Seq.tryPick find)
        | _ -> None

    member this.Bookmark() = this.Read.Bookmark()
    member this.LinkAt(column, line) = this.Read.LinkAt(column, line)
    member this.HitTest(column, line) = this.Read.HitTest(column, line)
    member this.HitTestAfter(column, line) = this.Read.HitTestAfter(column, line)
    member this.HitDisclosure(column, line) = this.Read.HitDisclosure(column, line)

    member this.RestoreBookmark(saved) =
        this.Change(fun working -> working.RestoreBookmark(saved))

    member this.SetEntries(entries) =
        if entries = this.Current.entries then
            this
        else
            this.Change(fun working -> working.SetEntries(entries))

    member this.SetSimpleSymbols(enabled) =
        if this.Basis.simpleSymbols = enabled then
            this
        else
            this.Change(fun working -> working.SetSimpleSymbols(enabled))

    member this.Layout(columns, lines) =
        let current = this.Current

        if
            not current.layoutDirty
            && current.width = max 1 columns
            && current.height = max 1 lines
        then
            this
        else
            this.Change(fun working -> working.Layout(columns, lines))

    member this.Scroll(delta) =
        this.Change(fun working -> working.Scroll(delta))

    member this.JumpToLatest() =
        this.Change(fun working -> working.JumpToLatest())

    member this.Reveal(entryId) =
        this.Change(fun working -> working.Reveal(entryId) |> ignore)

    member this.ScrollHorizontal(delta) =
        this.Change(fun working -> working.ScrollHorizontal(delta))

    member this.BeginSelection(position: TextPosition) =
        this.Change(fun working -> working.BeginSelection(position))

    member this.ExtendSelection(position: TextPosition) =
        this.Change(fun working -> working.ExtendSelection(position))

    member this.BeginSelectionAt(position: TranscriptPosition) =
        this.Change(fun working -> working.BeginSelectionAt(position))

    member this.ExtendSelectionAt(position: TranscriptPosition) =
        this.Change(fun working -> working.ExtendSelectionAt(position))

    member this.ClearSelection() =
        this.Change(fun working -> working.ClearSelection())

    /// Confirmation may release only the selection that initiated the copy.
    member this.ClearCopiedSelection(original: TranscriptState) =
        match this.Current.selection, original.Current.selection with
        | Some current, Some copied when obj.ReferenceEquals(current, copied) -> this.ClearSelection()
        | _ -> this

    member this.SetCursor(position) =
        this.Change(fun working -> working.SetCursor(position))

    member this.ToggleKeyboardSelection() =
        this.Change(fun working -> working.ToggleKeyboardSelection())

    member this.SelectWord(position: TextPosition) =
        this.Change(fun working -> working.SelectWord(TranscriptPosition.Text position))

    member this.SelectWordAt(position: TranscriptPosition) =
        this.Change(fun working -> working.SelectWord(position))

    member this.MoveToStart() =
        this.Change(fun working -> working.MoveToStart())

    member this.MoveToEnd() =
        this.Change(fun working -> working.MoveToEnd())

    member this.MoveHorizontal(delta, extend) =
        this.Change(fun working -> working.MoveHorizontal(delta, extend))

    member this.MoveCursor(delta, extend) =
        this.Change(fun working -> working.MoveCursor(delta, extend))
