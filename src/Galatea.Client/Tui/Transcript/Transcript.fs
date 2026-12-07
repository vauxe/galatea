namespace Galatea.Tui

open System
open System.Collections.Generic
open System.Collections.Immutable
open System.Globalization
open Galatea.Terminal
open Markdig.Syntax

[<NoComparison>]
type private SelectedSpan =
    {
        entryId: string
        region: TranscriptRegion
        start: int
        finish: int
        source: ClientText
        visibleRanges: (int * int) list
        displayCopy: string option
    }

[<NoComparison>]
type private TranscriptSelection =
    {
        anchor: TranscriptPosition
        active: TranscriptPosition
        spans: SelectedSpan list
    }

type private TranscriptAnchor =
    | SourceRow of TranscriptPosition
    | UserDividerRow of entryId: string * opening: bool
    | EntryGapRow of entryId: string
    | EntryStartRow of entryId: string

type TranscriptScrollState =
    private
        {
            anchor: TranscriptAnchor option
            top: int
            follow: bool
        }

/// A reading bookmark retains the same selection contract as a live view.
[<NoComparison>]
type TranscriptBookmark =
    private
        {
            topAnchor: TranscriptAnchor option
            cursor: TranscriptPosition option
            selection: TranscriptSelection option
            follow: bool
            horizontal: int
            keyboardSelecting: bool
        }

[<NoComparison>]
type private CachedTranscriptEntry =
    {
        entry: TranscriptEntry
        width: int
        prepared: TranscriptPrepared
        wrapped: IReadOnlyDictionary<TranscriptLine array, TranscriptRow list>
        rows: TranscriptRow list
    }

type private TranscriptLayoutChange =
    | Unchanged
    | LastEntry of TranscriptEntry
    | AllEntries

/// Immutable reading snapshot. Layout rows and their cache are derived values.
[<NoComparison>]
type private TranscriptSnapshot =
    {
        entries: TranscriptEntry list
        entryIndex: Map<string, TranscriptEntry>
        entryOrder: Map<string, int>
        cache: ImmutableDictionary<string, struct (int * int * CachedTranscriptEntry)>
        rows: TranscriptRow array
        width: int
        height: int
        top: int
        follow: bool
        anchor: TranscriptAnchor option
        selection: TranscriptSelection option
        cursor: TranscriptPosition option
        keyboardSelecting: bool
        dragPoint: struct (int * int) option
        horizontal: int
        layoutChange: TranscriptLayoutChange
    }

module private TranscriptSnapshot =
    let empty =
        {
            entries = []
            entryIndex = Map.empty
            entryOrder = Map.empty
            cache = ImmutableDictionary.Empty
            rows = [||]
            width = 80
            height = 20
            top = 0
            follow = true
            anchor = None
            selection = None
            cursor = None
            keyboardSelecting = false
            dragPoint = None
            horizontal = 0
            layoutChange = AllEntries
        }

    let findEntry snapshot id = snapshot.entryIndex.TryFind id

    let navigable (row: TranscriptRow) =
        row.sourceStart >= 0 || row.FirstSource.IsSome

    let rowPosition (row: TranscriptRow) =
        if row.sourceStart < 0 then
            TranscriptPosition.Summary
                {
                    entryId = row.entryId
                    offset = row.FirstSource |> Option.defaultValue 0
                }
        else
            TranscriptPosition.Text
                {
                    entryId = row.entryId
                    offset = row.FirstSource |> Option.defaultValue row.sourceStart
                }

    let entryRows snapshot id =
        match snapshot.cache.TryGetValue id with
        | true, struct (first, count, _) -> ArraySegment(snapshot.rows, first, count)
        | _ -> ArraySegment.Empty

    let findRow snapshot (position: TranscriptPosition) =
        match snapshot.cache.TryGetValue position.EntryId with
        | false, _ -> None
        | true, struct (first, count, _) ->
            let mutable found = None
            let mutable header = None
            let mutable tableGap = None
            let mutable index = first

            while index < first + count && found.IsNone do
                let row = snapshot.rows[index]

                if row.style = DetailHeader then
                    header <- Some index

                match position with
                | TranscriptPosition.Summary source when
                    row.style = DetailHeader
                    && (row.cells
                        |> Array.exists (fun cell ->
                            cell.sourceStart <= source.offset && source.offset <= cell.sourceEnd))
                    ->
                    found <- Some index
                | TranscriptPosition.Text source when row.sourceStart >= 0 ->
                    let offset = source.offset
                    let contains = row.sourceStart <= offset && offset <= row.sourceEnd

                    match row.TableSubRow with
                    | None when contains ->
                        let continuesAtOffset =
                            offset = row.sourceEnd
                            && row.sourceStart < offset
                            && not row.hardBreakAfter
                            && index + 1 < first + count
                            && snapshot.rows[index + 1].sourceStart <= offset
                            && offset <= snapshot.rows[index + 1].sourceEnd

                        if not continuesAtOffset then
                            found <- Some index
                    | Some _ when
                        (row.sourceStart = offset && row.sourceEnd = offset)
                        || (row.cells
                            |> Array.exists (fun cell ->
                                cell.sourceStart >= 0 && cell.sourceStart <= offset && offset <= cell.sourceEnd))
                        ->
                        found <- Some index
                    | Some _ when contains ->
                        let span = row.sourceEnd - row.sourceStart

                        if
                            tableGap
                            |> Option.forall (fun gap ->
                                let enclosing = snapshot.rows[gap]
                                span < enclosing.sourceEnd - enclosing.sourceStart)
                        then
                            tableGap <- Some index
                    | _ -> ()
                | _ -> ()

                index <- index + 1

            found |> Option.orElse tableGap |> Option.orElse header

    let private latestTop rows height = max 0 (Array.length rows - height)

    let private userStart (rows: ArraySegment<TranscriptRow>) =
        if rows[0].style = UserDivider then
            rows.Offset
        else
            rows.Offset + 1

    let private rowAnchor snapshot top =
        if top >= snapshot.rows.Length then
            None
        else
            let row = snapshot.rows[top]

            if
                row.IsEmpty
                && row.sourceStart < 0
                && top = (entryRows snapshot row.entryId).Offset
            then
                Some(EntryGapRow row.entryId)
            elif row.style = UserDivider then
                Some(UserDividerRow(row.entryId, top = userStart (entryRows snapshot row.entryId)))
            else
                Some(SourceRow(rowPosition row))

    let private findAnchor snapshot =
        function
        | EntryGapRow id ->
            let rows = entryRows snapshot id
            if rows.Count = 0 then None else Some rows.Offset
        | EntryStartRow id ->
            entryRows snapshot id
            |> Seq.tryFindIndex (fun row -> not (row.IsEmpty && row.sourceStart < 0))
            |> Option.map (fun index -> (entryRows snapshot id).Offset + index)
        | SourceRow position -> findRow snapshot position
        | UserDividerRow(id, opening) ->
            let rows = entryRows snapshot id

            if rows.Count = 0 then None
            elif opening then Some(userStart rows)
            else Some(rows.Offset + rows.Count - 1)

    let relayout snapshot =
        if snapshot.layoutChange = Unchanged then
            snapshot
        else
            let width = snapshot.width

            let oldAnchor =
                snapshot.anchor |> Option.orElseWith (fun () -> rowAnchor snapshot snapshot.top)

            let prefix, changed, retained =
                match snapshot.layoutChange with
                | LastEntry entry ->
                    let struct (first, _, _) = snapshot.cache[entry.id]
                    first, [ entry ], snapshot.cache.Remove(entry.id)
                | _ -> 0, snapshot.entries, ImmutableDictionary.Empty

            let rows = ResizeArray<TranscriptRow>()
            let cache = retained.ToBuilder()

            for entry in changed do
                let found, struct (_, _, old) = snapshot.cache.TryGetValue entry.id

                let cached =
                    if found && old.entry = entry && old.width = width then
                        old
                    else
                        let prepared =
                            if found && old.entry.kind = entry.kind && old.entry.text = entry.text then
                                old.prepared
                            else
                                let previous =
                                    if found && old.prepared.IsValueCreated then
                                        Some(old.entry, old.prepared.Value)
                                    else
                                        None

                                TranscriptLayout.prepareCached previous entry

                        let previous =
                            if found && old.entry.kind = entry.kind && old.width = width then
                                Some old.wrapped
                            else
                                None

                        let body, wrapped = TranscriptLayout.layoutPrepared width entry prepared previous

                        let rendered = TranscriptLayout.presentRows width entry body

                        {
                            entry = entry
                            width = width
                            prepared = prepared
                            wrapped = wrapped
                            rows = rendered
                        }

                let start = prefix + rows.Count

                match cached.rows with
                | [] -> ()
                | first :: _ ->
                    if start > 0 then
                        rows.Add(first.Spacer())

                    rows.AddRange cached.rows

                cache.Add(entry.id, struct (start, prefix + rows.Count - start, cached))

            let rows =
                if prefix = 0 then
                    rows.ToArray()
                else
                    let combined = Array.zeroCreate (prefix + rows.Count)
                    Array.Copy(snapshot.rows, combined, prefix)
                    rows.CopyTo(combined, prefix)
                    combined

            let laidOut =
                { snapshot with
                    rows = rows
                    cache = cache.ToImmutable()
                    layoutChange = Unchanged
                }

            let last = latestTop rows snapshot.height

            let top =
                if snapshot.follow then
                    last
                else
                    oldAnchor
                    |> Option.bind (findAnchor laidOut)
                    |> Option.defaultValue snapshot.top
                    |> min last

            { laidOut with top = top }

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

    let private sourcePosition snapshot (position: TranscriptPosition) =
        findEntry snapshot position.EntryId
        |> Option.map (fun entry ->
            let source = textOf entry (regionOf position)
            let value = textPosition position

            atRegion
                (regionOf position)
                { value with
                    offset = max 0 (min source.Length value.offset)
                })

    let private regionSource lookup summaryLookup id region =
        let lookup =
            if region = TranscriptRegion.Summary then
                summaryLookup
            else
                lookup

        lookup id |> Option.map (fun entry -> textOf entry region)

    let validPosition lookup summaryLookup (position: TranscriptPosition) =
        let region = regionOf position

        regionSource lookup summaryLookup position.EntryId region
        |> Option.exists (fun source ->
            (region = TranscriptRegion.Body || source <> "")
            && position.Offset >= 0
            && position.Offset <= source.Length)

    let private captureSelection snapshot (anchor: TranscriptPosition) (active: TranscriptPosition) =
        let entryOrder = snapshot.entryOrder

        match sourcePosition snapshot anchor, sourcePosition snapshot active with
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
                snapshot.entries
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
                            || order candidate <
                                (entryOrder[first.EntryId],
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
                                        entryRows snapshot entry.id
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
                                        entryRows snapshot entry.id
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
                                            {
                                                entryId = entry.id
                                                region = region
                                                start = lo
                                                finish = hi
                                                source = ClientText.ofString source
                                                visibleRanges =
                                                    if region = TranscriptRegion.Summary then
                                                        visibleSummary
                                                        |> List.map (fun cell -> cell.sourceStart, cell.sourceEnd)
                                                    else
                                                        []
                                                displayCopy =
                                                    if region = TranscriptRegion.Summary then
                                                        visibleSummary
                                                        |> List.map _.copyText
                                                        |> String.concat ""
                                                        |> Some
                                                    else
                                                        None
                                            })))

            Some
                {
                    anchor = anchor
                    active = active
                    spans = spans
                }
        | _ -> None

    let reconcileSelection lookup summaryLookup validPosition tryAppend (selected: TranscriptSelection) =
        let printableAscii c = c >= ' ' && c <= '~'

        let spans =
            selected.spans
            |> List.choose (fun span ->
                let appended =
                    if span.region = TranscriptRegion.Body then
                        tryAppend span.entryId span.source
                    else
                        None

                match appended with
                | Some(next, suffix) when
                    span.finish < ClientText.length span.source
                    || String.IsNullOrEmpty suffix
                    || (printableAscii suffix[0]
                        && (ClientText.lastCharacter span.source |> Option.exists printableAscii))
                    ->
                    Some { span with source = next }
                | _ ->
                    let previous = ClientText.materialize span.source

                    match regionSource lookup summaryLookup span.entryId span.region with
                    | Some source when source = previous -> Some span
                    | Some source when
                        span.region = TranscriptRegion.Body
                        && source.StartsWith(previous, StringComparison.Ordinal)
                        ->
                        let finish =
                            if span.finish = previous.Length then
                                let boundary = TranscriptMarkdown.snap source span.finish

                                if boundary = span.finish then
                                    span.finish
                                else
                                    boundary + StringInfo.GetNextTextElementLength(source, boundary)
                            else
                                span.finish

                        Some
                            { span with
                                source = ClientText.ofString source
                                finish = finish
                            }
                    | _ -> None)

        if
            spans.Length = selected.spans.Length
            && validPosition selected.anchor
            && validPosition selected.active
        then
            Some { selected with spans = spans }
        else
            None

    let private selectedSpans snapshot =
        snapshot.selection
        |> Option.toList
        |> List.collect _.spans
        |> List.choose (fun span -> findEntry snapshot span.entryId |> Option.map (fun entry -> entry, span))

    let private keepCursorInHorizontalView snapshot =
        match snapshot.cursor with
        | Some cursor ->
            match findRow snapshot cursor with
            | Some index when snapshot.rows[index].horizontal ->
                let row = snapshot.rows[index]
                let column, cellWidth = row.ColumnAtSource cursor.Offset
                let right = column + cellWidth

                let left =
                    min snapshot.horizontal (max 0 (max row.DisplayWidth right - snapshot.width))

                let horizontal =
                    if column < left then
                        column
                    elif right > left + snapshot.width then
                        max 0 (right - snapshot.width)
                    else
                        left

                { snapshot with
                    horizontal = horizontal
                }
            | Some _ -> { snapshot with horizontal = 0 }
            | None -> snapshot
        | None -> snapshot

    let visibleRows snapshot =
        Array.sub snapshot.rows snapshot.top (min snapshot.height (snapshot.rows.Length - snapshot.top))

    let selectionRegionRanges snapshot =
        selectedSpans snapshot
        |> List.collect (fun (entry, span) ->
            if span.region = TranscriptRegion.Summary then
                span.visibleRanges |> List.map (fun range -> (entry.id, span.region), range)
            else
                [ (entry.id, span.region), (span.start, span.finish) ])

    let focusedEntryId snapshot =
        snapshot.cursor
        |> Option.map _.EntryId
        |> Option.orElseWith (fun () ->
            if snapshot.top < snapshot.rows.Length then
                Some snapshot.rows[snapshot.top].entryId
            else
                None)

    let bookmark snapshot =
        {
            topAnchor = rowAnchor snapshot snapshot.top |> Option.orElse snapshot.anchor
            cursor = snapshot.cursor
            selection = snapshot.selection
            follow = snapshot.follow
            horizontal = snapshot.horizontal
            keyboardSelecting = snapshot.keyboardSelecting
        }

    let scrollState snapshot : TranscriptScrollState =
        {
            anchor = rowAnchor snapshot snapshot.top
            top = snapshot.top
            follow = snapshot.follow
        }

    let restoreScroll (saved: TranscriptScrollState) snapshot =
        let snapshot = relayout snapshot
        let last = latestTop snapshot.rows snapshot.height

        let top =
            if saved.follow then
                last
            else
                saved.anchor
                |> Option.bind (findAnchor snapshot)
                |> Option.defaultValue saved.top
                |> max 0
                |> min last

        { snapshot with
            follow = saved.follow
            anchor = saved.anchor
            top = top
        }

    let restoreBookmark (saved: TranscriptBookmark) snapshot =
        let snapshot = relayout snapshot
        let lookup = findEntry snapshot
        let valid = validPosition lookup lookup

        let selection =
            saved.selection
            |> Option.bind (reconcileSelection lookup lookup valid (fun _ _ -> None))

        let last = latestTop snapshot.rows snapshot.height

        let top =
            if saved.follow then
                last
            else
                saved.topAnchor
                |> Option.bind (findAnchor snapshot)
                |> Option.defaultValue snapshot.top
                |> max 0
                |> min last

        { snapshot with
            dragPoint = None
            follow = saved.follow
            horizontal = saved.horizontal
            cursor = saved.cursor |> Option.filter valid
            selection = selection
            keyboardSelecting = saved.keyboardSelecting && selection.IsSome
            top = top
            anchor = rowAnchor snapshot top
        }
        |> keepCursorInHorizontalView

    let rec private changedEntries (before: TranscriptEntry list) (after: TranscriptEntry list) =
        match before, after with
        | _ when obj.ReferenceEquals(before, after) -> Unchanged
        | old :: rest, entry :: next when obj.ReferenceEquals(old, entry) || old = entry -> changedEntries rest next
        | [ old ], [ entry ] when old.id = entry.id -> LastEntry entry
        | _ -> AllEntries

    let setEntries (next: TranscriptEntry list) snapshot =
        match changedEntries snapshot.entries next with
        | Unchanged -> snapshot
        | change ->
            let entries, order =
                match change with
                | LastEntry entry -> snapshot.entryIndex.Add(entry.id, entry), snapshot.entryOrder
                | _ ->
                    let order =
                        if
                            List.compareWith (fun a b -> String.CompareOrdinal(a.id, b.id)) snapshot.entries next = 0
                        then
                            snapshot.entryOrder
                        else
                            next |> List.mapi (fun index entry -> entry.id, index) |> Map.ofList

                    (next |> List.map (fun entry -> entry.id, entry) |> Map.ofList), order

            let updated =
                { snapshot with
                    entries = next
                    entryIndex = entries
                    entryOrder = order
                    layoutChange =
                        if snapshot.layoutChange = AllEntries then
                            AllEntries
                        else
                            change
                }

            let lookup = findEntry updated
            let valid = validPosition lookup lookup

            { updated with
                selection =
                    snapshot.selection
                    |> Option.bind (reconcileSelection lookup lookup valid (fun _ _ -> None))
                cursor = snapshot.cursor |> Option.filter valid
            }

    let private topAtHeight lines snapshot =
        let last = latestTop snapshot.rows lines

        if snapshot.follow then
            last
        else
            snapshot.anchor
            |> Option.bind (findAnchor snapshot)
            |> Option.defaultValue snapshot.top
            |> min last

    let layout columns lines snapshot =
        let columns = max 1 columns
        let lines = max 1 lines
        let widthChanged = snapshot.width <> columns
        let heightChanged = snapshot.height <> lines

        let sized =
            { snapshot with
                width = columns
                height = lines
                layoutChange = if widthChanged then AllEntries else snapshot.layoutChange
            }

        let positioned =
            if heightChanged && sized.layoutChange = Unchanged then
                { sized with
                    top = topAtHeight lines sized
                }
            else
                relayout sized

        if widthChanged then
            keepCursorInHorizontalView positioned
        else
            positioned

    let scroll delta snapshot =
        let snapshot = relayout snapshot

        let top =
            max 0 (min (latestTop snapshot.rows snapshot.height) (snapshot.top + delta))

        { snapshot with
            top = top
            follow = delta >= 0 && top + snapshot.height >= snapshot.rows.Length
            anchor = rowAnchor snapshot top
        }

    let jumpToLatest snapshot =
        let snapshot = relayout snapshot

        { snapshot with
            follow = true
            top = latestTop snapshot.rows snapshot.height
        }

    let reveal entryId snapshot =
        let snapshot = relayout snapshot

        match
            snapshot.rows
            |> Array.tryFindIndex (fun row -> row.entryId = entryId && not (row.IsEmpty && row.sourceStart < 0))
        with
        | None -> snapshot
        | Some index ->
            let top = min index (latestTop snapshot.rows snapshot.height)

            { snapshot with
                top = top
                follow = top + snapshot.height >= snapshot.rows.Length
                anchor = rowAnchor snapshot top
                cursor = Some(rowPosition snapshot.rows[index])
            }
            |> keepCursorInHorizontalView

    let scrollToEntry entryId snapshot =
        let snapshot = relayout snapshot
        let anchor = EntryStartRow entryId

        match findAnchor snapshot anchor with
        | None -> snapshot
        | Some index ->
            { snapshot with
                top = min index (latestTop snapshot.rows snapshot.height)
                follow = false
                anchor = Some anchor
            }

    let private previousUserAt top snapshot =
        if snapshot.follow then
            None
        else
            let rec previous line =
                if line < 0 then
                    None
                else
                    let row = snapshot.rows[line]
                    let rows = entryRows snapshot row.entryId

                    if row.kind = UserMessage && userStart rows < top then
                        Some(snapshot.entryIndex[row.entryId], userStart rows)
                    else
                        previous (rows.Offset - 1)

            previous (min top (snapshot.rows.Length - 1))

    let previousUser snapshot = previousUserAt snapshot.top snapshot

    let previousUserAtHeight height snapshot =
        let top =
            if height = snapshot.height then
                snapshot.top
            else
                topAtHeight height snapshot

        previousUserAt top snapshot

    let jumpToPreviousUser id snapshot =
        let snapshot = relayout snapshot

        match previousUser snapshot with
        | Some(entry, top) when entry.id = id ->
            { snapshot with
                top = top
                anchor = rowAnchor snapshot top
            }
        | _ -> snapshot

    let scrollHorizontal delta snapshot =
        let snapshot = relayout snapshot

        let longest =
            snapshot.rows
            |> Array.skip snapshot.top
            |> Array.truncate snapshot.height
            |> Array.filter _.horizontal
            |> Array.fold (fun longest row -> max longest row.DisplayWidth) 0

        { snapshot with
            horizontal = max 0 (min (max 0 (longest - snapshot.width)) (snapshot.horizontal + delta))
        }

    /// Resolve a link from the displayed cell, not a nearby source offset or trailing blank.
    let linkAt column line snapshot =
        let index = snapshot.top + line
        let rows = snapshot.rows
        let width = snapshot.width

        if
            column < 0
            || column >= width
            || line < 0
            || line >= snapshot.height
            || index >= rows.Length
        then
            None
        else
            let row = rows[index]
            let left = if row.horizontal then snapshot.horizontal else 0

            row.VisibleCells(left, width)
            |> Seq.tryPick (fun (x, cell) ->
                if column >= x && column < x + cell.width && cell.link <> "" then
                    Some cell.link
                else
                    None)

    let hitTest column line snapshot =
        let index = snapshot.top + line
        let rows = snapshot.rows

        if line < 0 || line >= snapshot.height || index >= rows.Length then
            None
        elif
            rows[index].sourceStart < 0
            && (rows[index].IsEmpty
                || rows[index].style = Omission
                || rows[index].style = UserDivider)
        then
            None
        elif rows[index].sourceStart < 0 then
            let row = rows[index]
            let cells = row.cells
            let mutable x = 0
            let mutable hit = None

            for cell in cells do
                if column >= x && column < x + cell.width && cell.sourceStart >= 0 then
                    hit <-
                        Some(
                            TranscriptPosition.Summary
                                {
                                    entryId = row.entryId
                                    offset = cell.sourceStart
                                }
                        )

                x <- x + cell.width

            if hit.IsNone && column >= x then
                cells
                |> Array.tryFindBack (fun cell -> cell.sourceEnd >= 0)
                |> Option.map (fun cell ->
                    TranscriptPosition.Summary
                        {
                            entryId = row.entryId
                            offset = cell.sourceEnd
                        })
            else
                hit
        else
            let row = rows[index]
            let target = max 0 (column + if row.horizontal then snapshot.horizontal else 0)
            let result = row.SourceAtColumn target

            Some(
                TranscriptPosition.Text
                    {
                        entryId = row.entryId
                        offset = result
                    }
            )

    let hitTestAfter column line snapshot =
        hitTest column line snapshot
        |> Option.map (function
            | TranscriptPosition.Summary position ->
                match findEntry snapshot position.entryId with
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
                match findEntry snapshot position.entryId with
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
                            offset = min snapshot.rows[snapshot.top + line].sourceEnd finish
                        })

    let beginSelection position (snapshot: TranscriptSnapshot) =
        { snapshot with
            selection = captureSelection snapshot position position
            cursor = sourcePosition snapshot position
        }

    let extendSelection position (snapshot: TranscriptSnapshot) =
        { snapshot with
            selection =
                snapshot.selection
                |> Option.bind (fun saved -> captureSelection snapshot saved.anchor position)
            cursor = sourcePosition snapshot position
        }

    let clearSelection (snapshot: TranscriptSnapshot) =
        { snapshot with
            dragPoint = None
            selection = None
            keyboardSelecting = false
        }

    let setCursor position (snapshot: TranscriptSnapshot) =
        let lookup = findEntry snapshot

        { snapshot with
            cursor = Some position |> Option.filter (validPosition lookup lookup)
        }

    let private viewportPosition snapshot =
        let rows = visibleRows snapshot

        rows
        |> Array.tryFind navigable
        |> Option.orElseWith (fun () -> snapshot.rows |> Array.tryFindBack navigable)
        |> Option.map rowPosition

    let toggleKeyboardSelection snapshot =
        let snapshot = { snapshot with dragPoint = None }

        if snapshot.keyboardSelecting then
            { snapshot with
                keyboardSelecting = false
            }
        else
            let cursor =
                snapshot.cursor |> Option.orElseWith (fun () -> viewportPosition snapshot)

            { snapshot with
                keyboardSelecting = true
                cursor = cursor
                selection =
                    match cursor with
                    | Some position -> captureSelection snapshot position position
                    | None -> snapshot.selection
            }

    let selectWord (position: TranscriptPosition) snapshot =
        let snapshot = { snapshot with dragPoint = None }

        match findEntry snapshot position.EntryId with
        | None -> snapshot
        | Some entry ->
            let source = textOf entry (regionOf position)
            let boundaries = System.Globalization.StringInfo.ParseCombiningCharacters source
            let offset = min source.Length (max 0 position.Offset)
            let mutable cluster = 0

            while cluster < boundaries.Length && boundaries[cluster] < offset do
                cluster <- cluster + 1

            if
                cluster > 0
                && (cluster = boundaries.Length || boundaries[cluster] > offset)
                && offset < source.Length
            then
                cluster <- cluster - 1

            let isWord index =
                match System.Text.Rune.TryGetRuneAt(source, boundaries[index]) with
                | true, rune -> System.Text.Rune.IsLetterOrDigit rune
                | _ -> false

            let mutable firstCluster = cluster
            let mutable lastCluster = cluster

            while firstCluster > 0 && isWord (firstCluster - 1) do
                firstCluster <- firstCluster - 1

            while lastCluster < boundaries.Length && isWord lastCluster do
                lastCluster <- lastCluster + 1

            let boundary index =
                if index = boundaries.Length then
                    source.Length
                else
                    boundaries[index]

            let start = boundary firstCluster
            let finish = boundary lastCluster

            let at offset =
                atRegion
                    (regionOf position)
                    {
                        entryId = position.EntryId
                        offset = offset
                    }

            let first = at (TranscriptMarkdown.snap source start)
            let last = at (TranscriptMarkdown.snap source finish)

            { snapshot with
                selection = captureSelection snapshot first last
                cursor = Some last
            }

    let foldableRow column line snapshot =
        let index = snapshot.top + line

        if
            column < 0
            || column >= snapshot.width
            || line < 0
            || line >= snapshot.height
            || index >= snapshot.rows.Length
        then
            None
        else
            let row = snapshot.rows[index]

            if
                (row.kind = Tool || row.kind = Reasoning)
                && (not row.IsEmpty || row.sourceStart >= 0)
            then
                Some row.entryId
            else
                None

    let hitDisclosure column line snapshot =
        foldableRow column line snapshot
        |> Option.orElseWith (fun () ->
            let index = snapshot.top + line

            if
                column < 0
                || line < 0
                || line >= snapshot.height
                || index >= snapshot.rows.Length
            then
                None
            else
                let row = snapshot.rows[index]

                if
                    row.style = DetailHeader
                    && (match row.kind with
                        | Compacted ->
                            column < row.DisplayWidth
                            && (findEntry snapshot row.entryId |> Option.exists (fun entry -> entry.text <> ""))
                        | Shell ->
                            column < 2
                            && row.cells |> Array.exists (fun cell -> cell.role = CellRole.Disclosure)
                        | _ -> false)
                then
                    Some row.entryId
                else
                    None)

    let moveToStart snapshot =
        let snapshot = relayout snapshot
        let rows = snapshot.rows

        let start =
            { snapshot with
                follow = false
                top = 0
            }

        if rows.Length = 0 then
            start
        else
            { start with
                cursor = rows |> Array.tryFind navigable |> Option.map rowPosition
            }
            |> keepCursorInHorizontalView

    let moveToEnd snapshot =
        let snapshot = jumpToLatest snapshot
        let rows = snapshot.rows

        match rows |> Array.tryFindBack navigable with
        | None -> snapshot
        | Some row ->
            let position =
                if row.sourceEnd < 0 then
                    TranscriptPosition.Summary
                        {
                            entryId = row.entryId
                            offset =
                                findEntry snapshot row.entryId
                                |> Option.map (fun entry -> (TranscriptSummaryLayout.summarySource entry).Length)
                                |> Option.defaultValue 0
                        }
                else
                    TranscriptPosition.Text
                        {
                            entryId = row.entryId
                            offset = row.sourceEnd
                        }

            { snapshot with cursor = Some position } |> keepCursorInHorizontalView

    let private scrollRowIntoView row snapshot =
        if row < snapshot.top then
            scroll (row - snapshot.top) snapshot
        elif row >= snapshot.top + snapshot.height then
            scroll (row - snapshot.top - snapshot.height + 1) snapshot
        else
            snapshot

    let private scrollToPosition position snapshot =
        match findRow snapshot position with
        | Some row -> scrollRowIntoView row snapshot
        | None -> snapshot

    let private moveSelection extend current position snapshot =
        let selection =
            if extend || snapshot.keyboardSelecting then
                captureSelection
                    snapshot
                    (snapshot.selection |> Option.map _.anchor |> Option.defaultValue current)
                    position
            else
                snapshot.selection

        { snapshot with
            selection = selection
            cursor = Some position
        }

    let moveHorizontal delta extend snapshot =
        let snapshot = relayout snapshot

        let current =
            snapshot.cursor |> Option.orElseWith (fun () -> viewportPosition snapshot)

        match current with
        | Some(TranscriptPosition.Summary source as currentPosition) when
            (findEntry snapshot source.entryId
             |> Option.exists (fun entry ->
                 source.offset < (TranscriptSummaryLayout.summarySource entry).Length
                 || delta < 0))
            ->
            let entry = snapshot.entryIndex[source.entryId]
            let summary = TranscriptSummaryLayout.summarySource entry
            let mutable offset = source.offset

            for _ = 1 to abs delta do
                if delta > 0 && offset < summary.Length then
                    offset <- offset + StringInfo.GetNextTextElementLength(summary, offset)
                elif delta < 0 && offset > 0 then
                    offset <- TranscriptMarkdown.snap summary (offset - 1)

            let next = TranscriptPosition.Summary { source with offset = offset }

            snapshot |> moveSelection extend currentPosition next |> scrollToPosition next
        | Some current ->
            let content = entryRows snapshot current.EntryId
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
                            candidate <- Some(defaultArg row.FirstSource row.sourceEnd)
                        elif
                            (direction > 0 && row.sourceEnd > offset)
                            || (direction < 0 && row.sourceStart < offset)
                        then
                            candidate <- row.AdjacentSource(offset, direction)

                            match candidate, row.TableSubRow with
                            | Some first, Some part ->
                                let mutable nearest = first
                                let mutable sibling = index + step

                                let belongs (part: TableSubRow) (row: TranscriptRow) =
                                    row.TableSubRow
                                    |> Option.exists (fun sibling -> sibling.physicalEnd = part.physicalEnd)

                                while sibling >= 0 && sibling < content.Count && belongs part content[sibling] do
                                    match content[sibling].AdjacentSource(offset, direction) with
                                    | Some next when (if direction > 0 then next < nearest else next > nearest) ->
                                        nearest <- next
                                    | _ -> ()

                                    sibling <- sibling + step

                                candidate <- Some nearest
                            | _ -> ()

                    index <- index + step

                match candidate with
                | Some next ->
                    offset <- next
                    header <- false
                | None -> ()

            if header then
                snapshot
            else
                let position =
                    TranscriptPosition.Text
                        {
                            entryId = current.EntryId
                            offset = offset
                        }

                snapshot
                |> moveSelection extend current position
                |> keepCursorInHorizontalView
                |> scrollToPosition position
        | None -> snapshot

    let moveCursor delta extend snapshot =
        let snapshot = relayout snapshot

        let rows = snapshot.rows
        let step = sign delta

        if rows.Length = 0 || step = 0 then
            snapshot
        else
            let viewportRow = min snapshot.top (rows.Length - 1)
            let current = snapshot.cursor |> Option.defaultValue (rowPosition rows[viewportRow])
            let row = findRow snapshot current |> Option.defaultValue viewportRow
            let mutable next = min (rows.Length - 1) (max 0 (row + delta))
            let mutable destination = None

            while next >= 0 && next < rows.Length && destination.IsNone do
                let candidate = rows[next]

                if next <> row && navigable candidate then
                    let position = rowPosition candidate

                    if findRow snapshot position = Some next then
                        destination <- Some(position, next)

                next <- next + step

            let target, moved =
                match destination with
                | Some(position, target) ->
                    target,
                    (snapshot
                     |> moveSelection extend current position
                     |> keepCursorInHorizontalView
                     |> scrollRowIntoView target)
                | None -> row, snapshot

            if
                step > 0
                && not extend
                && not snapshot.keyboardSelecting
                && (rows |> Array.tryFindIndexBack navigable) = Some target
            then
                jumpToLatest moved
            else
                moved

    let selectedText snapshot =
        selectedSpans snapshot
        |> List.map (fun (entry, span) ->
            if span.region = TranscriptRegion.Summary then
                span.displayCopy |> Option.defaultValue ""
            else
                let rows = entryRows snapshot entry.id
                let result = System.Text.StringBuilder()
                let mutable index = 0

                let appendBreak hardBreak finish =
                    if hardBreak && span.start <= finish && finish < span.finish then
                        result.Append('\n') |> ignore

                while index < rows.Count do
                    let row = rows[index]
                    index <- index + 1

                    match row.TableSubRow with
                    | Some part ->
                        // Visual sub-rows interleave columns. Copy the cells and their breaks in source order.
                        let copies = ResizeArray<int * string>()

                        let collect (row: TranscriptRow) (part: TableSubRow) =
                            for cell in row.cells do
                                if
                                    cell.copyText <> ""
                                    && cell.sourceStart < span.finish
                                    && cell.sourceEnd > span.start
                                then
                                    copies.Add(cell.sourceStart, cell.copyText)

                            for start, finish in part.breaks do
                                if span.start <= start && finish <= span.finish then
                                    copies.Add(start, "\n")

                        collect row part
                        let mutable hardBreak = row.hardBreakAfter
                        let mutable samePhysicalRow = true

                        while index < rows.Count && samePhysicalRow do
                            let continuation = rows[index]

                            match continuation.TableSubRow with
                            | Some next when next.physicalEnd = part.physicalEnd ->
                                collect continuation next
                                hardBreak <- continuation.hardBreakAfter
                                index <- index + 1
                            | _ -> samePhysicalRow <- false

                        for _, copy in copies |> Seq.sortBy fst do
                            result.Append(copy) |> ignore

                        appendBreak hardBreak part.physicalEnd
                    | None when
                        row.sourceStart >= 0
                        && row.sourceEnd >= span.start
                        && row.sourceStart <= span.finish
                        ->
                        result.Append(row.CopyText(span.start, span.finish)) |> ignore
                        appendBreak row.hardBreakAfter row.sourceEnd
                    | None -> ()

                result.ToString())
        |> List.filter ((<>) "")
        |> String.concat "\n\n"

/// Per-conversation reading state. Each operation returns a replacement value;
/// reading or drawing a snapshot never changes it.
type TranscriptState private (snapshot: TranscriptSnapshot, pendingEntries: Lazy<TranscriptEntry list> option) =
    // Keep the last prepared snapshot across unpresented revisions.
    let source =
        lazy
            (match pendingEntries with
             | None -> snapshot
             | Some entries -> TranscriptSnapshot.setEntries entries.Value snapshot)

    let prepared = lazy (TranscriptSnapshot.relayout source.Value)

    new() = TranscriptState(TranscriptSnapshot.empty, None)

    member private _.Basis =
        if prepared.IsValueCreated then prepared.Value
        elif source.IsValueCreated then source.Value
        else snapshot

    member private _.Current =
        if prepared.IsValueCreated then
            prepared.Value
        else
            source.Value

    member private _.Read = prepared.Value

    member private this.Change update =
        TranscriptState(update this.Current, None)

    member internal this.SetEntriesDeferred
        (
            entries: Lazy<TranscriptEntry list>,
            ?lookup: string -> TranscriptEntry option,
            ?summaryLookup: string -> TranscriptEntry option,
            ?validCursor: TranscriptPosition -> bool,
            ?tryAppend: string -> ClientText -> (ClientText * string) option
        ) =
        let basis = this.Basis

        match lookup with
        | Some lookup ->
            let lookupSummary = defaultArg summaryLookup lookup

            let valid =
                defaultArg validCursor (TranscriptSnapshot.validPosition lookup lookupSummary)

            // Reconcile before coalescing, so a later revision cannot revive an invalidated selection.
            TranscriptState(
                { basis with
                    selection =
                        basis.selection
                        |> Option.bind (
                            TranscriptSnapshot.reconcileSelection
                                lookup
                                lookupSummary
                                valid
                                (defaultArg tryAppend (fun _ _ -> None))
                        )
                    cursor = basis.cursor |> Option.filter valid
                },
                Some entries
            )
        | None when basis.selection.IsSome || basis.cursor.IsSome -> this.SetEntries entries.Value
        | None -> TranscriptState(basis, Some entries)

    member this.Entry(id) =
        TranscriptSnapshot.findEntry this.Current id

    member this.Entries = this.Current.entries
    member this.Rows = this.Read.rows
    member this.VisibleRows = TranscriptSnapshot.visibleRows this.Read
    member this.Top = this.Read.top
    member this.Follow = this.Basis.follow

    member this.LinesBelow =
        max 0 (this.Read.rows.Length - this.Read.top - this.Read.height)

    member this.Selection =
        this.Basis.selection |> Option.map (fun saved -> saved.anchor, saved.active)

    member internal this.SelectedEntryIds =
        this.Basis.selection
        |> Option.map (fun selection -> selection.spans |> List.map _.entryId |> Set.ofList)
        |> Option.defaultValue Set.empty

    member this.SelectionRegionRanges = TranscriptSnapshot.selectionRegionRanges this.Read
    member this.Cursor = this.Basis.cursor
    member internal this.KeyboardSelecting = this.Current.keyboardSelecting
    member this.HorizontalOffset = this.Read.horizontal
    member this.FocusedEntryId = TranscriptSnapshot.focusedEntryId this.Read
    member this.AtStart = this.Read.top = 0
    member this.SelectedText = TranscriptSnapshot.selectedText this.Read

    /// Parse only when a code-copy action is requested. Cursor positions are
    /// source offsets, so display decoration and wrapping do not affect lookup.
    member private this.CodeBlockAt(position) =
        match position with
        | Some(TranscriptPosition.Text position) ->
            this.Entry position.entryId
            |> Option.filter (fun entry -> entry.kind <> UserMessage && entry.kind <> Shell)
            |> Option.bind (fun entry ->
                let parsed = TranscriptMarkdown.parse entry.text

                let rec find (block: Block) =
                    match block with
                    | :? CodeBlock as code ->
                        let containsCursor =
                            code.Lines.Lines
                            |> Seq.take code.Lines.Count
                            |> Seq.exists (fun line ->
                                position.offset >= line.Position && position.offset <= line.Slice.End + 1)

                        if containsCursor then
                            let diff =
                                match code with
                                | :? FencedCodeBlock as fence ->
                                    fence.Info
                                    |> Option.ofObj
                                    |> Option.bind CodeHighlight.language
                                    |> Option.exists (fun language -> language.family = CodeHighlight.Diff)
                                | _ -> false

                            Some(TranscriptMarkdown.cleanCodeCopy diff (code.Lines.ToString()))
                        else
                            None
                    | :? ContainerBlock as container -> container |> Seq.tryPick find
                    | _ -> None

                parsed |> Seq.tryPick find)
        | _ -> None

    member this.CodeBlockAtCursor = this.CodeBlockAt(this.Cursor)

    member internal this.CodeHeaderSource(line) =
        let current = this.Read
        let index = current.top + line

        if line < 0 || line >= current.height then
            None
        else
            match Array.tryItem index current.rows, Array.tryItem (index + 1) current.rows with
            | Some header, Some code when
                header.style = CodeHeader && code.style = Code && code.entryId = header.entryId
                ->
                Some
                    {
                        entryId = code.entryId
                        offset = code.sourceStart
                    }
            | _ -> None

    member internal this.CopyCodeAtHeader(line) =
        this.CodeHeaderSource(line)
        |> Option.map TranscriptPosition.Text
        |> this.CodeBlockAt

    member this.Bookmark() = TranscriptSnapshot.bookmark this.Read

    member this.ScrollState() =
        TranscriptSnapshot.scrollState this.Read

    member this.RestoreScroll(saved) =
        this.Change(TranscriptSnapshot.restoreScroll saved)

    member this.LinkAt(column, line) =
        TranscriptSnapshot.linkAt column line this.Read

    member this.HitTest(column, line) =
        TranscriptSnapshot.hitTest column line this.Read

    member this.HitTestAfter(column, line) =
        TranscriptSnapshot.hitTestAfter column line this.Read

    member this.HitDisclosure(column, line) =
        TranscriptSnapshot.hitDisclosure column line this.Read

    member internal this.HitFoldBlock(column, line) =
        TranscriptSnapshot.foldableRow column line this.Read

    member this.RestoreBookmark(saved) =
        this.Change(TranscriptSnapshot.restoreBookmark saved)

    member this.SetEntries(entries) =
        let current = this.Current
        let updated = TranscriptSnapshot.setEntries entries current

        if obj.ReferenceEquals(current, updated) then
            this
        else
            TranscriptState(updated, None)

    member this.Layout(columns, lines) =
        let current = this.Current

        if
            current.layoutChange = Unchanged
            && current.width = max 1 columns
            && current.height = max 1 lines
        then
            this
        else
            this.Change(TranscriptSnapshot.layout columns lines)

    member this.Scroll(delta) =
        this.Change(TranscriptSnapshot.scroll delta)

    member this.JumpToLatest() =
        this.Change(TranscriptSnapshot.jumpToLatest)

    member this.Reveal(entryId) =
        this.Change(TranscriptSnapshot.reveal entryId)

    member this.ScrollToEntry(entryId) =
        this.Change(TranscriptSnapshot.scrollToEntry entryId)

    member internal this.LayoutWidth(columns) = this.Layout(columns, this.Basis.height)

    member internal this.PreviousUserAtHeight(height) =
        TranscriptSnapshot.previousUserAtHeight height this.Read |> Option.map fst

    member internal this.JumpToPreviousUser(id) =
        this.Change(TranscriptSnapshot.jumpToPreviousUser id)

    member this.ScrollHorizontal(delta) =
        this.Change(TranscriptSnapshot.scrollHorizontal delta)

    member this.BeginSelection(position: TextPosition) =
        this.Change(fun snapshot ->
            TranscriptSnapshot.beginSelection (TranscriptPosition.Text position) { snapshot with follow = false })

    member this.ExtendSelection(position: TextPosition) =
        this.Change(TranscriptSnapshot.extendSelection (TranscriptPosition.Text position))

    member internal this.DragPoint = this.Current.dragPoint

    member internal this.PauseFollowing() =
        this.Change(fun snapshot -> { snapshot with follow = false })

    member internal this.WithDragPoint(point) =
        this.Change(fun snapshot -> { snapshot with dragPoint = point })

    member this.BeginSelectionAt(position: TranscriptPosition) =
        this.Change(TranscriptSnapshot.beginSelection position)

    member this.ExtendSelectionAt(position: TranscriptPosition) =
        this.Change(TranscriptSnapshot.extendSelection position)

    member this.ClearSelection() =
        this.Change(TranscriptSnapshot.clearSelection)

    /// Confirmation may release only the selection that initiated the copy.
    member this.ClearCopiedSelection(original: TranscriptState) =
        match this.Current.selection, original.Current.selection with
        | Some current, Some copied when obj.ReferenceEquals(current, copied) -> this.ClearSelection()
        | _ -> this

    member this.SetCursor(position) =
        this.Change(TranscriptSnapshot.setCursor position)

    member this.ToggleKeyboardSelection() =
        this.Change(TranscriptSnapshot.toggleKeyboardSelection)

    member this.SelectWordAt(position: TranscriptPosition) =
        this.Change(TranscriptSnapshot.selectWord position)

    member this.MoveToStart() =
        this.Change(TranscriptSnapshot.moveToStart)

    member this.MoveToEnd() =
        this.Change(TranscriptSnapshot.moveToEnd)

    member this.MoveHorizontal(delta, extend) =
        this.Change(TranscriptSnapshot.moveHorizontal delta extend)

    member this.MoveCursor(delta, extend) =
        this.Change(TranscriptSnapshot.moveCursor delta extend)
