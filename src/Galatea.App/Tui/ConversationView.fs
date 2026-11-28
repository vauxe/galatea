namespace Galatea.Tui

open Galatea.Protocol

open System
open Galatea.Terminal

module ConversationView =
    let private copyCodeLabel = "[Copy]"

    let private workspaceName (workspace: string) =
        let trimmed = workspace.TrimEnd('/', '\\')

        if String.IsNullOrWhiteSpace trimmed then
            workspace
        else
            match System.IO.Path.GetFileName trimmed with
            | null
            | "" -> trimmed
            | name -> name


    let private landingHero (palette: TerminalPalette) (snapshot: ClientSnapshot) focusable =
        let view = ClientState.conversation snapshot

        let inherited = ClientState.draft snapshot view.workdir
        let model = view.model |> Option.orElse inherited.model
        let effort = view.effort |> Option.orElse inherited.effort

        let lines =
            [ "◇ Galatea", palette.Accent
              DisplayText.sanitize true None (workspaceName view.workdir)
              + (ClientState.gitBranch snapshot
                 |> Option.map (fun branch -> " · ⌥ " + branch)
                 |> Option.defaultValue ""),
              palette.Muted
              match model with
              | Some model ->
                  model
                  + (effort |> Option.map (fun effort -> " · " + effort) |> Option.defaultValue "")
                  + " · "
                  + (ClientState.permissionMode None snapshot).key,
                  palette.Foreground
              | None when ClientState.modelUnconfigured snapshot ->
                  "No model configured. …standing by.", palette.Attention
                  "Press Enter or /setup (or edit ~/.galatea/config.json).", palette.Muted
              | None ->
                  (if snapshot.connected then
                       "Loading model settings…"
                   else
                       "Offline · reconnect to load settings"),
                  palette.Muted
              "/ commands · @ files · ! shell · ? shortcuts", palette.Muted ]

        Ui.canvas
            { Focusable = focusable
              Measure = fun _ -> lines.Length
              Draw =
                fun painter ->
                    let x =
                        if painter.Width >= 60 then
                            max 2 ((painter.Width - 64) / 2)
                        else
                            1

                    let y = max 0 ((painter.Height - lines.Length) / 2)

                    for index, (line, color) in List.indexed lines do
                        painter.Write(x, y + index, DisplayText.sanitize true None line, TerminalTheme.foreground color)
                        |> ignore }

    let internal landing palette snapshot showHero setupEnterEligible onBlankClick =
        let focusable = not setupEnterEligible

        if showHero then
            landingHero palette snapshot focusable
        else
            Ui.canvas
                { Focusable = focusable
                  Measure = fun _ -> 0
                  Draw = fun _ -> () }
        |> Ui.key "conversation"
        |> Ui.bind (fun bindings -> bindings.Click <- Some(fun _ -> onBlankClick ()))
        |> Ui.inRegion FocusRegion.Conversation
        |> Ui.fill

    let private selected
        (ranges: ((string * TranscriptRegion) * (int * int)) list)
        (row: TranscriptRow)
        (cell: TranscriptCell)
        =
        let region =
            if row.style = DetailHeader then
                TranscriptRegion.Summary
            else
                TranscriptRegion.Body

        ranges
        |> List.exists (fun ((id, selectedRegion), (start, finish)) ->
            id = row.entryId
            && selectedRegion = region
            && cell.sourceStart >= 0
            && cell.sourceEnd > start
            && cell.sourceStart < finish)

    /// The text color of a code or diff token, or None for the row color.
    let private tokenColor (palette: TerminalPalette) token =
        match token with
        | Plain -> None
        | Keyword -> Some palette.Keyword
        | Literal -> Some palette.Literal
        | Comment -> Some palette.Comment
        | Number -> Some palette.Number
        | TypeName -> Some palette.TypeName
        | Function -> Some palette.Function
        | Added -> Some palette.Added
        | Removed -> Some palette.Removed
        | Hunk -> Some palette.Hunk
        | Meta -> Some palette.Muted

    let private alertColor (palette: TerminalPalette) =
        function
        | AlertKind.Note -> palette.Accent
        | AlertKind.Tip -> palette.Added
        | AlertKind.Important -> palette.SecondaryAccent
        | AlertKind.Warning -> palette.Attention
        | AlertKind.Caution -> palette.Error

    /// How a cell is drawn from its row style and its own emphasis and token.
    let private cellStyle (palette: TerminalPalette) promoteStrong muted (row: Style) (cell: TranscriptCell) =
        let has flag = cell.emphasis.HasFlag flag

        let attributes =
            row.Attributes
            ||| (if has InlineStyle.Strong then
                     TextAttributes.Bold
                 else
                     TextAttributes.None)
            ||| (if has InlineStyle.Emphasis || cell.token = Comment then
                     TextAttributes.Italic
                 else
                     TextAttributes.None)
            ||| (if has InlineStyle.Strike then
                     TextAttributes.Strikethrough
                 else
                     TextAttributes.None)
            ||| (if has InlineStyle.Link then
                     TextAttributes.Underline
                 else
                     TextAttributes.None)
            ||| (if cell.token = Meta then
                     TextAttributes.Bold
                 else
                     TextAttributes.None)

        let foreground =
            if has InlineStyle.Math then
                if
                    not muted
                    && row.Foreground = palette.Foreground
                    && palette.TypeName <> Color.Default
                then
                    palette.TypeName
                else
                    row.Foreground
            elif not muted && has InlineStyle.TaskUnchecked then
                palette.Muted
            elif not muted && has InlineStyle.TaskChecked then
                palette.Added
            elif has InlineStyle.Link then
                palette.Link
            else
                tokenColor palette cell.token
                |> Option.defaultValue (
                    if
                        has InlineStyle.Code
                        && row.Foreground = palette.Foreground
                        && palette.Accent <> Color.Default
                    then
                        palette.Accent
                    elif promoteStrong && has InlineStyle.Strong && row.Foreground = palette.Foreground then
                        palette.Accent
                    else
                        row.Foreground
                )

        // Inline code reads as a chip on the code surface.
        let background =
            if has InlineStyle.Code then
                palette.Surface
            else
                row.Background

        let link =
            if
                cell.link.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                || cell.link.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            then
                cell.link
            else
                ""

        { row with
            Foreground = foreground
            Background = background
            Attributes = attributes
            Link = link }

    let private drawSigil (palette: TerminalPalette) (workspace: string) (painter: Painter) =
        let mark = "◇ Galatea"

        let folder = workspaceName workspace

        let hints = "/ commands · @ reference · ! shell"

        let textLines =
            [ yield mark, (Style.foreground palette.Accent |> Style.withAttributes TextAttributes.Bold), false
              if folder <> "" then
                  yield folder, Style.foreground palette.Muted, false
              if painter.Width >= 24 then
                  let ruleLen = min 32 (max 12 (painter.Width / 3))
                  yield String.replicate ruleLen "─", Style.foreground palette.Hairline, true
              if painter.Width >= 48 then
                  yield hints, Style.foreground palette.Muted, false ]

        let startY = max 0 ((painter.Height - textLines.Length) / 2)

        for index = 0 to textLines.Length - 1 do
            let text, style, decoration = textLines[index]
            let y = startY + index

            if y >= 0 && y < painter.Height then
                let measured = TextWidth.measure text
                let x = max 0 ((painter.Width - measured) / 2)
                painter.Write(x, y, text, style, noSelect = decoration) |> ignore

    let internal transcriptHeight hasTip height (reader: TranscriptState) =
        if hasTip && reader.Follow && not reader.Entries.IsEmpty && height > 1 then
            height - 1
        else
            height

    let private draw
        (palette: TerminalPalette)
        (emptySigil: string option)
        (spineTip: Span list option)
        (rewindScrub: (string * Set<string>) option)
        (state: TranscriptState)
        (painter: Painter)
        =
        let hasActiveTip =
            spineTip |> Option.exists (fun spans -> not spans.IsEmpty && state.Follow)

        let rows = state.VisibleRows

        match emptySigil with
        | Some sigil when state.Entries.IsEmpty && painter.Height >= 4 && painter.Width >= 20 ->
            drawSigil palette sigil painter
        | _ -> ()

        let cursorPosition = state.Cursor

        let ranges = state.SelectionRegionRanges

        for y = 0 to rows.Length - 1 do
            let row = rows[y]

            let entry = state.Entry row.entryId
            let entryState = entry |> Option.map _.state |> Option.defaultValue ItemState.None

            let secondary =
                row.kind = TranscriptKind.Tool || row.kind = TranscriptKind.Reasoning

            let statusRange =
                if secondary && row.style = DetailHeader then
                    entry |> Option.bind TranscriptSummaryLayout.summaryStatusRange
                else
                    None

            let policy = TranscriptPresentation.statePolicy entryState
            let failed = entryState = ItemState.Failed || entryState = ItemState.Refused

            let isRewindTarget =
                rewindScrub |> Option.exists (fun (targetId, _) -> targetId = row.entryId)

            let isRewindGhosted =
                rewindScrub |> Option.exists (fun (_, ghosted) -> ghosted.Contains row.entryId)

            let baseAttributes =
                match row.style with
                | Heading
                | Subheading
                | AlertHeader _
                | TableHeader -> TextAttributes.Bold
                | CodeHeader -> TextAttributes.Italic
                | DetailHeader when not secondary -> TextAttributes.Bold
                | _ when row.kind = UserMessage && row.style <> DetailHeader -> TextAttributes.Bold
                | _ when row.kind = Reasoning && row.style <> DetailHeader -> TextAttributes.Italic
                | _ -> TextAttributes.None

            let attributes =
                if isRewindGhosted then
                    baseAttributes ||| TextAttributes.Dim
                else
                    baseAttributes

            let rowColor =
                if isRewindGhosted then
                    palette.Muted
                else
                    match row.style with
                    | Heading when row.kind = TranscriptKind.Notice && failed -> palette.Error
                    | Heading when row.kind = TranscriptKind.Notice && policy.needsAttention -> palette.Attention
                    | Heading when row.kind = TranscriptKind.Notice -> palette.Accent
                    | Heading when row.kind <> TranscriptKind.Reasoning -> palette.Accent
                    | Subheading when row.kind <> TranscriptKind.Reasoning && palette.Function <> Color.Default ->
                        palette.Function
                    | Subheading -> palette.Foreground
                    | AlertHeader kind when row.kind <> Reasoning && row.kind <> Compacted -> alertColor palette kind
                    | TableHeader -> palette.Accent
                    | Rule
                    | TableDivider -> palette.Hairline
                    | CodeHeader -> palette.Muted
                    | DetailHeader when row.kind = TranscriptKind.Compacted -> palette.Muted
                    | DetailHeader when not secondary && failed -> palette.Error
                    | DetailHeader when not secondary && policy.needsAttention -> palette.Attention
                    | DetailHeader when not secondary && policy.active -> palette.Accent
                    | _ when row.kind = TranscriptKind.Reasoning || row.kind = TranscriptKind.Compacted -> palette.Muted
                    | Math when palette.TypeName <> Color.Default -> palette.TypeName
                    | Omission
                    | Quote -> palette.Muted
                    | _ -> palette.Foreground

            // Added and removed diff lines tint their whole row; user messages stay
            // cleanly on the canvas with a left modulation accent bar unless targeted by Rewind.
            let rowBackground =
                if isRewindTarget && row.DisplayWidth > 0 then
                    palette.Surface
                else
                    match row.style, row.FirstToken with
                    | CodeHeader, _ -> palette.RecessedWell
                    | Code, Some Added -> palette.AddedBackground
                    | Code, Some Removed -> palette.RemovedBackground
                    | Code, _ -> palette.RecessedWell
                    | TableHeader, _ -> palette.Surface
                    | _ -> palette.Background

            let rowStyle =
                { Style.Default with
                    Foreground = rowColor
                    Background = rowBackground
                    Attributes = attributes }

            painter.Fill(
                0,
                y,
                painter.Width,
                1,
                { rowStyle with
                    Attributes = TextAttributes.None }
            )

            let left = if row.horizontal then state.HorizontalOffset else 0

            let mutable index = row.FirstVisibleCell left
            let right = left + painter.Width

            while index < row.cells.Length && row.CellColumn(index + 1) <= right do
                let cell = row.cells[index]
                let x = row.CellColumn(index) - left
                index <- index + 1

                if x >= 0 && x + cell.width <= painter.Width then
                    let cursor =
                        match cursorPosition with
                        | Some(TranscriptPosition.Text pos) ->
                            row.style <> DetailHeader
                            && pos.entryId = row.entryId
                            && pos.offset = cell.sourceStart
                        | Some(TranscriptPosition.Summary pos) ->
                            row.style = DetailHeader
                            && pos.entryId = row.entryId
                            && pos.offset = cell.sourceStart
                        | None -> false

                    let isSelected = not ranges.IsEmpty && selected ranges row cell

                    let promoteStrong =
                        not failed
                        && not policy.needsAttention
                        && row.kind <> Reasoning
                        && (match row.style with
                            | AlertBody _ -> false
                            | _ -> true)

                    let drawn =
                        let muted = isRewindGhosted || row.kind = Reasoning || row.kind = Compacted
                        let normal = cellStyle palette promoteStrong muted rowStyle cell

                        let normal =
                            match row.style with
                            | AlertHeader kind
                            | AlertBody kind when
                                cell.sourceStart < 0
                                && (cell.text = "▎" || (index >= 2 && row.cells[index - 2].text = "▎"))
                                ->
                                { normal with
                                    Foreground = if muted then palette.Muted else alertColor palette kind }
                            | _ when
                                row.kind = Reasoning
                                && cell.token = Plain
                                && cell.link = ""
                                && cell.sourceStart >= 0
                                ->
                                { normal with
                                    Foreground = palette.Muted }
                            | DetailHeader when row.kind = Message && cell.sourceStart < 0 ->
                                { normal with
                                    Foreground = palette.SecondaryAccent }
                            | DetailHeader when row.kind = Compacted && cell.sourceStart < 0 ->
                                { normal with
                                    Foreground =
                                        if cell.text = "✦" || cell.text = "*" then
                                            palette.Accent
                                        else
                                            palette.Hairline }
                            | _ when row.kind = UserMessage && cell.sourceStart < 0 ->
                                { normal with
                                    Foreground =
                                        if isRewindGhosted then
                                            palette.Muted
                                        else
                                            palette.SecondaryAccent }
                            | Quote when cell.sourceStart < 0 && x < 6 ->
                                { normal with
                                    Foreground = palette.Accent }
                            | DetailHeader when secondary && cell.sourceStart < 0 && x < 3 ->
                                { normal with
                                    Foreground =
                                        if failed then palette.Error
                                        elif policy.needsAttention then palette.Attention
                                        elif policy.active then palette.Accent
                                        else palette.Hairline }
                            | _ when secondary && cell.sourceStart < 0 ->
                                { normal with
                                    Foreground = palette.Hairline }
                            | _ -> normal

                        if
                            match statusRange with
                            | Some(start, finish) -> cell.sourceStart >= start && cell.sourceEnd <= finish
                            | None -> false
                        then
                            { normal with
                                Foreground =
                                    if failed then palette.Error
                                    elif policy.needsAttention then palette.Attention
                                    elif policy.active then palette.Accent
                                    else normal.Foreground
                                Attributes = normal.Attributes ||| TextAttributes.Bold }
                        else
                            normal

                    let style =
                        if isSelected then
                            TerminalTheme.selectionStyle palette drawn
                        elif cursor then
                            { drawn with
                                Attributes = drawn.Attributes ||| TextAttributes.Reverse }
                        else
                            drawn

                    painter.PlaceCell(
                        x,
                        y,
                        { Cell.space style with
                            Text = cell.text
                            Width = cell.width
                            NoSelect = row.style = Rule || row.style = TableDivider }
                    )

            if
                row.style = CodeHeader
                && painter.Width >= 12
                && state.CodeHeaderSource(y).IsSome
            then
                painter.Write(
                    painter.Width - copyCodeLabel.Length,
                    y,
                    copyCodeLabel,
                    { rowStyle with
                        Foreground = palette.Accent }
                )
                |> ignore

            let x = row.DisplayWidth - left

            if
                row.sourceEnd >= 0
                && x >= 0
                && x < painter.Width
                && (cursorPosition
                    |> Option.exists (function
                        | TranscriptPosition.Text pos -> pos.entryId = row.entryId && pos.offset = row.sourceEnd
                        | TranscriptPosition.Summary _ -> false))
            then
                painter.Write(
                    x,
                    y,
                    " ",
                    { Style.Default with
                        Foreground = rowColor
                        Background = rowBackground
                        Attributes = TextAttributes.Reverse }
                )
                |> ignore

        match spineTip with
        | Some spans when hasActiveTip && painter.Height > 0 ->
            let tipY = min (painter.Height - 1) rows.Length

            painter.Fill(
                0,
                tipY,
                painter.Width,
                1,
                { Style.Default with
                    Background = palette.Background }
            )

            let mutable tipX = 0

            for part in spans do
                if tipX < painter.Width then
                    tipX <- painter.Write(tipX, tipY, part.Text, part.Style)
        | _ -> ()

    let private configureReadingKeys
        (state: unit -> TranscriptState)
        onChange
        expand
        onLoadEarlier
        (bindings: Bindings)
        =
        let change action = onChange (action (state ()))

        let scroll amount =
            let next = (state ()).Scroll amount
            onChange next

            if amount < 0 && next.AtStart then
                onLoadEarlier ()

        let key k action = bindings.Bind(KeyPress.Of k, action)

        let shifted k action =
            bindings.Bind(KeyPress.Of(k, Modifiers.Shift), action)

        bindings.Wheel <- Some(fun delta _ -> scroll delta)
        key Key.Up (fun () -> change (fun value -> value.MoveCursor(-1, false)))
        key Key.Down (fun () -> change (fun value -> value.MoveCursor(1, false)))
        shifted Key.Up (fun () -> change (fun value -> value.MoveCursor(-1, true)))
        shifted Key.Down (fun () -> change (fun value -> value.MoveCursor(1, true)))
        key Key.PageUp (fun () -> scroll -(max 1 (state ()).VisibleRows.Length))
        key Key.PageDown (fun () -> scroll (max 1 (state ()).VisibleRows.Length))
        key Key.End (fun () -> change _.JumpToLatest())
        key Key.Left (fun () -> change (fun value -> value.MoveHorizontal(-1, false)))
        key Key.Right (fun () -> change (fun value -> value.MoveHorizontal(1, false)))
        shifted Key.Left (fun () -> change (fun value -> value.MoveHorizontal(-1, true)))
        shifted Key.Right (fun () -> change (fun value -> value.MoveHorizontal(1, true)))
        key Key.Space (fun () -> change _.ToggleKeyboardSelection())
        key Key.Enter (fun () -> (state ()).FocusedEntryId |> Option.iter expand)

        bindings.Bind(
            KeyPress.Of(Key.Home, Modifiers.Ctrl),
            fun () ->
                change _.MoveToStart()
                onLoadEarlier ()
        )

        bindings.Bind(KeyPress.Of(Key.End, Modifiers.Ctrl), fun () -> change _.MoveToEnd())
        key Key.Escape (fun () -> change _.ClearSelection())


    let private configurePointer
        (displayed: unit -> TranscriptState)
        (current: int -> int -> TranscriptState)
        onChange
        onCopy
        expand
        onLoadEarlier
        onLink
        onBlankClick
        (bindings: Bindings)
        =
        let mutable completedLink: (int * int * string * TranscriptPosition) option = None

        let state () =
            current bindings.Bounds.Width bindings.Bounds.Height

        let sourceStillAt (column: int) (row: int) (position: TranscriptPosition) =
            let before =
                (displayed ()).Entries
                |> List.tryFind (fun entry -> entry.id = position.EntryId)

            let after =
                (state ()).Entries |> List.tryFind (fun entry -> entry.id = position.EntryId)

            match before, after with
            | Some original, Some latest when
                original.kind = latest.kind
                && (match position with
                    | TranscriptPosition.Text _ -> original.text = latest.text
                    | TranscriptPosition.Summary _ -> original.label = latest.label && original.state = latest.state)
                ->
                (state ()).HitTest(column, row) = Some position
            | _ -> false

        let change action = onChange (action (state ()))

        let finishSelection () =
            let next = state ()

            let selected = next.SelectedText

            if selected <> "" then
                onCopy selected
            elif selected = "" then
                onChange (next.ClearSelection())

        bindings.DoubleClick <-
            Some(fun args ->
                completedLink <- None

                match (displayed ()).HitTest(args.LocalColumn, args.LocalRow) with
                | None when
                    (state ()).HitTest(args.LocalColumn, args.LocalRow).IsNone
                    && (displayed ()).HitDisclosure(args.LocalColumn, args.LocalRow).IsNone
                    ->
                    onBlankClick ()
                | Some position when sourceStillAt args.LocalColumn args.LocalRow position ->
                    change (fun value -> value.SelectWordAt position)
                    finishSelection ()
                | _ -> ())

        let codeCopyHit (args: MouseArgs) (reader: TranscriptState) =
            if
                args.Bounds.Width >= 12
                && args.LocalColumn >= args.Bounds.Width - copyCodeLabel.Length
                && args.LocalRow >= 0
            then
                reader.CodeHeaderSource(args.LocalRow)
            else
                None

        bindings.AcceptClick <-
            fun args ->
                let shown = displayed ()

                match codeCopyHit args shown with
                | Some source ->
                    let live = state ()

                    codeCopyHit args live = Some source
                    && shown.Entry source.entryId = live.Entry source.entryId
                | None ->
                    let column, row = args.LocalColumn, args.LocalRow

                    shown.HitDisclosure(column, row)
                    |> Option.forall (fun id -> (state ()).HitDisclosure(column, row) = Some id)

        bindings.Click <-
            Some(fun args ->
                let link =
                    completedLink
                    |> Option.filter (fun (column, row, _, position) ->
                        column = args.LocalColumn
                        && row = args.LocalRow
                        && sourceStillAt column row position)
                    |> Option.map (fun (_, _, target, _) -> target)

                completedLink <- None

                let shown = displayed ()
                let live = state ()
                let column, row = args.LocalColumn, args.LocalRow

                match link, codeCopyHit args shown with
                | Some target, _ -> onLink target
                | None, Some _ -> shown.CopyCodeAtHeader(row) |> Option.iter onCopy
                | None, None when column >= 0 && row >= 0 ->
                    match shown.HitDisclosure(column, row) with
                    | Some id -> expand id
                    | None ->
                        match shown.HitTest(column, row) with
                        | None when live.HitTest(column, row).IsNone -> onBlankClick ()
                        | Some position when sourceStillAt column row position ->
                            change (fun value -> value.SetCursor position)
                        | _ -> ()
                | _ -> ())

        bindings.Drag <-
            Some(fun start ->
                completedLink <- None

                let pressed =
                    (displayed ()).HitTest(start.LocalColumn, start.LocalRow)
                    |> Option.filter (sourceStillAt start.LocalColumn start.LocalRow)

                let mutable pressedLink =
                    pressed
                    |> Option.bind (fun position ->
                        (displayed ()).LinkAt(start.LocalColumn, start.LocalRow)
                        |> Option.map (fun target -> start.LocalColumn, start.LocalRow, target, position))

                match pressed with
                | None -> None
                | Some position ->
                    change (fun value -> value.BeginSelectionAt position)

                    let mutable last = struct (start.Column, start.Row)

                    let move (moved: MouseArgs) =
                        last <- struct (moved.Column, moved.Row)
                        pressedLink <- None
                        let initial = current moved.Bounds.Width moved.Bounds.Height

                        let vertical =
                            if moved.LocalRow < 0 then -1
                            elif moved.LocalRow >= initial.VisibleRows.Length then 1
                            else 0

                        let next = if vertical = 0 then initial else initial.Scroll vertical

                        let horizontal =
                            if moved.LocalColumn < 0 then -1
                            elif moved.LocalColumn >= moved.Bounds.Width then 1
                            else 0

                        let next =
                            if horizontal = 0 then
                                next
                            else
                                next.ScrollHorizontal horizontal

                        let line = max 0 (min (next.VisibleRows.Length - 1) moved.LocalRow)

                        let hit =
                            next.HitTest(moved.LocalColumn, line)
                            |> Option.bind (fun endpoint ->
                                let origin = position
                                let target = endpoint

                                let forward =
                                    if target.EntryId = origin.EntryId then
                                        let key value =
                                            match value with
                                            | TranscriptPosition.Summary pos -> 0, pos.offset
                                            | TranscriptPosition.Text pos -> 1, pos.offset

                                        key target > key origin
                                        || (key target = key origin && moved.LocalColumn > start.LocalColumn)
                                    else
                                        let index id =
                                            next.Entries |> List.tryFindIndex (fun entry -> entry.id = id)

                                        match index origin.EntryId, index target.EntryId with
                                        | Some first, Some last -> last > first
                                        | _ -> false

                                if forward then
                                    next.HitTestAfter(moved.LocalColumn, line)
                                else
                                    Some endpoint)

                        let next =
                            hit
                            |> Option.map (fun position -> next.ExtendSelectionAt position)
                            |> Option.defaultValue next

                        onChange next

                        if vertical < 0 && next.AtStart then
                            onLoadEarlier ()

                    Some
                        { Move = move
                          Finish =
                            fun released ->
                                if last <> struct (released.Column, released.Row) then
                                    move released

                                completedLink <-
                                    pressedLink
                                    |> Option.filter (fun (column, row, target, position) ->
                                        column = released.LocalColumn
                                        && row = released.LocalRow
                                        && sourceStillAt column row position
                                        && (state ()).LinkAt(column, row) = Some target)

                                pressedLink <- None
                                finishSelection () })


    /// A focusable reading surface for a transcript with optional zero-state sigil and active spine tip.
    let private readingElement
        (key: string)
        (palette: TerminalPalette)
        (snapshot: TranscriptState)
        (current: unit -> TranscriptState)
        (onChange: TranscriptState -> unit)
        (onCopy: string -> unit)
        (onExpand: string -> unit)
        (onLoadEarlier: unit -> unit)
        (onLink: string -> unit)
        (onBlankClick: unit -> unit)
        (configureKeys: Bindings -> unit)
        (emptySigil: string option)
        (spineTip: Span list option)
        (rewindScrub: (string * Set<string>) option)
        : Element =
        let expand id =
            (current ()).Entries
            |> List.tryFind (fun entry -> entry.id = id)
            |> Option.iter (fun entry ->
                if
                    entry.kind = Tool
                    || entry.kind = Reasoning
                    || entry.kind = Shell
                    || entry.kind = Compacted
                then
                    onExpand id)

        let hasTip = spineTip |> Option.exists (fun spans -> not spans.IsEmpty)

        let layout (reader: TranscriptState) width height =
            reader.Layout(width, transcriptHeight hasTip height reader)

        let live width height = layout (current ()) width height

        let configure (bindings: Bindings) =
            let state () =
                live bindings.Bounds.Width bindings.Bounds.Height

            configureReadingKeys state onChange expand onLoadEarlier bindings
            configureKeys bindings

        let pointer displayed =
            configurePointer (fun () -> displayed) live onChange onCopy expand onLoadEarlier onLink onBlankClick

        Ui.canvas
            { Draw =
                fun painter ->
                    let reader = layout snapshot painter.Width painter.Height
                    draw palette emptySigil spineTip rewindScrub reader painter
              Measure = fun _ -> 0
              Focusable = true }
        |> Ui.key key
        |> Ui.bind configure
        |> Ui.prepareCanvas (fun bounds ->
            let displayed = live bounds.Width bounds.Height
            (draw palette emptySigil spineTip rewindScrub displayed), pointer displayed)

    let elementWithChrome = readingElement

    let elementFromSnapshot
        (key: string)
        (palette: TerminalPalette)
        (snapshot: TranscriptState)
        (current: unit -> TranscriptState)
        (onChange: TranscriptState -> unit)
        (onCopy: string -> unit)
        (onExpand: string -> unit)
        (onLoadEarlier: unit -> unit)
        (onLink: string -> unit)
        (onBlankClick: unit -> unit)
        (configureKeys: Bindings -> unit)
        : Element =
        readingElement
            key
            palette
            snapshot
            current
            onChange
            onCopy
            onExpand
            onLoadEarlier
            onLink
            onBlankClick
            configureKeys
            None
            None
            None


    let element key palette current =
        elementFromSnapshot key palette (current ()) current
