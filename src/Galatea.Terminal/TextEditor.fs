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
      Inserted: string }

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
      Undo: EditorHistory list
      Redo: EditorHistory list }

module private EditorBoundaries =
    let create (text: string) =
        lazy (Array.append (StringInfo.ParseCombiningCharacters text) [| text.Length |])

/// A private transaction builder. Only its immutable snapshot leaves an edit.
type private EditorBuffer(snapshot: EditorSnapshot) =
    let mutable text = snapshot.Text
    let mutable boundaries = snapshot.Boundaries
    let mutable cursor = snapshot.Cursor
    let mutable anchor = snapshot.Anchor
    let mutable preferredColumn = snapshot.PreferredColumn
    let mutable version = snapshot.Version
    let mutable typing = snapshot.Typing
    let mutable undo = snapshot.Undo
    let mutable redo = snapshot.Redo
    let maximumHistory = 256

    let lineStart offset =
        if offset <= 0 then
            0
        else
            text.LastIndexOf('\n', offset - 1) + 1

    let lineEnd (offset: int) =
        let found = text.IndexOf('\n', offset)
        if found < 0 then text.Length else found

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

    let isWord (position: int) =
        let value = text[position]
        Char.IsLetterOrDigit value || value = '_' || Char.IsSurrogate value

    let wordLeft offset =
        let positions = boundaries.Value
        let found = Array.BinarySearch(positions, offset)
        let mutable boundary = if found >= 0 then found else ~~~found

        let retreat () =
            boundary <- boundary - 1
            positions[boundary]

        let mutable position = offset

        while position > 0 && Char.IsWhiteSpace text[position - 1] do
            position <- retreat ()

        if position > 0 && isWord (position - 1) then
            while position > 0 && isWord (position - 1) do
                position <- retreat ()
        else
            while position > 0
                  && not (Char.IsWhiteSpace text[position - 1])
                  && not (isWord (position - 1)) do
                position <- retreat ()

        position

    let wordRight offset =
        let positions = boundaries.Value
        let found = Array.BinarySearch(positions, offset)
        let mutable boundary = if found >= 0 then found else (~~~found) - 1

        let advance () =
            boundary <- boundary + 1
            positions[boundary]

        let mutable position = offset

        while position < text.Length && Char.IsWhiteSpace text[position] do
            position <- advance ()

        if position < text.Length && isWord position then
            while position < text.Length && isWord position do
                position <- advance ()
        else
            while position < text.Length
                  && not (Char.IsWhiteSpace text[position])
                  && not (isWord position) do
                position <- advance ()

        position

    let selectionRange () =
        match anchor with
        | Some value when value <> cursor -> Some(struct (min value cursor, max value cursor))
        | _ -> None

    let replace (source: string) start removedLength (inserted: string) =
        source.Substring(0, start) + inserted + source.Substring(start + removedLength)

    let remember change continuing =
        undo <-
            match undo with
            | ({ Changes = latest :: _ } as previous) :: rest when
                continuing && latest.Start + latest.Inserted.Length = change.Start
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

        redo <- []

    // A typing run only contains adjacent insertions. Applying its pieces as
    // one replacement keeps a long run's undo and redo linear in text length.
    let undoChanges source changes =
        match changes with
        | [] -> source
        | [ change ] -> replace source change.Start change.Inserted.Length change.Removed
        | _ ->
            let oldest = List.last changes
            let insertedLength = changes |> List.sumBy (fun change -> change.Inserted.Length)
            replace source oldest.Start insertedLength ""

    let redoChanges source changes =
        match changes with
        | [] -> source
        | [ change ] -> replace source change.Start change.Removed.Length change.Inserted
        | _ ->
            let chronological = List.rev changes
            let oldest = List.head chronological
            let insertedLength = changes |> List.sumBy (fun change -> change.Inserted.Length)
            let inserted = StringBuilder(insertedLength)

            for change in chronological do
                inserted.Append(change.Inserted) |> ignore

            replace source oldest.Start 0 (inserted.ToString())

    let commit next position =
        text <- next
        boundaries <- EditorBoundaries.create next

        cursor <-
            if position = next.Length then
                position
            else
                let found = Array.BinarySearch(boundaries.Value, position)
                boundaries.Value[if found >= 0 then found else ~~~found]

        anchor <- None
        preferredColumn <- None
        version <- version + 1L

    /// Replace `start .. finish` with `value` as one undo step.
    let edit start finish (value: string) isTyping =
        let change =
            { Start = start
              Removed = text.Substring(start, finish - start)
              Inserted = value }

        remember change (isTyping && typing)
        typing <- isTyping
        commit (replace text start (finish - start) value) (start + value.Length)

    let move position extend =
        typing <- false
        preferredColumn <- None

        if extend then
            if anchor.IsNone then
                anchor <- Some cursor
        else
            anchor <- None

        cursor <- boundaryAtOrBefore position

    member _.Text = text
    member _.Length = text.Length

    /// Increases on every text change, not on cursor movement.
    member _.Version = version
    member _.Cursor = cursor
    member _.Anchor = anchor
    member _.PreferredColumn = preferredColumn
    member _.HasSelection = (selectionRange ()).IsSome

    /// The ordered selection, or an empty range at the cursor.
    member _.Selection =
        match selectionRange () with
        | Some range -> range
        | None -> struct (cursor, cursor)

    member this.SelectedText =
        let struct (start, finish) = this.Selection
        text.Substring(start, finish - start)

    member _.CanUndo = not undo.IsEmpty

    member _.Snapshot =
        { Text = text
          Boundaries = boundaries
          Cursor = cursor
          Anchor = anchor
          PreferredColumn = preferredColumn
          Version = version
          Typing = typing
          Undo = undo
          Redo = redo }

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
    member this.Insert(value: string) =
        let struct (start, finish) = this.Selection
        let continuing = start = finish && not (value.Contains '\n')
        edit start finish value continuing

    /// Replace all text as one undo step, leaving the cursor at the end.
    member _.Replace(value: string) =
        if value <> text then
            edit 0 text.Length value false

        anchor <- None
        cursor <- text.Length
        preferredColumn <- None

    member this.DeleteBackward() =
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
        let start = lineStart cursor

        if start < cursor then
            edit start cursor "" false

    /// Delete from the cursor to the end of the current line.
    member _.DeleteToLineEnd() =
        let finish = lineEnd cursor

        if finish > cursor then
            let kept = cursor
            edit cursor finish "" false
            cursor <- kept

    /// Delete the current line, including its line break.
    member _.DeleteLine() =
        let start = lineStart cursor
        let finish = lineEnd cursor

        let finish, start =
            if finish < text.Length then finish + 1, start
            elif start > 0 then finish, start - 1
            else finish, start

        if finish > start then
            edit start finish "" false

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
        move (lineStart cursor) (defaultArg extend false)

    member _.MoveLineEnd(?extend: bool) =
        move (lineEnd cursor) (defaultArg extend false)

    member _.MoveDocumentStart(?extend: bool) = move 0 (defaultArg extend false)

    member _.MoveDocumentEnd(?extend: bool) =
        move text.Length (defaultArg extend false)

    member _.LineStart(offset: int) =
        lineStart (max 0 (min text.Length offset))

    member _.LineEnd(offset: int) =
        lineEnd (max 0 (min text.Length offset))

    member _.Undo() =
        match undo with
        | previous :: rest ->
            redo <-
                { previous with
                    Cursor = cursor
                    Anchor = anchor }
                :: redo

            undo <- rest
            typing <- false
            text <- undoChanges text previous.Changes

            boundaries <- EditorBoundaries.create text
            version <- version + 1L
            cursor <- previous.Cursor
            anchor <- previous.Anchor
            preferredColumn <- None
        | [] -> ()

    member _.Redo() =
        match redo with
        | next :: rest ->
            undo <-
                { next with
                    Cursor = cursor
                    Anchor = anchor }
                :: undo

            redo <- rest
            typing <- false
            text <- redoChanges text next.Changes

            boundaries <- EditorBoundaries.create text
            version <- version + 1L
            cursor <- next.Cursor
            anchor <- next.Anchor
            preferredColumn <- None
        | [] -> ()

/// An immutable text, selection, cursor, and undo history. Every edit returns
/// a replacement; existing views and prior application states remain unchanged.
type TextEditor private (snapshot: EditorSnapshot) =
    let value = EditorBuffer(snapshot)

    let update action =
        let transaction = EditorBuffer(snapshot)
        action transaction
        TextEditor(transaction.Snapshot)

    new(?initial: string) =
        let text = defaultArg initial ""

        TextEditor(
            { Text = text
              Boundaries = EditorBoundaries.create text
              Cursor = text.Length
              Anchor = None
              PreferredColumn = None
              Version = 0L
              Typing = false
              Undo = []
              Redo = [] }
        )

    member _.Text = value.Text
    member _.Length = value.Length
    member _.Version = value.Version
    member _.Cursor = value.Cursor
    member _.Anchor = value.Anchor
    member _.PreferredColumn = value.PreferredColumn
    member _.HasSelection = value.HasSelection
    member _.Selection = value.Selection
    member _.SelectedText = value.SelectedText
    member _.CanUndo = value.CanUndo

    member _.ClearSelection() =
        update (fun edit -> edit.ClearSelection())

    member _.SelectAll() = update (fun edit -> edit.SelectAll())

    member _.DeleteBackward() =
        update (fun edit -> edit.DeleteBackward())

    member _.DeleteForward() =
        update (fun edit -> edit.DeleteForward())

    member _.DeleteWordBackward() =
        update (fun edit -> edit.DeleteWordBackward())

    member _.DeleteWordForward() =
        update (fun edit -> edit.DeleteWordForward())

    member _.DeleteToLineStart() =
        update (fun edit -> edit.DeleteToLineStart())

    member _.DeleteToLineEnd() =
        update (fun edit -> edit.DeleteToLineEnd())

    member _.DeleteLine() = update (fun edit -> edit.DeleteLine())
    member _.Undo() = update (fun edit -> edit.Undo())
    member _.Redo() = update (fun edit -> edit.Redo())

    member _.MoveLeft(?extend: bool) =
        update (fun edit -> edit.MoveLeft(?extend = extend))

    member _.MoveRight(?extend: bool) =
        update (fun edit -> edit.MoveRight(?extend = extend))

    member _.MoveWordLeft(?extend: bool) =
        update (fun edit -> edit.MoveWordLeft(?extend = extend))

    member _.MoveWordRight(?extend: bool) =
        update (fun edit -> edit.MoveWordRight(?extend = extend))

    member _.MoveLineStart(?extend: bool) =
        update (fun edit -> edit.MoveLineStart(?extend = extend))

    member _.MoveLineEnd(?extend: bool) =
        update (fun edit -> edit.MoveLineEnd(?extend = extend))

    member _.MoveDocumentStart(?extend: bool) =
        update (fun edit -> edit.MoveDocumentStart(?extend = extend))

    member _.MoveDocumentEnd(?extend: bool) =
        update (fun edit -> edit.MoveDocumentEnd(?extend = extend))

    member _.SetCursor(offset: int, ?extend: bool) =
        update (fun edit -> edit.SetCursor(offset, ?extend = extend))

    member _.SetVerticalCursor(offset: int, column: int, ?extend: bool) =
        update (fun edit -> edit.SetVerticalCursor(offset, column, ?extend = extend))

    member _.SelectWordAt(offset: int) =
        update (fun edit -> edit.SelectWordAt(offset))

    member _.Insert(text: string) = update (fun edit -> edit.Insert(text))
    member _.Replace(text: string) = update (fun edit -> edit.Replace(text))
    member _.LineStart(offset: int) = value.LineStart(offset)
    member _.LineEnd(offset: int) = value.LineEnd(offset)
