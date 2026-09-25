namespace Galatea.Tui

open System
open System.Globalization
open Hex1b
open Hex1b.Documents
open Hex1b.Input
open Hex1b.Layout
open Hex1b.Theming
open Hex1b.Widgets

type private ComposerRow =
    { line: int
      column: int
      start: int
      finish: int }

/// A bounded, soft-wrapped view of the original EditorState. Hex1b still owns
/// editing, undo, selection and text rendering; wrapping never changes the draft.
type internal ComposerRenderer(editor: EditorState, gate: obj, invalidate: unit -> unit, onCopy: string -> unit) =
    let renderer = TextEditorViewRenderer.Instance :> IEditorViewRenderer
    let mutable width = 76
    let mutable cachedWidth = 0
    let mutable version = -1L
    let mutable rows: ComposerRow array = [||]
    let mutable top = 0
    let mutable lastCursor = -1
    let mutable lastVersion = -1L
    let mutable viewportHeight = 1
    let mutable prompt = "> "
    let mutable placeholder = ""

    let layout columns =
        let columns = max 1 columns
        let document = editor.Document
        let currentVersion = document.Version

        if version <> currentVersion || cachedWidth <> columns then
            let result = ResizeArray<ComposerRow>()

            for line = 1 to document.LineCount do
                let text = document.GetLineText line
                let offset = document.PositionToOffset(DocumentPosition(line, 1)).Value
                let mutable start = 0
                let mutable cells = 0
                let elements = StringInfo.GetTextElementEnumerator text

                let add finish =
                    result.Add
                        { line = line
                          column = start
                          start = offset + start
                          finish = offset + finish }

                    start <- finish
                    cells <- 0

                while elements.MoveNext() do
                    let grapheme = elements.GetTextElement()
                    let size = DisplayWidth.GetGraphemeWidth grapheme

                    if cells > 0 && cells + size > columns then
                        add elements.ElementIndex

                    cells <- cells + size

                // A full final row needs a place for the insertion cursor.
                if cells >= columns then
                    add text.Length

                add text.Length

            rows <- result.ToArray()
            version <- currentVersion
            cachedWidth <- columns

        rows

    let cursorRow () =
        let offset = editor.Cursor.Position.Value
        rows |> Array.findIndexBack (fun row -> row.start <= offset)

    let hit row x =
        let row = rows[max 0 (min (rows.Length - 1) row)]

        let offset =
            renderer.HitTest(max 0 (min (width - 1) x), 0, editor, width, 1, row.line, row.column)

        if offset.HasValue then
            DocumentOffset(min row.finish offset.Value.Value)
        else
            DocumentOffset row.finish

    member _.Prompt
        with set value = prompt <- value

    member _.Placeholder
        with set value = placeholder <- value

    member _.Height = min 6 (layout width).Length

    member _.RevealCursor() = lastCursor <- -1

    member _.CopySelection() =
        let text =
            lock gate (fun () ->
                if editor.Cursor.HasSelection then
                    editor.Document.GetText(editor.Cursor.SelectionRange)
                else
                    "")

        if text <> "" then
            onCopy text

    member _.Scroll amount =
        lock gate (fun () ->
            layout width |> ignore
            top <- max 0 (min (rows.Length - viewportHeight) (top + amount)))

        invalidate ()

    member this.Drag(x, y) =
        if x < 2 then
            DragHandler()
        else
            lock gate (fun () ->
                layout width |> ignore
                editor.SetCursorPosition(hit (top + y) (x - 2), false))

            DragHandler(
                Action<InputBindingActionContext, int, int>(fun context dx dy ->
                    lock gate (fun () ->
                        let target = y + dy

                        if target < 0 then
                            this.Scroll -1
                        elif target >= viewportHeight then
                            this.Scroll 1

                        editor.SetCursorPosition(
                            hit (top + max 0 (min (viewportHeight - 1) target)) (x + dx - 2),
                            true
                        ))

                    context.FocusedNode |> Option.ofObj |> Option.iter _.MarkDirty()
                    invalidate ()),
                Action<InputBindingActionContext>(fun context ->
                    context.FocusedNode |> Option.ofObj |> Option.iter _.MarkDirty()
                    this.CopySelection()
                    invalidate ())
            )

    interface IGutterProvider with
        member _.GetWidth _ = 2

        member _.RenderLine(context, theme, x, y, _, _) =
            context.WriteClipped(x, y, theme.Get(EditorTheme.BackgroundColor).ToBackgroundAnsi() + "  ")

    interface IEditorViewRenderer with
        member _.GetTotalLines(_, _) =
            // Expose one scrollable view to EditorNode. Height and scrolling are
            // owned here; its logical-line scrollbar cannot represent soft wraps.
            1

        member _.GetMaxLineWidth(_, _, _, _) = width

        member _.Render(context, _, viewport, _, _, focused, nibble, decorations, hints, _, folds) =
            lock gate (fun () ->
                let resized = width <> max 1 viewport.Width
                width <- max 1 viewport.Width
                viewportHeight <- viewport.Height
                layout width |> ignore

                if resized then
                    invalidate ()

                if resized || lastCursor <> editor.Cursor.Position.Value || lastVersion <> version then
                    let cursor = cursorRow ()
                    top <- min top cursor
                    top <- max top (cursor - viewport.Height + 1)

                top <- max 0 (min top (rows.Length - viewport.Height))
                lastCursor <- editor.Cursor.Position.Value
                lastVersion <- version
                let foreground = context.Theme.Get(EditorTheme.ForegroundColor).ToForegroundAnsi()
                let background = context.Theme.Get(EditorTheme.BackgroundColor).ToBackgroundAnsi()
                context.WriteClipped(viewport.X - 2, viewport.Y, foreground + background + prompt)

                for y = 0 to viewport.Height - 1 do
                    let area = Rect(viewport.X, viewport.Y + y, viewport.Width, 1)

                    if top + y < rows.Length then
                        let row = rows[top + y]

                        renderer.Render(
                            context,
                            editor,
                            area,
                            row.line,
                            row.column,
                            focused,
                            nibble,
                            decorations,
                            hints,
                            false,
                            folds
                        )
                    else
                        context.WriteClipped(area.X, area.Y, foreground + background + String(' ', area.Width))

                if editor.Document.Length = 0 && viewport.Width > 1 && viewport.Height > 0 then
                    // Leave the insertion cursor to the editor. This is presentation,
                    // never draft text that could be selected, copied, or submitted.
                    let hint = placeholder.Substring(0, min placeholder.Length (viewport.Width - 1))
                    let muted = context.Theme.Get(TerminalTheme.muted).ToForegroundAnsi()
                    context.WriteClipped(viewport.X + 1, viewport.Y, muted + background + hint))

        member _.HitTest(x, y, _, _, height, _, _) =
            lock gate (fun () ->
                layout width |> ignore

                if x < 0 || y < 0 || y >= height then
                    Nullable()
                else
                    Nullable(hit (top + y) x))

        member _.HandleNavigation(direction, _, extend, _) =
            lock gate (fun () ->
                match direction with
                | CursorDirection.Up
                | CursorDirection.Down ->
                    layout width |> ignore
                    let row = cursorRow ()
                    let start = rows[row].start
                    let text = editor.Document.GetText()

                    let column =
                        DisplayWidth.GetStringWidth(text.Substring(start, editor.Cursor.Position.Value - start))

                    let target = row + (if direction = CursorDirection.Up then -1 else 1)
                    editor.SetCursorPosition(hit target column, extend)
                    true
                | _ -> false)
