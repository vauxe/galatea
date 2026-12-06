namespace Galatea.Terminal

open System
open System.Collections.Generic
open System.Collections.Immutable
open System.Linq
open System.Runtime.CompilerServices
open System.Threading

/// One visual row of an editor: the UTF-16 range it shows.
[<Struct>]
type EditorRow = { Start: int; Finish: int }

[<Struct>]
type internal EditorBoundary =
    {
        Offset: int
        Measured: int
        Cells: int
    }

type internal EditorGeometry =
    {
        Rows: ImmutableArray<EditorRow>
        Masked: bool
        /// Unwrapped rows have their own immutable grapheme/column index.
        Columns: ImmutableArray<ImmutableArray<EditorBoundary>> option
    }

/// Soft-wrap and hit-testing for editor text, shared by drawing and input.
module EditorLayout =
    type private CachedGeometry =
        {
            Columns: int
            Wrap: bool
            Geometry: EditorGeometry
        }

    type private CacheEntry() =
        let mutable latest: CachedGeometry option = None

        member _.Get columns wrap masked create =
            match Volatile.Read(&latest) with
            | Some cached when
                cached.Columns = columns
                && cached.Wrap = wrap
                && cached.Geometry.Masked = masked
                ->
                cached.Geometry
            | _ ->
                let geometry = create ()

                Volatile.Write(
                    &latest,
                    Some
                        {
                            Columns = columns
                            Wrap = wrap
                            Geometry = geometry
                        }
                )

                geometry

    // Each live immutable text has at most one width/wrap result. The weak key
    // drops old revisions when no editor or snapshot retains their text.
    let private cache = ConditionalWeakTable<string, CacheEntry>()

    let private createCacheEntry =
        ConditionalWeakTable<string, CacheEntry>.CreateValueCallback(fun _ -> CacheEntry())

    /// Visual rows for text at a width. Wrapping splits between grapheme
    /// clusters; a full last row gets an empty row for the insertion cursor.
    let private clusterWidth masked text position length =
        if masked then 1 else TextWidth.cluster text position length

    let private build (text: string) (columns: int) (wrap: bool) masked =
        let columns = max 1 columns
        let result = List<EditorRow>()
        let lineColumns = List<ImmutableArray<EditorBoundary>>()
        let mutable lineStart = 0

        while lineStart <= text.Length do
            let found = if masked then -1 else text.IndexOf('\n', lineStart)
            let lineEnd = if found < 0 then text.Length else found

            if not wrap then
                result.Add { Start = lineStart; Finish = lineEnd }
                let boundaries = List<EditorBoundary>()
                let mutable position = lineStart
                let mutable measured = 0
                let mutable cells = 0

                boundaries.Add
                    {
                        Offset = position
                        Measured = 0
                        Cells = 0
                    }

                while position < lineEnd do
                    let length =
                        min (lineEnd - position) (Globalization.StringInfo.GetNextTextElementLength(text, position))

                    let width = clusterWidth masked text position length
                    measured <- measured + width
                    cells <- cells + max 1 width
                    position <- position + length

                    boundaries.Add
                        {
                            Offset = position
                            Measured = measured
                            Cells = cells
                        }

                lineColumns.Add(ImmutableArray.CreateRange boundaries)
            else
                let mutable start = lineStart
                let mutable cells = 0
                let mutable position = lineStart

                while position < lineEnd do
                    let length =
                        min (lineEnd - position) (Globalization.StringInfo.GetNextTextElementLength(text, position))

                    let size = max 1 (clusterWidth masked text position length)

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

        {
            Rows = ImmutableArray.CreateRange result
            Masked = masked
            Columns =
                if wrap then
                    None
                else
                    Some(ImmutableArray.CreateRange lineColumns)
        }

    let internal geometryFor (text: string) (columns: int) wrap masked =
        let columns = max 1 columns
        cache.GetValue(text, createCacheEntry).Get columns wrap masked (fun () -> build text columns wrap masked)

    let internal geometry text columns wrap = geometryFor text columns wrap false

    /// Return a caller-owned array; changing it cannot change cached layout.
    let rows (text: string) (columns: int) (wrap: bool) =
        (geometry text columns wrap).Rows.ToArray()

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
        TextWidth.measureSpan (text.AsSpan(row.Start, max 0 (min offset row.Finish - row.Start)))

    /// The offset at a display column of a row, rounding to the nearer side of a cluster.
    let private hitWithMask masked (text: string) (row: EditorRow) column =
        let mutable position = row.Start
        let mutable cells = 0
        let mutable result = -1

        while result < 0 && position < row.Finish do
            let length =
                min (row.Finish - position) (Globalization.StringInfo.GetNextTextElementLength(text, position))

            let size = max 1 (clusterWidth masked text position length)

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

    let hit text row column = hitWithMask false text row column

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
               else if geometry.Masked then
                   1
               else
                   TextWidth.measureSpan (text.AsSpan(boundary.Offset, finish - boundary.Offset)))
        | None when geometry.Masked ->
            let row = geometry.Rows[rowIndex]
            let finish = min offset row.Finish
            let mutable position = row.Start
            let mutable columns = 0

            while position < finish do
                position <- position + Globalization.StringInfo.GetNextTextElementLength(text, position)
                columns <- columns + 1

            columns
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
        | None -> hitWithMask geometry.Masked text geometry.Rows[rowIndex] column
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

    let internal moveVertical columns wrap masked delta extend (editor: TextEditor) =
        let geometry = geometryFor editor.Text columns wrap masked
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
