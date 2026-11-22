namespace Galatea.Terminal

open System
open System.Globalization
open System.Text

/// Editable text with a cursor, an optional selection, and undo history.
///
/// Offsets are UTF-16 indexes into `Text` and always fall between grapheme
/// clusters, so no operation splits a user-perceived character. Consecutive
/// typing forms one undo step; every other change is its own step.
type private EditorChange =
    { Start: int
      Removed: string
      InsertedLength: int }

type private EditorHistory =
    { // Changes are newest first, so undo can apply them in list order.
      Changes: EditorChange list
      Cursor: int
      Anchor: int option }

type private EditorSnapshot =
    { Text: string
      Boundaries: Lazy<int[]>
      Cursor: int
      Anchor: int option
      PreferredColumn: int option
      Version: int64
      Typing: bool
      Undo: EditorHistory list }

/// Text revisions are unique across all editors. A replacement editor cannot
/// repeat a revision that a pending result captured from the editor it replaced.
module private EditorRevision =
    let mutable private last = 0L
    let next () = Threading.Interlocked.Increment(&last)

module private EditorBoundaries =
    let create (text: string) =
        lazy (Array.append (StringInfo.ParseCombiningCharacters text) [| text.Length |])

    let lineStart (text: string) offset =
        if offset <= 0 then
            0
        else
            text.LastIndexOf('\n', offset - 1) + 1

    let lineEnd (text: string) (offset: int) =
        let found = text.IndexOf('\n', offset)
        if found < 0 then text.Length else found

    let selectionRange cursor anchor =
        match anchor with
        | Some value when value <> cursor -> Some(struct (min value cursor, max value cursor))
        | _ -> None

/// A private transaction builder. Only its immutable snapshot leaves an edit.
type private EditorBuffer(snapshot: EditorSnapshot) =
    let mutable text = snapshot.Text
    let mutable boundaries = snapshot.Boundaries
    let mutable cursor = snapshot.Cursor
    let mutable anchor = snapshot.Anchor
    let mutable preferredColumn = snapshot.PreferredColumn
    let mutable typing = snapshot.Typing
    let mutable undo = snapshot.Undo
    let maximumHistory = 256

    /// The cluster boundary at or before `offset`.
    let boundaryAtOrBefore offset =
        let offset = max 0 (min text.Length offset)
        let positions = boundaries.Value
        let found = Array.BinarySearch(positions, offset)

        if found >= 0 then
            positions[found]
        else
            positions[(~~~found) - 1]

    let previousBoundary offset =
        if offset <= 0 then 0 else boundaryAtOrBefore (offset - 1)

    let nextBoundary offset =
        if offset >= text.Length then
            text.Length
        else
            let positions = boundaries.Value
            let found = Array.BinarySearch(positions, offset)
            positions[if found >= 0 then found + 1 else ~~~found]

    let wordMove offset direction =
        let positions = boundaries.Value
        let found = Array.BinarySearch(positions, offset)
        let mutable boundary = if found >= 0 then found else ~~~found

        let hasNext () =
            if direction < 0 then
                boundary > 0
            else
                boundary < positions.Length - 1

        // Both directions classify a complete grapheme by its first scalar.
        let kind () =
            let index = if direction < 0 then boundary - 1 else boundary
            let mutable rune = Unchecked.defaultof<Rune>

            if not (Rune.TryGetRuneAt(text, positions[index], &rune)) then
                2
            elif Rune.IsWhiteSpace rune then
                0
            elif Rune.IsLetterOrDigit rune || rune.Value = int '_' then
                1
            else
                2

        while hasNext () && kind () = 0 do
            boundary <- boundary + direction

        if hasNext () then
            let group = kind ()

            while hasNext () && kind () = group do
                boundary <- boundary + direction

        positions[boundary]

    let wordLeft offset = wordMove offset -1
    let wordRight offset = wordMove offset 1

    let selectionRange () =
        EditorBoundaries.selectionRange cursor anchor

    let replace (source: string) start removedLength (inserted: string) =
        source.Substring(0, start) + inserted + source.Substring(start + removedLength)

    let remember change continuing =
        undo <-
            match undo with
            | ({ Changes = latest :: _ } as previous) :: rest when
                continuing && latest.Start + latest.InsertedLength = change.Start
                ->
                { previous with
                    Changes = change :: previous.Changes }
                :: rest
            | _ ->
                { Changes = [ change ]
                  Cursor = cursor
                  Anchor = anchor }
                :: undo
                |> List.truncate maximumHistory

    // A typing run only contains adjacent insertions. Applying its pieces as
    // one replacement keeps a long run's undo linear in text length.
    let undoChanges source changes =
        match changes with
        | [] -> source
        | [ change ] -> replace source change.Start change.InsertedLength change.Removed
        | _ ->
            let oldest = List.last changes
            let insertedLength = changes |> List.sumBy (fun change -> change.InsertedLength)
            replace source oldest.Start insertedLength ""

    /// Replace `start .. finish` with `value` as one undo step.
    let edit start finish (value: string) isTyping =
        let removedLength = finish - start

        if
            removedLength = value.Length
            && String.CompareOrdinal(text, start, value, 0, removedLength) = 0
        then
            cursor <- finish
        else
            let change =
                { Start = start
                  Removed = text.Substring(start, removedLength)
                  InsertedLength = value.Length }

            remember change (isTyping && typing)
            text <- replace text start removedLength value
            boundaries <- EditorBoundaries.create text
            let position = start + value.Length

            cursor <-
                if position = text.Length then
                    position
                else
                    let found = Array.BinarySearch(boundaries.Value, position)
                    boundaries.Value[if found >= 0 then found else ~~~found]

        typing <- isTyping
        anchor <- None
        preferredColumn <- None

    let move position extend =
        typing <- false
        preferredColumn <- None

        if extend then
            if anchor.IsNone then
                anchor <- Some cursor
        else
            anchor <- None

        cursor <- boundaryAtOrBefore position

    member _.TrySnapshot() =
        let textChanged = text <> snapshot.Text

        if
            textChanged
            || cursor <> snapshot.Cursor
            || anchor <> snapshot.Anchor
            || preferredColumn <> snapshot.PreferredColumn
            || typing <> snapshot.Typing
            || not (obj.ReferenceEquals(undo, snapshot.Undo))
        then
            ValueSome
                { Text = text
                  Boundaries = boundaries
                  Cursor = cursor
                  Anchor = anchor
                  PreferredColumn = preferredColumn
                  Version =
                    if textChanged then
                        EditorRevision.next ()
                    else
                        snapshot.Version
                  Typing = typing
                  Undo = undo }
        else
            ValueNone

    member _.SetCursor(offset: int, ?extend: bool) = move offset (defaultArg extend false)

    /// Move between displayed rows while retaining the original cell column.
    member _.SetVerticalCursor(offset: int, column: int, ?extend: bool) =
        move offset (defaultArg extend false)
        preferredColumn <- Some(max 0 column)

    member _.ClearSelection() =
        anchor <- None
        preferredColumn <- None

    member _.SelectAll() =
        typing <- false
        preferredColumn <- None
        anchor <- Some 0
        cursor <- text.Length

    /// Select the word or run of punctuation around an offset.
    member _.SelectWordAt(offset: int) =
        typing <- false
        preferredColumn <- None
        let offset = boundaryAtOrBefore offset

        if offset < text.Length && not (Char.IsWhiteSpace text[offset]) then
            anchor <- Some(if offset = 0 then 0 else wordLeft (nextBoundary offset))
            cursor <- wordRight offset
        else
            anchor <- None
            cursor <- offset

    /// Insert text at the cursor, replacing any selection.
    member _.Insert(value: string) =
        match selectionRange () with
        | Some(struct (start, finish)) -> edit start finish value false
        | None when value.Length > 0 -> edit cursor cursor value (not (value.Contains '\n'))
        | None -> ()

    /// Replace all text as one undo step, leaving the cursor at the end.
    member _.Replace(value: string) =
        if value <> text then
            edit 0 text.Length value false

        anchor <- None
        cursor <- text.Length
        preferredColumn <- None

    member _.DeleteBackward() =
        match selectionRange () with
        | Some(struct (start, finish)) -> edit start finish "" false
        | None when cursor > 0 -> edit (previousBoundary cursor) cursor "" false
        | None -> ()

    member _.DeleteForward() =
        match selectionRange () with
        | Some(struct (start, finish)) -> edit start finish "" false
        | None when cursor < text.Length -> edit cursor (nextBoundary cursor) "" false
        | None -> ()

    member _.DeleteWordBackward() =
        match selectionRange () with
        | Some(struct (start, finish)) -> edit start finish "" false
        | None ->
            let start = wordLeft cursor

            if start < cursor then
                edit start cursor "" false

    member _.DeleteWordForward() =
        match selectionRange () with
        | Some(struct (start, finish)) -> edit start finish "" false
        | None ->
            let finish = wordRight cursor

            if finish > cursor then
                edit cursor finish "" false

    /// Delete from the start of the current line to the cursor.
    member _.DeleteToLineStart() =
        let start = EditorBoundaries.lineStart text cursor

        if start < cursor then
            edit start cursor "" false

    /// Delete from the cursor to the end of the current line.
    member _.DeleteToLineEnd() =
        let finish = EditorBoundaries.lineEnd text cursor

        if finish > cursor then
            let kept = cursor
            edit cursor finish "" false
            cursor <- kept

    member _.MoveLeft(?extend: bool) =
        let extend = defaultArg extend false

        match selectionRange () with
        | Some(struct (start, _)) when not extend -> move start false
        | _ -> move (previousBoundary cursor) extend

    member _.MoveRight(?extend: bool) =
        let extend = defaultArg extend false

        match selectionRange () with
        | Some(struct (_, finish)) when not extend -> move finish false
        | _ -> move (nextBoundary cursor) extend

    member _.MoveWordLeft(?extend: bool) =
        move (wordLeft cursor) (defaultArg extend false)

    member _.MoveWordRight(?extend: bool) =
        move (wordRight cursor) (defaultArg extend false)

    member _.MoveLineStart(?extend: bool) =
        move (EditorBoundaries.lineStart text cursor) (defaultArg extend false)

    member _.MoveLineEnd(?extend: bool) =
        move (EditorBoundaries.lineEnd text cursor) (defaultArg extend false)

    member _.MoveDocumentStart(?extend: bool) = move 0 (defaultArg extend false)

    member _.MoveDocumentEnd(?extend: bool) =
        move text.Length (defaultArg extend false)

    member _.Undo() =
        match undo with
        | previous :: rest ->
            undo <- rest
            typing <- false
            text <- undoChanges text previous.Changes

            boundaries <- EditorBoundaries.create text
            cursor <- previous.Cursor
            anchor <- previous.Anchor
            preferredColumn <- None
        | [] -> ()

/// An immutable text, selection, cursor, and undo history. A change returns
/// a replacement; an operation that leaves the state unchanged reuses it.
type TextEditor private (snapshot: EditorSnapshot) =
    let update this action =
        let transaction = EditorBuffer(snapshot)
        action transaction

        match transaction.TrySnapshot() with
        | ValueSome next -> TextEditor(next)
        | ValueNone -> this

    new(?initial: string) =
        let text = defaultArg initial ""

        TextEditor(
            { Text = text
              Boundaries = EditorBoundaries.create text
              Cursor = text.Length
              Anchor = None
              PreferredColumn = None
              Version = EditorRevision.next ()
              Typing = false
              Undo = [] }
        )

    member _.Text = snapshot.Text
    member _.Length = snapshot.Text.Length

    /// Changes on every text change. Revisions are unique across editors.
    member _.Version = snapshot.Version

    member _.Cursor = snapshot.Cursor
    member _.Anchor = snapshot.Anchor
    member _.PreferredColumn = snapshot.PreferredColumn
    member _.HasSelection = snapshot.Anchor |> Option.exists ((<>) snapshot.Cursor)

    /// The ordered selection, or an empty range at the cursor.
    member _.Selection =
        match EditorBoundaries.selectionRange snapshot.Cursor snapshot.Anchor with
        | Some range -> range
        | None -> struct (snapshot.Cursor, snapshot.Cursor)

    member this.SelectedText =
        let struct (start, finish) = this.Selection
        snapshot.Text.Substring(start, finish - start)

    member this.ClearSelection() =
        update this (fun edit -> edit.ClearSelection())

    member this.SelectAll() =
        update this (fun edit -> edit.SelectAll())

    member this.DeleteBackward() =
        update this (fun edit -> edit.DeleteBackward())

    member this.DeleteForward() =
        update this (fun edit -> edit.DeleteForward())

    member this.DeleteWordBackward() =
        update this (fun edit -> edit.DeleteWordBackward())

    member this.DeleteWordForward() =
        update this (fun edit -> edit.DeleteWordForward())

    member this.DeleteToLineStart() =
        update this (fun edit -> edit.DeleteToLineStart())

    member this.DeleteToLineEnd() =
        update this (fun edit -> edit.DeleteToLineEnd())

    member this.Undo() = update this (fun edit -> edit.Undo())

    member this.MoveLeft(?extend: bool) =
        update this (fun edit -> edit.MoveLeft(?extend = extend))

    member this.MoveRight(?extend: bool) =
        update this (fun edit -> edit.MoveRight(?extend = extend))

    member this.MoveWordLeft(?extend: bool) =
        update this (fun edit -> edit.MoveWordLeft(?extend = extend))

    member this.MoveWordRight(?extend: bool) =
        update this (fun edit -> edit.MoveWordRight(?extend = extend))

    member this.MoveLineStart(?extend: bool) =
        update this (fun edit -> edit.MoveLineStart(?extend = extend))

    member this.MoveLineEnd(?extend: bool) =
        update this (fun edit -> edit.MoveLineEnd(?extend = extend))

    member this.MoveDocumentStart(?extend: bool) =
        update this (fun edit -> edit.MoveDocumentStart(?extend = extend))

    member this.MoveDocumentEnd(?extend: bool) =
        update this (fun edit -> edit.MoveDocumentEnd(?extend = extend))

    member this.SetCursor(offset: int, ?extend: bool) =
        update this (fun edit -> edit.SetCursor(offset, ?extend = extend))

    member this.SetVerticalCursor(offset: int, column: int, ?extend: bool) =
        update this (fun edit -> edit.SetVerticalCursor(offset, column, ?extend = extend))

    member this.SelectWordAt(offset: int) =
        update this (fun edit -> edit.SelectWordAt(offset))

    member this.Insert(text: string) =
        update this (fun edit -> edit.Insert(text))

    member this.Replace(text: string) =
        update this (fun edit -> edit.Replace(text))
