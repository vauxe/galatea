namespace Galatea.Tui

open System
open Hex1b
open Hex1b.Input
open Hex1b.Surfaces
open Hex1b.Theming
open Hex1b.Widgets

module ConversationView =
    let private selected range (row: TranscriptRow) (cell: TranscriptCell) =
        match range with
        | None -> false
        | Some(indices: Map<string, int>, lo: TextPosition, hi: TextPosition) ->
            match indices.TryFind row.entryId, indices.TryFind lo.entryId, indices.TryFind hi.entryId with
            | Some rowIndex, Some li, Some hiIndex ->
                cell.sourceStart >= 0
                && rowIndex >= li
                && rowIndex <= hiIndex
                && (rowIndex > li || cell.sourceEnd > lo.offset)
                && (rowIndex < hiIndex || cell.sourceStart < hi.offset)
            | _ -> false

    let private draw (theme: Hex1bTheme) (state: TranscriptState) (surface: Surface) =
        state.Layout(surface.Width, surface.Height)
        let foreground = theme.Get(GlobalTheme.ForegroundColor)
        let selectedBackground = theme.Get(EditorTheme.SelectionBackgroundColor)
        let selectedForeground = theme.Get(EditorTheme.SelectionForegroundColor)
        let rows = state.VisibleRows

        let policies =
            state.Entries
            |> List.map (fun entry -> entry.id, TranscriptPresentation.statePolicy entry.state)
            |> Map.ofList

        let indices =
            state.Entries |> List.mapi (fun index entry -> entry.id, index) |> Map.ofList

        let range =
            state.Selection
            |> Option.bind (fun (a, b) ->
                if a = b then
                    None
                else
                    match indices.TryFind a.entryId, indices.TryFind b.entryId with
                    | Some ai, Some bi when ai < bi || (ai = bi && a.offset <= b.offset) -> Some(indices, a, b)
                    | Some _, Some _ -> Some(indices, b, a)
                    | _ -> None)

        for y = 0 to rows.Length - 1 do
            let row = rows[y]

            let attributes =
                match row.style with
                | Heading -> CellAttributes.Bold
                | DetailHeader when row.kind = TranscriptKind.Message -> CellAttributes.Bold
                | _ -> CellAttributes.None

            let rowColor =
                match row.style with
                | Heading when row.kind = TranscriptKind.Notice -> theme.Get TerminalTheme.accent
                | DetailHeader when policies[row.entryId].needsAttention -> theme.Get TerminalTheme.attention
                | DetailHeader when policies[row.entryId].active -> theme.Get TerminalTheme.accent
                | DetailHeader when row.kind <> TranscriptKind.Message -> theme.Get TerminalTheme.muted
                | Quote -> theme.Get TerminalTheme.muted
                | _ -> foreground

            let rowBackground =
                (if row.style = Code then
                     theme.Get TerminalTheme.surface
                 else
                     theme.Get(GlobalTheme.BackgroundColor))
                |> TerminalTheme.surfaceBackground

            surface.WriteText(0, y, String(' ', surface.Width), Nullable foreground, rowBackground, CellAttributes.None)
            |> ignore

            let mutable x = -(if row.horizontal then state.HorizontalOffset else 0)

            for cell in row.cells do
                if x >= 0 && x + cell.width <= surface.Width then
                    let cursor =
                        state.Cursor
                        |> Option.exists (fun pos -> pos.entryId = row.entryId && pos.offset = cell.sourceStart)

                    let isSelected = selected range row cell

                    let background =
                        if isSelected then
                            Nullable selectedBackground
                        else
                            rowBackground

                    let color = if isSelected then selectedForeground else rowColor

                    let style =
                        if cursor && not isSelected then
                            attributes ||| CellAttributes.Reverse
                        else
                            attributes

                    surface[x, y] <- SurfaceCells.Grapheme(cell.text, Nullable color, background, style, cell.width)

                    if cell.width = 2 then
                        surface[x + 1, y] <- SurfaceCells.Continuation

                x <- x + cell.width

            if
                row.sourceEnd >= 0
                && x >= 0
                && x < surface.Width
                && (state.Cursor
                    |> Option.exists (fun pos -> pos.entryId = row.entryId && pos.offset = row.sourceEnd))
            then
                surface[x, y] <- SurfaceCells.Grapheme(" ", Nullable rowColor, Nullable(), CellAttributes.Reverse, 1)

    /// The caller supplies clipboard behavior; this component only invokes it for
    /// a completed, nonempty mouse selection.
    let widget
        (state: TranscriptState)
        (onCopy: string -> unit)
        (onExpand: string -> unit)
        (onLoadEarlier: unit -> unit)
        (onAction: string -> unit)
        (onBlankClick: unit -> unit)
        (configureKeys: InputBindingsBuilder -> unit)
        : Hex1bWidget =
        let surface =
            SurfaceWidget(
                Func<SurfaceLayerContext, System.Collections.Generic.IEnumerable<SurfaceLayer>>(fun context ->
                    [| context.Layer(Action<Surface>(fun s -> draw context.Theme state s)) |])
            )

        let scroll amount =
            state.Scroll amount

            if amount < 0 && state.AtStart then
                onLoadEarlier ()

        let expand id =
            state.Entries
            |> List.tryFind (fun entry -> entry.id = id)
            |> Option.iter (fun entry ->
                if entry.kind = Tool || entry.kind = Reasoning then
                    onExpand id)

        let configure (bindings: InputBindingsBuilder) =
            bindings.Mouse(MouseButton.ScrollUp).Action(Action(fun () -> scroll -3))
            |> ignore

            bindings.Mouse(MouseButton.ScrollDown).Action(Action(fun () -> state.Scroll 3))
            |> ignore

            bindings.Key(Hex1bKey.UpArrow).Action(Action(fun () -> state.MoveCursor(-1, false)))
            |> ignore

            bindings.Key(Hex1bKey.DownArrow).Action(Action(fun () -> state.MoveCursor(1, false)))
            |> ignore

            bindings.Shift().Key(Hex1bKey.UpArrow).Action(Action(fun () -> state.MoveCursor(-1, true)))
            |> ignore

            bindings.Shift().Key(Hex1bKey.DownArrow).Action(Action(fun () -> state.MoveCursor(1, true)))
            |> ignore

            bindings.Key(Hex1bKey.PageUp).Action(Action(fun () -> scroll -(max 1 state.VisibleRows.Length)))
            |> ignore

            bindings.Key(Hex1bKey.PageDown).Action(Action(fun () -> state.Scroll(max 1 state.VisibleRows.Length)))
            |> ignore

            bindings.Key(Hex1bKey.LeftArrow).Action(Action(fun () -> state.MoveHorizontal(-1, false)))
            |> ignore

            bindings.Key(Hex1bKey.RightArrow).Action(Action(fun () -> state.MoveHorizontal(1, false)))
            |> ignore

            bindings.Shift().Key(Hex1bKey.LeftArrow).Action(Action(fun () -> state.MoveHorizontal(-1, true)))
            |> ignore

            bindings.Shift().Key(Hex1bKey.RightArrow).Action(Action(fun () -> state.MoveHorizontal(1, true)))
            |> ignore

            bindings.Key(Hex1bKey.Spacebar).Action(Action(fun () -> state.ToggleKeyboardSelection()))
            |> ignore

            bindings.Key(Hex1bKey.Enter).Action(Action(fun () -> state.FocusedEntryId |> Option.iter expand))
            |> ignore

            bindings.Mouse(MouseButton.Right).Action(Action(fun () -> state.FocusedEntryId |> Option.iter onAction))
            |> ignore

            bindings
                .Ctrl()
                .Key(Hex1bKey.Home)
                .Action(
                    Action(fun () ->
                        state.MoveToStart()
                        onLoadEarlier ())
                )
            |> ignore

            bindings.Ctrl().Key(Hex1bKey.End).Action(Action(fun () -> state.MoveToEnd()))
            |> ignore

            bindings.Key(Hex1bKey.Escape).Action(Action(fun () -> state.ClearSelection()))
            |> ignore

            bindings
                .Mouse(MouseButton.Left)
                .DoubleClick()
                .Action(
                    Action<InputBindingActionContext>(fun ctx ->
                        match ctx.FocusedNode with
                        | null -> ()
                        | node ->
                            state.HitTest(ctx.MouseX - node.Bounds.X, ctx.MouseY - node.Bounds.Y)
                            |> function
                                | None -> onBlankClick ()
                                | Some pos ->
                                    state.SelectWord pos
                                    let value = state.SelectedText

                                    if value <> "" then onCopy value else state.ClearSelection())
                )
            |> ignore

            bindings
                .Drag(MouseButton.Left)
                .Action(
                    Func<int, int, DragHandler>(fun x y ->
                        match state.HitTest(x, y) with
                        | None -> DragHandler()
                        | Some position ->
                            state.BeginSelection position

                            DragHandler(
                                Action<InputBindingActionContext, int, int>(fun ctx dx dy ->
                                    let targetY = y + dy

                                    if targetY < 0 then
                                        scroll -1
                                    elif targetY >= state.VisibleRows.Length then
                                        state.Scroll 1

                                    let targetX = x + dx

                                    if targetX < 0 then
                                        state.ScrollHorizontal -1
                                    else
                                        match ctx.FocusedNode with
                                        | null -> ()
                                        | node when targetX >= node.Bounds.Width -> state.ScrollHorizontal 1
                                        | _ -> ()

                                    let hit = if dx > 0 then state.HitTestAfter else state.HitTest

                                    hit (x + dx, max 0 (min (state.VisibleRows.Length - 1) targetY))
                                    |> Option.iter state.ExtendSelection),
                                Action<InputBindingActionContext>(fun _ ->
                                    let value = state.SelectedText

                                    if value <> "" then onCopy value else state.ClearSelection())
                            ))
                )
            |> ignore

            configureKeys bindings

        InteractableWidget(Func<InteractableContext, Hex1bWidget>(fun _ -> surface :> Hex1bWidget))
            .OnClick(
                Action<Hex1b.Events.InteractableClickedEventArgs>(fun args ->
                    let x = args.Context.MouseX - args.Node.Bounds.X
                    let y = args.Context.MouseY - args.Node.Bounds.Y

                    if x >= 0 && y >= 0 then
                        match state.HitTest(x, y) with
                        | None -> onBlankClick ()
                        | Some pos ->
                            state.SetCursor pos

                            if x <= 2 then
                                expand pos.entryId)
            )
            .InputBindings(Action<InputBindingsBuilder>(configure))
        :> Hex1bWidget
