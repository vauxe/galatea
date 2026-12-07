namespace Galatea.Tui

open System.Collections.Immutable
open Galatea.App.Common
open System
open System.Collections.Generic
open System.IO
open System.Text
open Galatea.Terminal
open Galatea.Protocol

[<RequireQualifiedAccess>]
type internal PanelTone =
    | Accent
    | SecondaryAccent
    | Muted
    | Attention
    | Error
    | Foreground
    | Styled of Style

type internal PanelValue = { text: string; tone: PanelTone }

[<RequireQualifiedAccess>]
type internal PanelRowText =
    | Plain of string
    | WithValue of label: string * value: PanelValue
    | Styled of (string * Color option) list

[<RequireQualifiedAccess>]
type internal PanelListRow<'item> =
    | Item of 'item
    | Heading of string
    | Divider

module internal ModelControls =
    let loadingModels target previous =
        let action = if previous then "Refreshing" else "Loading"
        action + " models from " + target + "…"

    let emptyCatalog target = "No models returned by " + target

    let effort palette key (label: string) value cycle =
        Ui.inlineButton (TerminalTheme.reasoningEffortStyle palette value) label (fun () -> cycle 1)
        |> Ui.key key
        |> Ui.bind (fun bindings ->
            bindings.Bind("Left", fun () -> cycle -1)
            bindings.Bind("Right", fun () -> cycle 1))

module internal PanelWidgets =
    let entryKey (panel: ClientPanel) field =
        panel.ControlKey(PanelKeys.entry panel.name field)

    let buttonKey (panel: ClientPanel) control =
        panel.ControlKey(PanelKeys.button panel.name control)

    let safeDisplay = DisplayText.sanitize true (Some '�')

    let styledLabel parts =
        let mutable offset = 0

        let spans =
            [
                for text, color in parts do
                    let text = safeDisplay text
                    let start = offset
                    offset <- offset + text.Length

                    yield
                        text,
                        (color
                         |> Option.map (fun color ->
                             start, text.Length, ListRangeStyle.Styled(TerminalTheme.foreground color))
                         |> Option.filter (fun (_, length, _) -> length > 0))
            ]

        spans |> List.map fst |> String.concat "", spans |> List.choose snd

    let renderDispatchMany (frame: PanelRenderFrame) commands =
        let dispatch = frame.dispatch
        dispatch (ClientAction.PanelGesture(frame.panel.scope, commands))

    let renderDispatch (frame: PanelRenderFrame) action =
        let dispatchMany = renderDispatchMany frame

        dispatchMany [ action ]

    let send (frame: PanelRenderFrame) message =
        frame.dispatch (ClientAction.PanelMessage(frame.panel.scope, message))

    let panelValue tone text = { text = text; tone = tone }
    let emphasized = panelValue PanelTone.Accent
    let subdued = panelValue PanelTone.Muted
    let attention = panelValue PanelTone.Attention
    let plain = panelValue PanelTone.Foreground

    let optionalValue fallback =
        Option.map emphasized >> Option.defaultValue fallback

    let private listTone =
        function
        | PanelTone.Styled style -> ListValueTone.Styled style
        | PanelTone.SecondaryAccent -> ListValueTone.SecondaryAccent
        | PanelTone.Muted -> ListValueTone.Muted
        | PanelTone.Attention
        | PanelTone.Error -> ListValueTone.Attention
        | PanelTone.Accent
        | PanelTone.Foreground -> ListValueTone.Accent

    let menuLabelWidth width labels =
        labels
        |> Seq.fold (fun widest label -> max widest (TextWidth.measure (safeDisplay label) + 2)) 1
        |> min (min 36 (max 1 ((width - 2) / 2)))

    let menuValueWidth width labelWidth = max 1 (width - 2 - labelWidth)

    let formatMenuRow width labelWidth label value =
        let label = ClientChrome.abbreviate (max 1 (labelWidth - 2)) (safeDisplay label)

        let text =
            ClientChrome.abbreviate (menuValueWidth width labelWidth) (safeDisplay value.text)

        let gap = max 0 (labelWidth - TextWidth.measure label)
        label + String.replicate gap " " + text, Some(label.Length + gap, listTone value.tone)

    let renderConfigurePanelEditor (frame: PanelRenderFrame) editor onChange (bindings: Bindings) =
        let stepBack () =
            renderDispatch frame ClientAction.Escape

        TerminalKeys.configureEditing
            editor
            onChange
            stepBack
            (fun () -> onChange (editor.DeleteForward()))
            stepBack
            bindings

        TerminalKeys.configurePointerCopy (ClientAction.Copy >> renderDispatch frame) bindings

    let renderChangePage (frame: PanelRenderFrame) action =
        let dispatch = renderDispatch frame
        dispatch (ClientAction.UpdatePanel(action))

    let text value = Ui.text (safeDisplay value)

    let note palette value =
        Ui.spans Wrap [ [ TerminalTheme.secondary palette (safeDisplay value) ] ]

    let attentionNote (palette: TerminalPalette) value =
        Ui.spans Wrap [ [ Ui.span (safeDisplay value) (TerminalTheme.foreground palette.Attention) ] ]

    let mutedNote (frame: PanelRenderFrame) = note frame.palette

    let renderButton (frame: PanelRenderFrame) control label action =
        Ui.button (safeDisplay label) action
        |> Ui.key (buttonKey frame.panel control)
        |> Ui.bind TerminalKeys.configureControl

    let buttons values = Ui.flow values

    let renderActions (frame: PanelRenderFrame) controls =
        { PanelContent.empty with
            footer = [ buttons controls |> Ui.key (frame.panel.ControlKey "actions") ]
        }

    let renderFilterRule (frame: PanelRenderFrame) field hint rule =
        let control =
            ClientChrome.hintControl
                frame.palette
                (frame.panel.ControlKey(frame.panel.name.key + ":filter-hint"))
                hint
                (fun () -> renderDispatch frame (ClientAction.FocusPanelFilter field))

        let width = frame.width - UiMeasure.width control
        Ui.horizontal [ rule width |> Ui.fillWidth; control ] |> Ui.fixedHeight 1

    let renderEditorRowWith
        compact
        (frame: PanelRenderFrame)
        (onAccept: (unit -> unit) option)
        key
        isSearchLike
        (displayLabel: string)
        (placeholder: string)
        editor
        onChange
        configure
        =
        let width = frame.width
        let palette = frame.palette
        let configurePanelEditor = renderConfigurePanelEditor frame
        let cleanLabel = (safeDisplay displayLabel).TrimEnd(':')

        let placeholder =
            if placeholder <> "" then placeholder
            elif isSearchLike then "Type to filter…"
            else ""

        let innerPrompt =
            if compact then "▸ "
            elif isSearchLike then " ⌕ "
            else " ▸ "

        let editorElement =
            Ui.editor
                {
                    Editor = editor
                    OnChange = onChange
                    Prompt = innerPrompt
                    PromptStyle = TerminalTheme.foreground palette.Accent
                    ShowPlaceholderWhenFocused = false
                    Placeholder = safeDisplay placeholder
                    Wrap = false
                    Multiline = false
                    MinimumRows = 1
                    MaximumRows = 1
                }
            |> Ui.key key
            |> Ui.fixedHeight 1
            |> Ui.bind (fun bindings ->
                configurePanelEditor editor onChange bindings

                onAccept
                |> Option.iter (fun accept -> TerminalKeys.configureEditorAccept accept bindings)

                bindings.Bind(KeyPress.Of Key.Up, fun () -> bindings.Focus.FocusVertical -1)
                bindings.Bind(KeyPress.Of Key.Down, fun () -> bindings.Focus.FocusVertical 1)
                configure bindings)

        let labelWidth =
            if compact then min 28 (max 14 (width / 3))
            elif width < 40 then max 1 (width / 3)
            else min 28 (max 24 (width / 3))

        Ui.horizontal
            [
                Ui.spans Clip [ [ TerminalTheme.fieldLabelSpan palette cleanLabel ] ]
                |> Ui.fixedWidth labelWidth
                editorElement |> TerminalTheme.inputWell palette |> Ui.fillWidth
            ]
        |> Ui.fixedHeight 1

    let renderPanelEntry compact (frame: PanelRenderFrame) label field value onAccept =
        let editor = ClientEditors.pageEditor frame.panel field value
        let change = renderChangePage frame

        renderEditorRowWith
            compact
            frame
            onAccept
            (entryKey frame.panel field)
            field.searchLike
            label
            ""
            editor
            (fun next -> change (PanelAction.SetField(field, next)))
            ignore

    let renderMultilineEditor (frame: PanelRenderFrame) label field value =
        let editor = ClientEditors.pageEditor frame.panel field value
        let rows = max 1 (min 8 (frame.height - 4))

        let change next =
            renderChangePage frame (PanelAction.SetField(field, next))

        let editorElement =
            Ui.editor
                {
                    Editor = editor
                    OnChange = change
                    Prompt = " "
                    PromptStyle = TerminalTheme.foreground frame.palette.Accent
                    ShowPlaceholderWhenFocused = false
                    Placeholder = ""
                    Wrap = true
                    Multiline = true
                    MinimumRows = min 5 rows
                    MaximumRows = rows
                }
            |> Ui.key (entryKey frame.panel field)
            |> Ui.bind (fun bindings ->
                renderConfigurePanelEditor frame editor change bindings
                TerminalKeys.bindPress bindings (KeyPress.Of Key.Enter) (fun () -> change (editor.Insert "\n"))

                TerminalKeys.bindAction bindings KeyActionId.OpenExternalEditor (fun () ->
                    renderDispatch frame (ClientAction.OpenPanelExternalEditor field)))

        Ui.border
            {
                Style = TerminalTheme.foreground frame.palette.Muted
                FocusedStyle =
                    Some(
                        TerminalTheme.foreground frame.palette.SecondaryAccent
                        |> Style.withAttributes TextAttributes.Bold
                    )
                Title = safeDisplay label
            }
            (TerminalTheme.inputWell frame.palette editorElement)

    let listWithStyles key height selected select ranges columns (rows: (string * string * (unit -> unit)) list) =
        let keys = rows |> List.map (fun (id, _, _) -> Some id)
        let rows = Array.ofList rows

        let selected =
            selected
            |> Option.bind (fun selected -> rows |> Array.tryFindIndex (fun (id, _, _) -> id = selected))
            |> Option.defaultValue 0

        Ui.listBox
            {
                Items =
                    rows
                    |> Seq.map (fun (_, label, _) -> safeDisplay label)
                    |> ImmutableArray.CreateRange
                StyledRanges = ranges
                ValueColumns = columns |> ImmutableArray.CreateRange
                SectionHeaders = Set.empty
                Dividers = Set.empty
                ActivateOnClick = true
                ActiveWhenUnfocused = false
                ViewKey = Some key
                Selected = selected
                OnFocus = fun index -> Array.tryItem index rows |> Option.iter (fun (id, _, _) -> select id)
                OnActivate = fun index -> Array.tryItem index rows |> Option.iter (fun (_, _, action) -> action ())
            }
        |> Ui.pointerRows keys
        |> Ui.key key
        |> Ui.bind TerminalKeys.configureControl
        |> Ui.fixedHeight (max 1 (min height rows.Length))

    let listWithColumns key height selected select columns rows =
        listWithStyles key height selected select Map.empty columns rows

    let listWithKey key height selected select rows =
        listWithColumns key height selected select [] rows

    let list (scope: PanelKeyScope) key height selected select rows =
        listWithKey (scope.key key) height selected select rows

    let renderRows
        (frame: PanelRenderFrame)
        (slot: PanelList)
        selectedOption
        select
        height
        emptyFocus
        describe
        (values: PanelListRow<'item> list)
        =
        let panel = frame.panel
        let rows = max 1 (min height values.Length)

        if values.IsEmpty then
            match emptyFocus with
            | Some message ->
                mutedNote frame message
                |> Ui.fixedHeight rows
                |> Ui.focusable
                |> Ui.key (panel.listViewKey slot)
                |> Ui.bind TerminalKeys.configureControl
            | None -> mutedNote frame "No matching items." |> Ui.fixedHeight rows
        else

            let headers, dividers =
                values
                |> List.indexed
                |> List.fold
                    (fun (headers, dividers) (index, row) ->
                        match row with
                        | PanelListRow.Heading _ -> Set.add index headers, dividers
                        | PanelListRow.Divider -> headers, Set.add index dividers
                        | PanelListRow.Item _ -> headers, dividers)
                    (Set.empty, Set.empty)

            let items =
                values
                |> List.map (function
                    | PanelListRow.Item item ->
                        let id, text, activate = describe item
                        text, Some(id, activate)
                    | PanelListRow.Heading title -> PanelRowText.Plain title, None
                    | PanelListRow.Divider -> PanelRowText.Plain "", None)

            let labelWidth =
                items
                |> Seq.choose (function
                    | PanelRowText.WithValue(label, _), _ -> Some label
                    | _ -> None)
                |> menuLabelWidth frame.width

            let labels, columns, actions =
                items
                |> List.map (fun (text, action) ->
                    match text with
                    | PanelRowText.Plain label -> (safeDisplay label, []), None, action
                    | PanelRowText.Styled parts -> styledLabel parts, None, action
                    | PanelRowText.WithValue(label, value) ->
                        let label, column = formatMenuRow frame.width labelWidth label value
                        (label, []), column, action)
                |> List.unzip3

            let initial = actions |> List.findIndex Option.isSome

            let selected =
                match selectedOption with
                | Some saved ->
                    actions
                    |> List.tryFindIndex (Option.exists (fst >> (=) saved))
                    |> Option.defaultValue initial
                | None -> initial

            let valueColumns = if List.exists Option.isSome columns then columns else []

            let widget =
                Ui.listBox
                    {
                        Items = labels |> Seq.map fst |> ImmutableArray.CreateRange
                        StyledRanges =
                            labels
                            |> List.mapi (fun index (_, ranges) -> index, ranges)
                            |> List.filter (snd >> List.isEmpty >> not)
                            |> Map.ofList
                        ValueColumns = valueColumns |> ImmutableArray.CreateRange
                        SectionHeaders = headers
                        Dividers = dividers
                        ActivateOnClick = true
                        ActiveWhenUnfocused = false
                        ViewKey = Some(panel.listViewKey slot)
                        Selected = selected
                        OnFocus =
                            fun index -> List.tryItem index actions |> Option.flatten |> Option.iter (fst >> select)
                        OnActivate =
                            fun index ->
                                List.tryItem index actions
                                |> Option.flatten
                                |> Option.iter (fun (_, activate) -> activate ())
                    }
                |> Ui.pointerRows (actions |> List.map (Option.map fst))
                |> Ui.key (panel.listViewKey slot)
                |> Ui.bind TerminalKeys.configureControl

            widget.FixedHeight(rows)

    let renderGroupedList frame slot selected select height emptyFocus rows =
        renderRows
            frame
            slot
            selected
            select
            height
            emptyFocus
            (fun (id, label, activate) -> id, PanelRowText.Plain label, activate)
            rows

    let renderList frame slot selected select height emptyFocus values =
        values
        |> List.map PanelListRow.Item
        |> renderGroupedList frame slot selected select height emptyFocus

    let standardListHeight (frame: PanelRenderFrame) = max 1 (frame.height - 4)

    let private describeMenuRow (id, (label, value), activate) =
        id, PanelRowText.WithValue(label, value), activate

    let flattenMenuGroups groups =
        [
            for index, (title, items) in groups |> List.filter (snd >> List.isEmpty >> not) |> List.indexed do
                if index > 0 then
                    yield PanelListRow.Divider

                if title <> "" then
                    yield PanelListRow.Heading title

                yield! List.map PanelListRow.Item items
        ]

    let renderGroupedMenuList frame slot selected select height describe rows =
        renderRows frame slot selected select height None (describe >> describeMenuRow) rows

    let renderClose (frame: PanelRenderFrame) () =
        renderDispatch frame ClientAction.ClosePanel

    let renderReader
        (state: ClientSnapshot)
        key
        displayKey
        palette
        width
        height
        dismiss
        read
        (source: string)
        title
        content
        =

        let entry =
            {
                id =
                    JsonCodec.writeString JsonCodec.compact (fun w ->
                        w.WriteStartObject()
                        w.WriteString("Item1", source)
                        w.WriteString("Item2", (title: string))
                        w.WriteEndObject())
                kind = TranscriptKind.Message
                summary = TranscriptSummary.plain (safeDisplay title)
                text = content
                readFailed = false
                complete = true
                state = ItemState.Complete
                expanded = true
            }

        let snapshot =
            let saved = state.interaction.reader key

            let changedSource =
                saved.Entries
                |> List.tryHead
                |> Option.forall (fun previous -> previous.id <> entry.id)

            let next = saved.SetEntries [ entry ]
            if changedSource then next.Reveal entry.id else next

        let available = max 1 (height - 4)
        let layout = snapshot.Layout(width, available)

        ConversationView.elementFromSnapshot displayKey palette layout read (fun bindings ->
            TerminalKeys.configureNavigation bindings
            bindings.Remove(KeyPress.Of Key.Space)
            bindings.Remove(KeyPress.Of Key.Escape)

            TerminalKeys.bindAction bindings KeyActionId.PanelDismiss dismiss

            for keyPress, delta in [ Key.Up, -1; Key.Down, 1 ] do
                bindings.Bind(
                    KeyPress.Of keyPress,
                    fun () ->
                        let before = layout.Layout(bindings.Bounds.Width, bindings.Bounds.Height)
                        let after = before.MoveCursor(delta, false)

                        if before.Bookmark() = after.Bookmark() then
                            bindings.Focus.FocusVertical delta
                        else
                            read (ReaderAction.MoveCursor(delta, false))
                )

            if snapshot.Selection.IsSome then
                TerminalKeys.bindAction bindings KeyActionId.ConversationClearSelection (fun () ->
                    read ReaderAction.ClearSelection))
        |> fun widget ->
            { PanelContent.empty with
                body = [ widget.FixedHeight(max 1 (min available layout.Rows.Length)) ]
                readers = Map.ofList [ key, layout ]
            }

    let rule (palette: TerminalPalette) width (left: string) (right: string) =
        let right =
            if width < 60 then
                right.Split(" · ", StringSplitOptions.None) |> Array.head
            else
                right

        let right = ClientChrome.abbreviate (max 0 (width / 3 - 4)) (safeDisplay right)

        let rightWidth = if right = "" then 0 else TextWidth.measure right + 4

        let left =
            ClientChrome.abbreviate (max 0 (width - rightWidth - 4)) (safeDisplay left)

        let gap = max 0 (width - TextWidth.measure left - rightWidth - 4)

        Ui.spans
            Clip
            [
                [
                    Ui.decoration "── " (TerminalTheme.foreground palette.Hairline)
                    Ui.span
                        left
                        (TerminalTheme.foreground (
                            if left.StartsWith("✦", StringComparison.Ordinal) then
                                palette.Attention
                            elif left.StartsWith("◇", StringComparison.Ordinal) then
                                palette.Accent
                            else
                                palette.Muted
                        ))
                    Ui.decoration (" " + String.replicate gap "─") (TerminalTheme.foreground palette.Hairline)
                    if right <> "" then
                        Ui.span (" " + right + " ") (TerminalTheme.foreground palette.Muted)
                        Ui.decoration "──" (TerminalTheme.foreground palette.Hairline)
                ]
            ]
        |> Ui.fixedHeight 1

    let renderRule (frame: PanelRenderFrame) = rule frame.palette frame.width

    let keybarRule palette width hint footerStatus =
        match footerStatus with
        | [] -> rule palette width hint ""
        | _ ->
            let textWidth = UiLayout.lineWidth footerStatus
            let padding = min 2 (max 0 (width - textWidth))

            let spans =
                [
                    if padding = 2 then
                        yield Ui.decoration " " Style.Default
                    yield! footerStatus
                    if padding > 0 then
                        yield Ui.decoration " " Style.Default
                ]

            let statusWidth = min width (textWidth + padding)
            let hintWidth = width - statusWidth
            let hint = (safeDisplay hint).Trim()
            let hintBudget = hintWidth - 5

            Ui.horizontal
                [
                    if hintWidth > 0 then
                        if
                            hintWidth >= 6
                            && hint <> ""
                            && (hintBudget >= 3 || TextWidth.measure hint <= hintBudget)
                        then
                            yield
                                rule palette hintWidth (ClientChrome.abbreviate hintBudget hint) ""
                                |> Ui.fillWidth
                        else
                            yield
                                Ui.spans
                                    Clip
                                    [
                                        [
                                            Ui.decoration
                                                (String.replicate hintWidth "─")
                                                (TerminalTheme.foreground palette.Hairline)
                                        ]
                                    ]
                                |> Ui.fillWidth
                    yield Ui.spans Ellipsis [ spans ] |> Ui.fixedWidth statusWidth
                ]

    let renderFilterHeading
        (frame: PanelRenderFrame)
        title
        summary
        (counts: (int * int) option)
        field
        hint
        submit
        slot
        =
        let editor = ClientEditors.pageEditor frame.panel field ""
        let configFilter = field = FormField.SettingsFilter
        let title = "◇ " + title

        let count =
            counts
            |> Option.map (fun (shown, total) -> $"({shown}/{total})")
            |> Option.defaultValue ""

        let editing = frame.state.focusOrigin.key = Some(entryKey frame.panel field)

        let list () =
            renderDispatch frame (ClientAction.FocusPanelList slot)

        if not editing then
            let query = "⌕ " + editor.Text

            let label =
                title
                + (if editor.Text = "" then
                       summary |> Option.map ((+) " · ") |> Option.defaultValue ""
                   else
                       " · " + query + (if count = "" then "" else " " + count))

            let heading =
                if
                    configFilter
                    && editor.Text <> ""
                    && TextWidth.measure label + TextWidth.measure ("[" + hint + "]") + 4 > frame.width
                then
                    Ui.spans
                        Clip
                        [
                            [
                                Ui.span (title + " ") (TerminalTheme.foreground frame.palette.Accent)
                                Ui.span (safeDisplay query) Style.Default
                            ]
                        ]
                    |> Ui.fixedHeight 1
                else
                    renderFilterRule frame field hint (fun width -> renderRule { frame with width = width } label "")

            if configFilter then
                heading |> Ui.key (frame.panel.ControlKey "settings:heading")
            else
                heading
        else
            let hairline = TerminalTheme.foreground frame.palette.Hairline

            let leftRule, prefix, prefixWidth, inputWidth, suffix, gap =
                if configFilter then
                    let desiredInput = TextWidth.measure editor.Text + 3
                    let remaining = frame.width - TextWidth.measure title - desiredInput
                    let leftRule = if remaining >= 6 then "── " else ""
                    let prefix = title + (if remaining >= 3 then " · " else " ")

                    let prefixWidth =
                        min (max 0 (frame.width - 3)) (TextWidth.measure (leftRule + prefix))

                    let inputWidth = max 1 (min desiredInput (frame.width - prefixWidth))
                    let remaining = max 0 (frame.width - prefixWidth - inputWidth)
                    let suffix = if TextWidth.measure count <= remaining then count else ""
                    leftRule, prefix, prefixWidth, Some inputWidth, suffix, remaining - TextWidth.measure suffix
                else
                    let count = if count = "" then "" else " " + count

                    let prefix =
                        ClientChrome.abbreviate
                            (max 1 (frame.width - TextWidth.measure (count + " ──") - 11))
                            (title + " · ")

                    "── ", prefix, 3 + TextWidth.measure prefix, None, count, 0

            let change next =
                renderChangePage frame (PanelAction.SetField(field, next))

            Ui.horizontal
                [
                    if prefixWidth > 0 then
                        Ui.spans Clip [ [ Ui.decoration leftRule hairline; Ui.span prefix Style.Default ] ]
                        |> Ui.fixedWidth prefixWidth
                    Ui.editor
                        {
                            Editor = editor
                            OnChange = change
                            Prompt = "⌕ "
                            PromptStyle = TerminalTheme.foreground frame.palette.Accent
                            ShowPlaceholderWhenFocused = false
                            Placeholder = ""
                            Wrap = false
                            Multiline = false
                            MinimumRows = 1
                            MaximumRows = 1
                        }
                    |> Ui.key (entryKey frame.panel field)
                    |> (if configFilter then id else Ui.fillWidth)
                    |> Ui.bind (fun bindings ->
                        renderConfigurePanelEditor frame editor change bindings
                        TerminalKeys.configureEditorAccept submit bindings
                        bindings.Bind(KeyPress.Of Key.Down, list))
                    |> TerminalTheme.inputWell frame.palette
                    |> (inputWidth |> Option.map Ui.fixedWidth |> Option.defaultValue id)
                    if not configFilter then
                        Ui.spans Clip [ [ Ui.span suffix Style.Default; Ui.decoration " ──" hairline ] ]
                        |> Ui.fixedWidth (TextWidth.measure (suffix + " ──"))
                    elif suffix <> "" then
                        text suffix |> Ui.fixedWidth (TextWidth.measure suffix)
                    if gap > 1 then
                        Ui.spans Clip [ [ Ui.decoration (" " + String.replicate (gap - 1) "─") hairline ] ]
                        |> Ui.fillWidth
                ]
            |> Ui.fixedHeight 1

    let bindListFilter (frame: PanelRenderFrame) field (bindings: Bindings) =
        let activate () =
            renderDispatch frame (ClientAction.FocusPanelFilter field)

        bindings.Bind("/", activate)
        let up = bindings.TryFind(KeyPress.Of Key.Up)

        bindings.Bind(
            KeyPress.Of Key.Up,
            fun () ->
                if bindings.SelectedListIndex() |> Option.forall ((=) 0) then
                    activate ()
                else
                    up |> Option.iter (fun run -> run ())
        )

    let requestActivity request =
        match request with
        | Request.Settings(_, SettingsRequest.Update _)
        | Request.Profile(_, ProfileRequest.Save _)
        | Request.GroupPreset(_, (GroupPresetRequest.Save _ | GroupPresetRequest.SaveGroup _))
        | Request.Group(_, GroupRequest.CreateFromPreset _)
        | Request.Group(_, GroupRequest.Create _)
        | Request.Group(_, GroupRequest.Edit _)
        | Request.Control(_, ControlRequest.Bind _)
        | Request.Control(_, ControlRequest.Budget _)
        | Request.Rename _ -> "Saving…"
        | Request.Control(_, ControlRequest.Close _) -> "Closing…"
        | Request.Worktree(_, WorktreeRequest.Apply _) -> "Applying…"
        | Request.Worktree(_, WorktreeRequest.Reclaim _) -> "Reclaiming…"
        | Request.GroupPreset(_, GroupPresetRequest.Delete _)
        | Request.DeleteSession _
        | Request.Profile(_, ProfileRequest.Delete _)
        | Request.Group(_, GroupRequest.Delete _) -> "Deleting…"
        | Request.ReadHistory(_,
                              {
                                  view = HistoryReadView.Conversation { query = Some _ }
                              })
        | Request.Sessions(_, { query = Some _ }) -> "Searching…"
        | Request.Settings(_, SettingsRequest.Capabilities query) when query.query <> "" -> "Searching…"
        | Request.Settings(_, SettingsRequest.Reload) -> "Reloading…"
        | _ -> "Loading…"

    let separateStatus palette spans =
        [
            for index, span in List.indexed spans do
                if index > 0 then
                    yield TerminalTheme.secondary palette " · "

                yield span
        ]

    let statusFeedback (palette: TerminalPalette) (state: ClientSnapshot) showCondition (notice: PanelNotice option) =
        let visible text =
            notice |> Option.forall (fun notice -> notice.text <> text)

        let condition =
            state.feedback.current
            |> Option.bind state.feedback.conditions.TryFind
            |> Option.filter (fun c ->
                showCondition
                && not c.dismissed
                && (c.target.IsNone || c.target = Some state.active.target)
                && visible c.text)

        let progress =
            state.feedback.progress
            |> Option.filter (fun item ->
                ClientFeedback.actionTransient state.feedback = Some item.text
                && visible item.text
                && (condition |> Option.forall (fun c -> c.text <> item.text)))

        let alert text =
            Ui.span
                ("! " + safeDisplay text)
                (TerminalTheme.foreground palette.Attention
                 |> Style.withAttributes TextAttributes.Bold)

        let alerts =
            [
                for item in Option.toList condition do
                    yield alert item.text
                for item in Option.toList progress do
                    if item.severity = NoticeSeverity.Attention then
                        yield alert item.text
            ]

        let transient =
            progress
            |> Option.bind (fun item ->
                match item.severity with
                | NoticeSeverity.InProgress -> Some(TerminalTheme.secondary palette (safeDisplay item.text))
                | NoticeSeverity.Confirmation _ ->
                    Some(Ui.span ("✓ " + safeDisplay item.text) (TerminalTheme.foreground palette.Accent))
                | NoticeSeverity.Attention -> None)

        alerts, transient

    let sectionHeader (palette: TerminalPalette) width (title: string) =
        let width = max 1 width
        let titleText = safeDisplay title
        let gap = max 0 (width - TextWidth.measure titleText - 1)

        Ui.spans
            Clip
            [
                [
                    Ui.span
                        titleText
                        (TerminalTheme.foreground palette.SectionHeader
                         |> Style.withAttributes TextAttributes.Bold)
                    if gap > 0 then
                        Ui.decoration (" " + String.replicate gap "─") (TerminalTheme.foreground palette.Hairline)
                ]
            ]
        |> Ui.fixedHeight 1

    let private valueStyle (palette: TerminalPalette) =
        function
        | PanelTone.Styled style -> style
        | PanelTone.Accent -> TerminalTheme.foreground palette.Accent
        | PanelTone.SecondaryAccent -> TerminalTheme.foreground palette.SecondaryAccent
        | PanelTone.Muted -> TerminalTheme.foreground palette.Muted
        | PanelTone.Attention -> TerminalTheme.foreground palette.Attention
        | PanelTone.Error -> TerminalTheme.foreground palette.Error
        | PanelTone.Foreground -> TerminalTheme.foreground palette.Foreground

    let kvGridWithLabels (palette: TerminalPalette) width labelSpans (pairs: (string * PanelValue) list) =
        let rows =
            pairs
            |> List.map (fun (key, value) -> Ui.spans Clip [ labelSpans ((safeDisplay key).TrimEnd(':')) ], value)

        let labelWidth =
            rows
            |> List.fold (fun widest (label, _) -> max widest (UiMeasure.width label + 2)) 1
            |> min (min 36 (max 1 (width - 12)))

        Ui.vertical
            [
                for label, value in rows do
                    yield
                        Ui.horizontal
                            [
                                label |> Ui.fixedWidth labelWidth
                                Ui.spans Wrap [ [ Ui.span (safeDisplay value.text) (valueStyle palette value.tone) ] ]
                                |> Ui.fillWidth
                            ]
            ]

    let kvGrid palette width =
        kvGridWithLabels palette width (fun key -> [ TerminalTheme.fieldLabelSpan palette ("  " + key) ])

    let renderSectionHeader (frame: PanelRenderFrame) = sectionHeader frame.palette frame.width

    let renderMenuHint (_frame: PanelRenderFrame) hint =
        { PanelContent.empty with
            hint = Some(safeDisplay hint)
        }

    let blastRadiusBanner (palette: TerminalPalette) (headline: string) (detail: string) =
        let barChar = "┃ "

        Ui.vertical
            [
                Ui.spans
                    Clip
                    [
                        [
                            Ui.decoration barChar (TerminalTheme.foreground palette.Attention)
                            Ui.span
                                (safeDisplay headline)
                                (TerminalTheme.foreground palette.Attention
                                 |> Style.withAttributes TextAttributes.Bold)
                        ]
                    ]
                if detail <> "" then
                    Ui.spans
                        Clip
                        [
                            [
                                Ui.decoration barChar (TerminalTheme.foreground palette.Attention)
                                Ui.span (safeDisplay detail) (TerminalTheme.foreground palette.Muted)
                            ]
                        ]
            ]

    let renderBlastRadiusBanner (frame: PanelRenderFrame) = blastRadiusBanner frame.palette

    let readerKey (slot: ReaderSlot) = "reader-" + slot.key

    let button scope key label activate =
        Ui.button (safeDisplay label) activate
        |> Ui.key ((scope: PanelKeyScope).key key)
        |> Ui.bind TerminalKeys.configureControl

    let filterEntry (palette: TerminalPalette) key (editor: TextEditor) change dismiss submit down copy =
        Ui.editor
            {
                Editor = editor
                OnChange = change
                Prompt = "⌕ "
                PromptStyle = TerminalTheme.foreground palette.Accent
                ShowPlaceholderWhenFocused = false
                Placeholder = ""
                Wrap = false
                Multiline = false
                MinimumRows = 1
                MaximumRows = 1
            }
        |> Ui.key key
        |> Ui.fillWidth
        |> Ui.bind (fun bindings ->
            TerminalKeys.configureEditing
                editor
                change
                dismiss
                (fun () -> change (editor.DeleteForward()))
                dismiss
                bindings

            TerminalKeys.configurePointerCopy copy bindings
            TerminalKeys.configureEditorAccept submit bindings
            bindings.Bind(KeyPress.Of Key.Down, down))
        |> TerminalTheme.inputWell palette

    let present surface header hint shortcuts (content: PanelContent) =
        {
            surface = surface
            header = header
            body = content.body
            pinnedActions = content.footer
            readers = content.readers
            hint = defaultArg content.hint hint
            bindShortcuts = shortcuts
        }

    let sheet title hint (content: PanelContent) =
        {
            surface = PanelSurface.Sheet
            header = PanelHeader.Title(title, "")
            body = content.body
            pinnedActions = content.footer
            readers = content.readers
            hint = hint
            bindShortcuts = ignore
        }

    let reader state (panel: ClientPanel) palette width height dismiss dispatch source slot title content =
        let key = ReaderKey.Panel(panel.scope, panel.owner, panel.name, Some slot)
        let displayKey = panel.ControlKey(readerKey slot)
        renderReader state key displayKey palette width height dismiss (dispatch slot) source title content
