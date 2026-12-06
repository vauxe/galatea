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
    {
        Start: int
        Removed: string
        InsertedLength: int
    }

type private EditorHistory =
    { // Changes are newest first, so undo can apply them in list order.
        Changes: EditorChange list
        Cursor: int
        Anchor: int option
    }

[<NoComparison>]
type private EditorSnapshot =
    {
        Text: string
        Boundaries: Lazy<int[]>
        Cursor: int
        Anchor: int option
        PreferredColumn: int option
        Version: int64
        Typing: bool
        RecordUndo: bool
        Undo: EditorHistory list
    }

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

module private EditorText =
    let boundaryAtOrBefore (state: EditorSnapshot) offset =
        let offset = max 0 (min state.Text.Length offset)
        let positions = state.Boundaries.Value
        let found = Array.BinarySearch(positions, offset)
        positions[if found >= 0 then found else (~~~found) - 1]

    let previousBoundary state offset =
        if offset <= 0 then
            0
        else
            boundaryAtOrBefore state (offset - 1)

    let nextBoundary (state: EditorSnapshot) offset =
        if offset >= state.Text.Length then
            state.Text.Length
        else
            let positions = state.Boundaries.Value
            let found = Array.BinarySearch(positions, offset)
            positions[if found >= 0 then found + 1 else ~~~found]

    let wordMove (state: EditorSnapshot) offset direction =
        let text = state.Text
        let boundaries = state.Boundaries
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

    let wordLeft state offset = wordMove state offset -1
    let wordRight state offset = wordMove state offset 1

    let selectionRange state =
        EditorBoundaries.selectionRange state.Cursor state.Anchor

    let replace (source: string) start removedLength (inserted: string) =
        source.Substring(0, start) + inserted + source.Substring(start + removedLength)

    let remember state change continuing =
        match state.Undo with
        | ({ Changes = latest :: _ } as previous) :: rest when
            continuing && latest.Start + latest.InsertedLength = change.Start
            ->
            { previous with
                Changes = change :: previous.Changes
            }
            :: rest
        | _ ->
            {
                Changes = [ change ]
                Cursor = state.Cursor
                Anchor = state.Anchor
            }
            :: state.Undo
            |> List.truncate 256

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

    let edit start finish (value: string) isTyping state =
        let removedLength = finish - start

        let next =
            if
                removedLength = value.Length
                && String.CompareOrdinal(state.Text, start, value, 0, removedLength) = 0
            then
                { state with Cursor = finish }
            else
                let history =
                    if state.RecordUndo then
                        remember
                            state
                            {
                                Start = start
                                Removed = state.Text.Substring(start, removedLength)
                                InsertedLength = value.Length
                            }
                            (isTyping && state.Typing)
                    else
                        []

                let text = replace state.Text start removedLength value
                let boundaries = EditorBoundaries.create text
                let position = start + value.Length

                let cursor =
                    if position = text.Length then
                        position
                    else
                        let found = Array.BinarySearch(boundaries.Value, position)
                        boundaries.Value[if found >= 0 then found else ~~~found]

                { state with
                    Text = text
                    Boundaries = boundaries
                    Cursor = cursor
                    Undo = history
                }

        { next with
            Typing = isTyping
            Anchor = None
            PreferredColumn = None
        }

    let move position extend state =
        { state with
            Typing = false
            PreferredColumn = None
            Anchor =
                if extend then
                    state.Anchor |> Option.orElse (Some state.Cursor)
                else
                    None
            Cursor = boundaryAtOrBefore state position
        }

    let clearSelection state =
        { state with
            Anchor = None
            PreferredColumn = None
        }

    let selectAll state =
        { state with
            Typing = false
            PreferredColumn = None
            Anchor = Some 0
            Cursor = state.Text.Length
        }

    let selectWordAt offset state =
        let offset = boundaryAtOrBefore state offset

        let anchor, cursor =
            if offset < state.Text.Length && not (Char.IsWhiteSpace state.Text[offset]) then
                Some(
                    if offset = 0 then
                        0
                    else
                        wordLeft state (nextBoundary state offset)
                ),
                wordRight state offset
            else
                None, offset

        { state with
            Typing = false
            PreferredColumn = None
            Anchor = anchor
            Cursor = cursor
        }

    let insert (value: string) state =
        match selectionRange state with
        | Some(struct (start, finish)) -> edit start finish value false state
        | None when value.Length > 0 -> edit state.Cursor state.Cursor value (not (value.Contains '\n')) state
        | None -> state

    let replaceAll value state =
        let next =
            if value <> state.Text then
                edit 0 state.Text.Length value false state
            else
                state

        { next with
            Anchor = None
            Cursor = next.Text.Length
            PreferredColumn = None
        }

    let deleteRange start finish state =
        if start < finish then
            edit start finish "" false state
        else
            state

    let delete backward boundary state =
        match selectionRange state with
        | Some(struct (start, finish)) -> edit start finish "" false state
        | None ->
            let other = boundary state state.Cursor

            if backward then
                deleteRange other state.Cursor state
            else
                deleteRange state.Cursor other state

    let deleteToLineStart state =
        let start = EditorBoundaries.lineStart state.Text state.Cursor

        let first =
            if start = state.Cursor then
                previousBoundary state start
            else
                start

        deleteRange first state.Cursor state

    let deleteToLineEnd state =
        let next =
            deleteRange state.Cursor (EditorBoundaries.lineEnd state.Text state.Cursor) state

        { next with Cursor = state.Cursor }

    let moveHorizontal backward extend state =
        let position =
            match selectionRange state with
            | Some(struct (start, finish)) when not extend -> if backward then start else finish
            | _ ->
                if backward then
                    previousBoundary state state.Cursor
                else
                    nextBoundary state state.Cursor

        move position extend state

    let undo state =
        match state.Undo with
        | previous :: rest ->
            let text = undoChanges state.Text previous.Changes

            { state with
                Undo = rest
                Typing = false
                Text = text
                Boundaries = EditorBoundaries.create text
                Cursor = previous.Cursor
                Anchor = previous.Anchor
                PreferredColumn = None
            }
        | [] -> state

/// An immutable text, selection, cursor, and undo history. A change returns
/// a replacement; an operation that leaves the state unchanged reuses it.
type TextEditor private (snapshot: EditorSnapshot) =
    let update this action =
        let next = action snapshot
        let textChanged = next.Text <> snapshot.Text

        if
            textChanged
            || next.Cursor <> snapshot.Cursor
            || next.Anchor <> snapshot.Anchor
            || next.PreferredColumn <> snapshot.PreferredColumn
            || next.Typing <> snapshot.Typing
            || not (obj.ReferenceEquals(next.Undo, snapshot.Undo))
        then
            TextEditor(
                { next with
                    Version =
                        if textChanged then
                            EditorRevision.next ()
                        else
                            snapshot.Version
                }
            )
        else
            this

    new(?initial: string) =
        let text = defaultArg initial ""

        TextEditor(
            {
                Text = text
                Boundaries = EditorBoundaries.create text
                Cursor = text.Length
                Anchor = None
                PreferredColumn = None
                Version = EditorRevision.next ()
                Typing = false
                RecordUndo = true
                Undo = []
            }
        )

    member internal this.WithoutUndo() =
        if snapshot.RecordUndo then
            TextEditor(
                { snapshot with
                    RecordUndo = false
                    Undo = []
                }
            )
        else
            this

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

    member this.ClearSelection() = update this EditorText.clearSelection
    member this.SelectAll() = update this EditorText.selectAll

    member this.DeleteBackward() =
        update this (EditorText.delete true EditorText.previousBoundary)

    member this.DeleteForward() =
        update this (EditorText.delete false EditorText.nextBoundary)

    member this.DeleteWordBackward() =
        update this (EditorText.delete true EditorText.wordLeft)

    member this.DeleteWordForward() =
        update this (EditorText.delete false EditorText.wordRight)

    member this.DeleteToLineStart() =
        update this EditorText.deleteToLineStart

    member this.DeleteToLineEnd() = update this EditorText.deleteToLineEnd
    member this.Undo() = update this EditorText.undo

    member this.MoveLeft(?extend: bool) =
        update this (EditorText.moveHorizontal true (defaultArg extend false))

    member this.MoveRight(?extend: bool) =
        update this (EditorText.moveHorizontal false (defaultArg extend false))

    member this.MoveWordLeft(?extend: bool) =
        update this (fun state ->
            EditorText.move (EditorText.wordLeft state state.Cursor) (defaultArg extend false) state)

    member this.MoveWordRight(?extend: bool) =
        update this (fun state ->
            EditorText.move (EditorText.wordRight state state.Cursor) (defaultArg extend false) state)

    member this.MoveLineStart(?extend: bool) =
        update this (fun state ->
            EditorText.move (EditorBoundaries.lineStart state.Text state.Cursor) (defaultArg extend false) state)

    member this.MoveLineEnd(?extend: bool) =
        update this (fun state ->
            EditorText.move (EditorBoundaries.lineEnd state.Text state.Cursor) (defaultArg extend false) state)

    member this.MoveDocumentStart(?extend: bool) =
        update this (EditorText.move 0 (defaultArg extend false))

    member this.MoveDocumentEnd(?extend: bool) =
        update this (fun state -> EditorText.move state.Text.Length (defaultArg extend false) state)

    member this.SetCursor(offset: int, ?extend: bool) =
        update this (EditorText.move offset (defaultArg extend false))

    member this.SetVerticalCursor(offset: int, column: int, ?extend: bool) =
        update this (fun state ->
            { EditorText.move offset (defaultArg extend false) state with
                PreferredColumn = Some(max 0 column)
            })

    member this.SelectWordAt(offset: int) =
        update this (EditorText.selectWordAt offset)

    member this.Insert(text: string) = update this (EditorText.insert text)

    member this.Replace(text: string) =
        update this (EditorText.replaceAll text)
