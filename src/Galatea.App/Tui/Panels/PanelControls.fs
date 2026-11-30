namespace Galatea.Tui

open System
open System.Collections.Generic
open System.IO
open System.Text
open System.Text.Json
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

type internal PanelValue = { text: string; tone: PanelTone }

[<RequireQualifiedAccess>]
type private PanelRowText =
    | Plain of string
    | WithValue of label: string * value: PanelValue

[<RequireQualifiedAccess>]
type internal PanelListRow<'item> =
    | Item of 'item
    | Heading of string
    | Divider

module internal PanelControls =
    let safeDisplay = DisplayText.sanitize true (Some '�')

    let renderDispatchMany (frame: PanelRenderFrame) commands =
        let dispatch = frame.dispatch
        dispatch (ClientAction.PanelGesture(frame.panel.scope, commands))

    let renderDispatch (frame: PanelRenderFrame) action =
        let dispatchMany = renderDispatchMany frame

        dispatchMany [ action ]

    let panelValue tone text = { text = text; tone = tone }
    let emphasized = panelValue PanelTone.Accent
    let subdued = panelValue PanelTone.Muted
    let attention = panelValue PanelTone.Attention
    let plain = panelValue PanelTone.Foreground

    let optionalValue fallback =
        Option.map emphasized >> Option.defaultValue fallback

    let sessionState state =
        let tone =
            match state with
            | SessionRunState.Waiting -> PanelTone.Attention
            | _ -> PanelTone.Accent

        panelValue tone state.key

    let private listTone =
        function
        | PanelTone.SecondaryAccent -> ListValueTone.SecondaryAccent
        | PanelTone.Muted -> ListValueTone.Muted
        | PanelTone.Attention
        | PanelTone.Error -> ListValueTone.Attention
        | PanelTone.Accent
        | PanelTone.Foreground -> ListValueTone.Accent

    let private menuLabelWidth width =
        let rowColumns = max 1 (width - 2)
        min 36 (max 28 (rowColumns / 3)) |> min (max 1 (rowColumns / 2))

    let menuValueWidth width =
        max 1 (width - 2 - menuLabelWidth width)

    let private formatListRow width =
        function
        | PanelRowText.Plain label -> safeDisplay label, None
        | PanelRowText.WithValue(label, value) ->
            let labelWidth = menuLabelWidth width
            let label = ClientChrome.abbreviate (max 1 (labelWidth - 2)) (safeDisplay label)
            let maxValCols = menuValueWidth width
            let text = ClientChrome.abbreviate maxValCols (safeDisplay value.text)
            let gap = max 2 (labelWidth - TextWidth.measure label)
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
        dispatch (ClientAction.UpdatePanel(PanelOwner.Active, action))

    let renderChange (frame: PanelRenderFrame) action =
        renderDispatch frame (ClientAction.UpdatePanel(PanelOwner.Conversation frame.panel.owner, action))

    let renderDraftFor (frame: PanelRenderFrame) field =
        let state = frame.state

        let fallback =
            match field with
            | PanelField.SessionTitle ->
                ClientState.selectedSession state
                |> Option.bind _.title
                |> Option.defaultValue ""
            | _ -> ""

        ClientEditors.panelText frame.panel.owner field fallback state

    let text value = Ui.text (safeDisplay value)

    let mutedNote (frame: PanelRenderFrame) (value: string) =
        Ui.spans Wrap [ [ TerminalTheme.secondary frame.palette (safeDisplay value) ] ]

    let renderButton (frame: PanelRenderFrame) control label action =
        Ui.button (safeDisplay label) action
        |> Ui.key (PanelControlKey.button frame.panel.name control)
        |> Ui.bind TerminalKeys.configureControl

    let saveDefaultToggle (frame: PanelRenderFrame) checkedValue activate =
        let label =
            (if checkedValue then "[x] " else "[ ] ") + "Also save as default for new chats"

        Ui.inlineButton (TerminalTheme.foreground frame.palette.Accent) label activate
        |> Ui.key (PanelControlKey.button frame.panel.name PanelButton.SaveAsDefault)
        |> Ui.bind TerminalKeys.configureControl
        |> Ui.fixedHeight 1

    let buttons values = Ui.flow values

    let renderActions (frame: PanelRenderFrame) controls =
        { PanelContent.empty with
            footer = [ buttons controls |> Ui.key (frame.panel.name.key + ":actions") ] }

    let renderHintButton = ClientChrome.hintControl

    let renderEscape (frame: PanelRenderFrame) =
        renderHintButton
            frame.palette
            (frame.panel.name.key + ":escape")
            (ClientActions.panelEscapeLabel frame.state frame.panel)
            (fun () -> renderDispatch frame ClientAction.Escape)

    let renderFilterRule (frame: PanelRenderFrame) field hint rule =
        let control =
            renderHintButton frame.palette (frame.panel.name.key + ":filter-hint") hint (fun () ->
                renderDispatch frame (ClientAction.FocusPanelFilter field))

        let width = frame.width - UiMeasure.width control
        Ui.horizontal [ rule width |> Ui.fillWidth; control ] |> Ui.fixedHeight 1

    let selectedListItem (frame: PanelRenderFrame) slot (id: 'item -> string) (values: 'item list) =
        frame.panel.listSelections.TryFind
            { panel = frame.panel.name
              slot = slot }
        |> Option.bind (fun key -> values |> List.tryFind (id >> (=) key))
        |> Option.orElseWith (fun () -> List.tryHead values)

    let renderEditorRowWith
        (frame: PanelRenderFrame)
        (onAccept: (unit -> unit) option)
        (field: PanelField)
        (displayLabel: string)
        (placeholder: string)
        editor
        onChange
        =
        let width = frame.width
        let palette = frame.palette
        let configurePanelEditor = renderConfigurePanelEditor frame
        let cleanLabel = (safeDisplay displayLabel).TrimEnd(':')

        let isSearchLike = field.searchLike

        let placeholder =
            if placeholder <> "" then placeholder
            elif isSearchLike then "Type to filter…"
            else ""

        let innerPrompt =
            if frame.panel.name = PanelKind.QuickSetup then "▸ "
            elif isSearchLike then " ⌕ "
            else " ▸ "

        let editorElement =
            Ui.editor
                { Editor = editor
                  OnChange = onChange
                  Prompt = innerPrompt
                  PromptStyle = TerminalTheme.foreground palette.Accent
                  ShowPlaceholderWhenFocused = false
                  Placeholder = safeDisplay placeholder
                  Wrap = false
                  Multiline = false
                  MinimumRows = 1
                  MaximumRows = 1 }
            |> Ui.key (PanelControlKey.entry frame.panel.name field)
            |> Ui.fixedHeight 1
            |> Ui.bind (fun bindings ->
                configurePanelEditor editor onChange bindings

                onAccept
                |> Option.iter (fun accept -> TerminalKeys.configureEditorAccept accept bindings)

                bindings.Bind(KeyPress.Of Key.Up, fun () -> bindings.Focus.FocusVertical -1)
                bindings.Bind(KeyPress.Of Key.Down, fun () -> bindings.Focus.FocusVertical 1))

        let labelWidth =
            if frame.panel.name = PanelKind.QuickSetup then
                min 28 (max 14 (width / 3))
            elif width < 40 then
                max 1 (width / 3)
            else
                min 28 (max 24 (width / 3))

        Ui.horizontal [ text cleanLabel |> Ui.fixedWidth labelWidth; editorElement |> Ui.fillWidth ]
        |> Ui.fixedHeight 1

    let private renderField (frame: PanelRenderFrame) onAccept label field value =
        let editor = ClientEditors.panelEditor frame.panel.owner field value frame.state
        let change = renderChange frame

        renderEditorRowWith frame onAccept field label "" editor (fun next ->
            change (PanelAction.SetField(field, next)))

    let renderEntryAccept frame label field value onAccept =
        renderField frame (Some onAccept) label field value

    let renderPanelEntry (frame: PanelRenderFrame) label field value onAccept =
        let editor = ClientEditors.pageEditor frame.panel field value
        let change = renderChangePage frame

        renderEditorRowWith frame onAccept field label "" editor (fun next ->
            change (PanelAction.SetField(field, next)))

    let renderPageEntryAccept frame label field value onAccept =
        renderPanelEntry frame label field value (Some onAccept)

    let renderMultilineEditor (frame: PanelRenderFrame) label field value =
        let editor = ClientEditors.pageEditor frame.panel field value
        let rows = max 1 (min 8 (frame.height - 4))

        let change next =
            renderChangePage frame (PanelAction.SetField(field, next))

        let editorElement =
            Ui.editor
                { Editor = editor
                  OnChange = change
                  Prompt = " "
                  PromptStyle = TerminalTheme.foreground frame.palette.Accent
                  ShowPlaceholderWhenFocused = false
                  Placeholder = ""
                  Wrap = true
                  Multiline = true
                  MinimumRows = min 5 rows
                  MaximumRows = rows }
            |> Ui.key (PanelControlKey.entry frame.panel.name field)
            |> Ui.bind (fun bindings ->
                renderConfigurePanelEditor frame editor change bindings
                TerminalKeys.bindPress bindings (KeyPress.Of Key.Enter) (fun () -> change (editor.Insert "\n"))

                TerminalKeys.bindAction bindings KeyActionId.OpenExternalEditor (fun () ->
                    renderDispatch frame (ClientAction.OpenPanelExternalEditor field)))

        Ui.border
            { Style = TerminalTheme.foreground frame.palette.Muted
              FocusedStyle = Some(TerminalTheme.foreground frame.palette.Accent)
              Title = safeDisplay label }
            editorElement

    let private renderRows (frame: PanelRenderFrame) slot describe (values: PanelListRow<'item> list) =
        let panel = frame.panel
        let height = frame.height
        let changePage = renderChangePage frame

        let listHeight =
            match panel.name with
            | PanelKind.Sessions -> max 1 height
            | PanelKind.Search -> max 1 (height - 6)
            | PanelKind.PathPicker -> max 1 (height - 3)
            | PanelKind.Settings -> max 1 height
            | PanelKind.ModelPicker -> max 1 (min 7 (height - (if panel.settingField.IsSome then 4 else 2)))
            | PanelKind.ChoicePicker -> max 1 (min 8 (height - 3))
            | PanelKind.Tools -> max 1 (height - 2)
            | _ -> max 1 (min 10 (height - 6))

        let listSelections = panel.listSelections
        let rows = max 1 (min listHeight values.Length)

        if values.IsEmpty then
            let message =
                match panel.state with
                | PanelState.Profiles _ ->
                    if panel.request.IsSome then
                        "Loading profiles…"
                    elif ClientEditors.pageText panel PanelField.ProfileFilter "" = "" then
                        "No profiles saved yet."
                    else
                        "No matching profiles."
                | PanelState.Channels _ ->
                    if panel.request.IsSome then
                        "Loading channels…"
                    elif ClientEditors.pageText panel PanelField.ChannelFilter "" = "" then
                        "No channels yet."
                    else
                        "No matching channels."
                | PanelState.ChannelDetail(ChannelDetail.Create _) -> "No members added yet."
                | _ -> "No matching items."

            let note = mutedNote frame message |> Ui.fixedHeight rows

            if
                List.contains
                    panel.name
                    [ PanelKind.Tools
                      PanelKind.Profiles
                      PanelKind.Channels
                      PanelKind.ChannelDetail
                      PanelKind.PathPicker
                      PanelKind.Rewind ]
            then
                note
                |> Ui.focusable
                |> Ui.key (PanelControlKey.list panel.name slot)
                |> Ui.bind TerminalKeys.configureControl
            else
                note
        else
            let key = { panel = panel.name; slot = slot }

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

            let displayItems, columns, actions =
                values
                |> List.map (function
                    | PanelListRow.Item item ->
                        let id, text, activate = describe item
                        let label, column = formatListRow frame.width text
                        label, column, Some(id, activate)
                    | PanelListRow.Heading title -> safeDisplay title, None, None
                    | PanelListRow.Divider -> "", None, None)
                |> List.unzip3

            let initial =
                if panel.name = PanelKind.Rewind then
                    actions |> List.findIndexBack Option.isSome
                else
                    actions |> List.findIndex Option.isSome

            let selected =
                match listSelections.TryFind key with
                | Some saved ->
                    actions
                    |> List.tryFindIndex (Option.exists (fst >> (=) saved))
                    |> Option.defaultValue initial
                | None -> initial

            let valueColumns = if List.exists Option.isSome columns then columns else []

            let widget =
                Ui.listBox
                    { Items = displayItems
                      ValueColumns = valueColumns
                      SectionHeaders = headers
                      Dividers = dividers
                      ActivateOnClick = true
                      ActiveWhenUnfocused = false
                      ViewKey = Some(panel.listViewKey slot)
                      Selected = selected
                      OnFocus =
                        fun index ->
                            List.tryItem index actions
                            |> Option.flatten
                            |> Option.iter (fun (id, _) -> changePage (PanelAction.SelectList(key, id)))
                      OnActivate =
                        fun index ->
                            List.tryItem index actions
                            |> Option.flatten
                            |> Option.iter (fun (_, activate) -> activate ()) }
                |> Ui.pointerRows (actions |> List.map (Option.map fst))
                |> Ui.key key.terminalKey
                |> Ui.bind (fun bindings ->
                    TerminalKeys.configureControl bindings

                    if panel.name = PanelKind.Rewind then
                        for alias, original in [ Key.Left, Key.Up; Key.Right, Key.Down ] do
                            bindings.TryFind(KeyPress.Of original)
                            |> Option.iter (fun action -> TerminalKeys.bindPress bindings (KeyPress.Of alias) action))

            widget.FixedHeight(rows)

    let renderGroupedList frame slot rows =
        renderRows frame slot (fun (id, label, activate) -> id, PanelRowText.Plain label, activate) rows

    let renderListNamed frame slot values =
        values |> List.map PanelListRow.Item |> renderGroupedList frame slot

    let renderList frame values =
        renderListNamed frame PanelListSlot.Main values

    let private describeMenuRow (id, (label, value), activate) =
        id, PanelRowText.WithValue(label, value), activate

    let renderMenuList frame slot values =
        values |> List.map PanelListRow.Item |> renderRows frame slot describeMenuRow

    let flattenMenuGroups groups =
        [ for index, (title, items) in groups |> List.filter (snd >> List.isEmpty >> not) |> List.indexed do
              if index > 0 then
                  yield PanelListRow.Divider

              if title <> "" then
                  yield PanelListRow.Heading title

              yield! List.map PanelListRow.Item items ]

    let renderGroupedMenuList frame slot describe rows =
        renderRows frame slot (describe >> describeMenuRow) rows

    let renderClose (frame: PanelRenderFrame) () =
        renderDispatch frame ClientAction.ClosePanel

    let renderDisplay (frame: PanelRenderFrame) (slot: ReaderSlot) title content =
        let state = frame.state
        let panel = frame.panel
        let width = frame.width
        let height = frame.height
        let palette = frame.palette
        let dispatch = renderDispatch frame
        let contextId = panel.inspection.itemId
        let slotOpt = Some slot
        let displayKey = PanelControlKey.display panel.name slotOpt
        let key = ReaderKey.Panel(panel.owner, panel.name, slotOpt)

        let entry =
            { id = JsonSerializer.Serialize((contextId, title))
              kind = TranscriptKind.Message
              summary = TranscriptSummary.plain (safeDisplay title)
              text = content
              readFailed = false
              complete = true
              state = ItemState.Complete
              expanded = true }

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

        let read action =
            dispatch (ClientAction.Reader(key, action))

        ConversationView.elementFromSnapshot displayKey palette layout read (fun bindings ->
            TerminalKeys.configureNavigation bindings
            bindings.Remove(KeyPress.Of Key.Space)
            bindings.Remove(KeyPress.Of Key.Escape)

            TerminalKeys.bindAction bindings KeyActionId.PanelDismiss (fun () ->
                renderDispatch frame ClientAction.Escape)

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
                readers = Map.ofList [ key, layout ] }

    let renderMissingMetadata (frame: PanelRenderFrame) =
        let state = frame.state
        let panel = frame.panel
        let dispatch = renderDispatch frame

        let selectedMetadataMissing =
            (ClientState.conversation state).session.IsSome
            && (ClientState.selectedSession state).IsNone

        let button = renderButton frame

        [ if
              selectedMetadataMissing
              && List.contains panel.name [ PanelKind.Status; PanelKind.Tools ]
          then
              let status =
                  if ClientState.hasPendingMetadata (Some state.selected) state then
                      "Session details are loading."
                  else
                      ClientState.metadataFailure state.selected state
                      |> Option.defaultValue "Session details are unavailable."

              yield
                  (Ui.spans Wrap [ [ Ui.span (safeDisplay status) (TerminalTheme.foreground frame.palette.Attention) ] ])

              if not (ClientState.hasPendingMetadata (Some state.selected) state) then
                  yield
                      (button PanelButton.RefreshMetadata "Refresh Session details" (fun () ->
                          dispatch ClientAction.RefreshSelectedSessionMetadata)) ]

    let renderRule (frame: PanelRenderFrame) (left: string) (right: string) =
        let right =
            if frame.width < 60 then
                right.Split(" · ", StringSplitOptions.None) |> Array.head
            else
                right

        let right =
            ClientChrome.abbreviate (max 0 (frame.width / 3 - 4)) (safeDisplay right)

        let rightWidth = if right = "" then 0 else TextWidth.measure right + 4

        let left =
            ClientChrome.abbreviate (max 0 (frame.width - rightWidth - 4)) (safeDisplay left)

        let gap = max 0 (frame.width - TextWidth.measure left - rightWidth - 4)

        Ui.spans
            Clip
            [ [ Ui.decoration "── " (TerminalTheme.foreground frame.palette.Hairline)
                Ui.span
                    left
                    (TerminalTheme.foreground (
                        if left.StartsWith("✦", StringComparison.Ordinal) then
                            frame.palette.Attention
                        elif left.StartsWith("◇", StringComparison.Ordinal) then
                            frame.palette.Accent
                        else
                            frame.palette.Muted
                    ))
                Ui.decoration (" " + String.replicate gap "─") (TerminalTheme.foreground frame.palette.Hairline)
                if right <> "" then
                    Ui.span (" " + right + " ") (TerminalTheme.foreground frame.palette.Muted)
                    Ui.decoration "──" (TerminalTheme.foreground frame.palette.Hairline) ] ]
        |> Ui.fixedHeight 1

    let renderFilterHeading (frame: PanelRenderFrame) title summary field hint submit slot =
        let editor = ClientEditors.pageEditor frame.panel field ""

        let count =
            match frame.panel.state with
            | PanelState.Profiles names -> Some((ClientState.filteredProfiles frame.panel names).Length, names.Length)
            | PanelState.Channels browser ->
                let channels =
                    browser.ids
                    |> List.choose (fun id -> frame.state.channels.TryFind id |> Option.map _.snapshot)

                Some((ClientState.filteredChannels frame.panel channels).Length, channels.Length)
            | _ -> None

        let count =
            count
            |> Option.map (fun (shown, total) -> sprintf " (%d/%d)" shown total)
            |> Option.defaultValue ""

        let editing =
            frame.state.focusOrigin.key = Some(PanelControlKey.entry frame.panel.name field)

        let list () =
            renderDispatch frame (ClientAction.FocusPanelList slot)

        if not editing then
            let title =
                "◇ "
                + title
                + (if editor.Text = "" then
                       summary |> Option.map ((+) " · ") |> Option.defaultValue ""
                   else
                       " · ⌕ " + editor.Text + count)

            renderFilterRule frame field hint (fun width -> renderRule { frame with width = width } title "")
        else
            let hairline = TerminalTheme.foreground frame.palette.Hairline
            let suffix = count + " ──"

            let prefix =
                ClientChrome.abbreviate (max 1 (frame.width - TextWidth.measure suffix - 11)) ("◇ " + title + " · ")

            let change next =
                renderChangePage frame (PanelAction.SetField(field, next))

            Ui.horizontal
                [ Ui.spans Clip [ [ Ui.decoration "── " hairline; Ui.span prefix Style.Default ] ]
                  |> Ui.fixedWidth (3 + TextWidth.measure prefix)
                  Ui.editor
                      { Editor = editor
                        OnChange = change
                        Prompt = "⌕ "
                        PromptStyle = TerminalTheme.foreground frame.palette.Accent
                        ShowPlaceholderWhenFocused = false
                        Placeholder = ""
                        Wrap = false
                        Multiline = false
                        MinimumRows = 1
                        MaximumRows = 1 }
                  |> Ui.key (PanelControlKey.entry frame.panel.name field)
                  |> Ui.fillWidth
                  |> Ui.bind (fun bindings ->
                      renderConfigurePanelEditor frame editor change bindings

                      TerminalKeys.configureEditorAccept submit bindings

                      bindings.Bind(KeyPress.Of Key.Down, list))
                  Ui.spans Clip [ [ Ui.span count Style.Default; Ui.decoration " ──" hairline ] ]
                  |> Ui.fixedWidth (TextWidth.measure suffix) ]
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

    let questionIsApproval question (snapshot: ClientSnapshot) =
        let visible =
            match snapshot.active with
            | ActiveSurface.Channel _ -> ClientChannels.currentQuestion snapshot |> Option.map (fun (_, _, q) -> q)
            | ActiveSurface.Session _ -> question

        visible |> Option.exists QuestionSnapshot.isApproval

    let panelTitle (frame: PanelRenderFrame) =
        let state, panel = frame.state, frame.panel

        let title =
            match panel.name with
            | PanelKind.QuickSetup -> "Quick setup"
            | PanelKind.Settings -> "Config"
            | PanelKind.SettingsDetail ->
                match panel.state with
                | PanelState.SettingsDetail(detail, _) ->
                    match detail with
                    | SettingsDetail.Collection collection -> collection.label
                    | SettingsDetail.Hook(group, _) -> group.key + " hooks"
                    | SettingsDetail.Provider name -> defaultArg name "New provider"
                    | SettingsDetail.AddProvider preset -> "Add " + preset.label
                    | SettingsDetail.Mount _ -> "MCP mount"
                    | SettingsDetail.Model false -> "Default model"
                    | SettingsDetail.Model true -> "Classifier model"
                    | SettingsDetail.TokenBudget -> "Token budget"
                    | SettingsDetail.Rules -> "Permission rules"
                    | SettingsDetail.Shell -> "Shell pass_env"
                    | SettingsDetail.SessionProfile _ -> "Choose a profile"
                    | SettingsDetail.Instructions -> "Draft instructions"
                | _ -> "Config"
            | PanelKind.Channels -> "Channels"
            | PanelKind.ChannelDetail ->
                match panel.state with
                | PanelState.ChannelDetail(ChannelDetail.Create(ChannelKind.Group, _, _)) -> "New group"
                | PanelState.ChannelDetail(ChannelDetail.Create(ChannelKind.Dm, _, _)) -> "New DM"
                | PanelState.ChannelDetail(ChannelDetail.Add _) -> "Add channel member"
                | PanelState.ChannelDetail(ChannelDetail.ConfirmDelete _) -> "Delete channel"
                | _ -> "Manage channel"
            | PanelKind.Profiles -> "Profiles"
            | PanelKind.ProfileDetail ->
                match panel.state with
                | PanelState.ProfileDetail ProfileDetail.New -> "New profile"
                | PanelState.ProfileDetail(ProfileDetail.Loading name | ProfileDetail.Edit(name, _) | ProfileDetail.ConfirmDelete name) ->
                    name
                | _ -> "Profile"
            | PanelKind.Sessions -> "Sessions"
            | PanelKind.Tools ->
                let count =
                    ClientState.selectedSession state
                    |> Option.map (fun session -> (ClientState.allowedTools session state).Length)

                match count with
                | Some count -> sprintf "Allowed tools · %d selected" count
                | None -> "Allowed tools"
            | PanelKind.ModelPicker ->
                let provider = ClientState.modelPickerProvider panel state
                let model, _ = ClientState.modelPickerBinding panel state

                let current =
                    match provider, model with
                    | Some provider, Some model -> provider + " / " + model
                    | _, value -> defaultArg value "Not set"

                "Select model · " + current
            | PanelKind.ChoicePicker ->
                match panel.state with
                | PanelState.ChoicePicker picker ->
                    match picker.field with
                    | PanelField.Session SettingField.ReasoningEffort -> "Reasoning effort"
                    | PanelField.SettingsRow SettingsRowId.SessionPermissionMode -> "Permission mode"
                    | PanelField.SettingsRow SettingsRowId.SessionRawPrompt -> "Raw prompt"
                    | PanelField.SettingsRow SettingsRowId.AllowUnsandboxed -> "Allow unsandboxed"
                    | PanelField.Notifications -> "Notifications"
                    | PanelField.Avatar AvatarSettingField.Display -> "Avatar display"
                    | PanelField.Avatar AvatarSettingField.Color -> "Avatar color"
                    | PanelField.Companion CompanionSettingField.Character -> "Companion"
                    | PanelField.Companion CompanionSettingField.Display -> "Companion display"
                    | PanelField.Companion CompanionSettingField.Color -> "Companion color"
                    | PanelField.Companion CompanionSettingField.Emotes -> "Companion emotes"
                    | _ -> "Choose a value"
                | _ -> "Choose a value"
            | PanelKind.BackdropDim -> "Backdrop dim"
            | PanelKind.PathPicker ->
                match panel.state with
                | PanelState.PathPicker picker -> "Choose " + picker.target.label
                | _ -> "Choose path"
            | PanelKind.Context ->
                match panel.state with
                | PanelState.Context(Some value) ->
                    let input = max 0L value.estimated_input
                    let usable = max 0L value.usable_window

                    let percent =
                        if usable > 0L then
                            100M * decimal input / decimal usable
                        else
                            0M

                    "Context · "
                    + percent.ToString("0.#", Globalization.CultureInfo.InvariantCulture)
                    + "% ("
                    + string<int64> input
                    + " / "
                    + string<int64> usable
                    + " usable)"
                | _ -> "Context"
            | PanelKind.Question ->
                let question =
                    match panel.state with
                    | PanelState.Question question -> question
                    | _ -> None

                let visible =
                    if state.activeChannel.IsSome then
                        ClientChannels.currentQuestion state |> Option.map (fun (_, _, q) -> q)
                    else
                        question

                match visible with
                | Some question when QuestionSnapshot.isApproval question ->
                    let call =
                        match state.active with
                        | ActiveSurface.Channel _ ->
                            ClientChannels.currentQuestion state
                            |> Option.bind (fun (sid, _, _) ->
                                ClientState.blockedCalls sid state
                                |> List.tryFind (fun call -> call.call = question.id))
                        | ActiveSurface.Session _ -> ClientState.userApprovalCall question.id state

                    "Approval required"
                    + (call
                       |> Option.map (fun c ->
                           " · "
                           + c.target.name
                           + (c.summary
                              |> Option.bind _.subject
                              |> Option.map ((+) " · ")
                              |> Option.defaultValue ""))
                       |> Option.defaultValue "")
                | _ -> "Question"
            | PanelKind.Notice -> "Alerts"
            | PanelKind.Btw -> "Side question"
            | PanelKind.Help -> "Shortcuts"
            | PanelKind.Close -> "Close session"
            | PanelKind.Leave -> "Leave"
            | PanelKind.Item -> "Message actions"
            | PanelKind.Call -> "Tool call"
            | PanelKind.Rewind -> "Rewind prompt"
            | _ -> panel.name.key.Substring(0, 1).ToUpperInvariant() + panel.name.key.Substring(1)

        let title =
            match state.coveredPanels |> List.tryHead with
            | Some(parent, _) when parent.name = PanelKind.Settings && panel.name <> PanelKind.ModelPicker ->
                "Config · " + title
            | _ -> title

        title

    let renderHeading (frame: PanelRenderFrame) title =
        let state = frame.state
        let panel = frame.panel
        let palette = frame.palette

        let activeCondition =
            state.feedback.current
            |> Option.bind state.feedback.conditions.TryFind
            |> Option.filter (fun c -> not c.dismissed && (c.target.IsNone || c.target = Some state.active.target))
            |> Option.map _.text

        let activeTransient = ClientFeedback.actionTransient state.feedback

        let feedbackSpans loadingSpans =
            match activeCondition with
            | Some msg when panel.name <> PanelKind.Notice && panel.notice <> Some msg ->
                [ TerminalTheme.secondary palette " · "
                  Ui.span ("! " + safeDisplay msg) (TerminalTheme.foreground palette.Attention) ]
            | _ ->
                match activeTransient with
                | Some msg when panel.notice <> Some msg ->
                    if
                        msg.EndsWith("...", StringComparison.Ordinal)
                        || msg.EndsWith("…", StringComparison.Ordinal)
                    then
                        [ TerminalTheme.secondary palette (" · " + safeDisplay msg) ]
                    else
                        [ TerminalTheme.secondary palette " · "
                          Ui.span ("✓ " + safeDisplay msg) (TerminalTheme.foreground palette.Accent) ]
                | _ -> loadingSpans

        [ if panel.name <> PanelKind.Reference then
              let loading =
                  if panel.request.IsSome then
                      [ TerminalTheme.secondary palette " · Loading…" ]
                  else
                      []

              let status =
                  (if panel.name = PanelKind.Btw && panel.request.IsSome then
                       loading
                   else
                       feedbackSpans loading)
                  |> List.map _.Text
                  |> String.concat ""

              let right =
                  match panel.state with
                  | PanelState.Status -> if state.connected then "connected" else "offline"
                  | PanelState.Context(Some value) ->
                      let latest = value.cache_audit |> Option.bind _.latest_hit_rate

                      let rate =
                          match latest with
                          | Some rate -> rate.ToString("0.#%", Globalization.CultureInfo.InvariantCulture)
                          | None when value.spent.input > 0L ->
                              (100M * decimal value.spent.cache_read / decimal value.spent.input)
                                  .ToString("0.#", Globalization.CultureInfo.InvariantCulture)
                              + "%"
                          | None -> "—"

                      "cache " + rate
                  | PanelState.ModelPicker _ ->
                      let _, current = ClientState.modelPickerBinding panel state

                      let effort =
                          match panel.state with
                          | PanelState.ModelPicker(_, selected, _, _) -> selected |> Option.orElse current
                          | _ -> current

                      "effort: "
                      + (effort |> Option.filter ((<>) "") |> Option.defaultValue "default")
                      + " (←/→)"
                  | _ -> ""

              let frame =
                  match panel.state with
                  | PanelState.Question question ->
                      let accent =
                          if questionIsApproval question state then
                              palette.SecondaryAccent
                          else
                              palette.Attention

                      { frame with
                          palette = { palette with Accent = accent } }
                  | _ -> frame

              yield
                  renderRule
                      frame
                      ((if
                            panel.name = PanelKind.Question
                            && questionIsApproval
                                (match panel.state with
                                 | PanelState.Question q -> q
                                 | _ -> None)
                                state
                        then
                            "✦ "
                        else
                            "◇ ")
                       + title
                       + status)
                      right
                  |> Ui.key (panel.name.key + ":heading") ]


    let renderSectionHeader (frame: PanelRenderFrame) (title: string) =
        let palette = frame.palette
        let width = max 1 frame.width
        let titleText = safeDisplay title
        let gap = max 0 (width - TextWidth.measure titleText - 1)

        Ui.spans
            Clip
            [ [ Ui.span
                    titleText
                    (TerminalTheme.foreground palette.Accent
                     |> Style.withAttributes TextAttributes.Bold)
                if gap > 0 then
                    Ui.decoration (" " + String.replicate gap "─") (TerminalTheme.foreground palette.Hairline) ] ]
        |> Ui.fixedHeight 1

    let private valueColor (palette: TerminalPalette) =
        function
        | PanelTone.Accent -> palette.Accent
        | PanelTone.SecondaryAccent -> palette.SecondaryAccent
        | PanelTone.Muted -> palette.Muted
        | PanelTone.Attention -> palette.Attention
        | PanelTone.Error -> palette.Error
        | PanelTone.Foreground -> palette.Foreground

    let renderKvGrid (frame: PanelRenderFrame) (pairs: (string * PanelValue) list) =
        let width = max 1 frame.width
        let labelWidth = min 36 (max 28 (width / 3)) |> min (max 1 (width - 12))

        Ui.vertical
            [ for key, value in pairs do
                  yield
                      Ui.horizontal
                          [ Ui.spans
                                Clip
                                [ [ Ui.span
                                        ("  " + (safeDisplay key).TrimEnd(':'))
                                        (TerminalTheme.foreground frame.palette.Muted) ] ]
                            |> Ui.fixedWidth labelWidth
                            Ui.spans
                                Wrap
                                [ [ Ui.span
                                        (safeDisplay value.text)
                                        (TerminalTheme.foreground (valueColor frame.palette value.tone)) ] ]
                            |> Ui.fillWidth ] ]

    let renderInlineHint (frame: PanelRenderFrame) hint =
        Ui.spans Ellipsis [ [ Ui.span (safeDisplay hint) (TerminalTheme.foreground frame.palette.Muted) ] ]
        |> Ui.fixedHeight 1

    let renderMenuHint (_frame: PanelRenderFrame) hint =
        { PanelContent.empty with
            hint = Some(safeDisplay hint) }

    let renderBlastRadiusBanner (frame: PanelRenderFrame) (headline: string) (detail: string) =
        let palette = frame.palette
        let barChar = "┃ "

        Ui.vertical
            [ Ui.spans
                  Clip
                  [ [ Ui.decoration barChar (TerminalTheme.foreground palette.Attention)
                      Ui.span
                          (safeDisplay headline)
                          (TerminalTheme.foreground palette.Attention
                           |> Style.withAttributes TextAttributes.Bold) ] ]
              if detail <> "" then
                  Ui.spans
                      Clip
                      [ [ Ui.decoration barChar (TerminalTheme.foreground palette.Attention)
                          Ui.span (safeDisplay detail) (TerminalTheme.foreground palette.Muted) ] ] ]
