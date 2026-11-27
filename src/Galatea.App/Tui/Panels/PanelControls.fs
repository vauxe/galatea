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

    let kvLabelWidth = 22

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

    let private formatListRow width =
        function
        | PanelRowText.Plain label -> safeDisplay label, None
        | PanelRowText.WithValue(label, value) ->
            let label = safeDisplay label
            let rowCols = max 32 (width - 2)
            let maxValCols = max 10 (rowCols - TextWidth.measure label - 4)
            let text = ClientChrome.abbreviate maxValCols (safeDisplay value.text)
            let gap = max 3 (rowCols - TextWidth.measure label - TextWidth.measure text)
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

    let renderReplaceReader (frame: PanelRenderFrame) key reader =
        let dispatch = renderDispatch frame

        dispatch (ClientAction.SetReader(key, reader))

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

    let buttons values = Ui.flow values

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

        let innerPrompt = if isSearchLike then " ⌕ " else " ▸ "

        let editorElement =
            Ui.editor
                { Editor = editor
                  OnChange = onChange
                  Prompt = innerPrompt
                  PromptStyle = TerminalTheme.foreground palette.Accent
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
                |> Option.iter (fun accept -> TerminalKeys.configureEditorAccept accept bindings))

        if frame.height >= 7 && width >= 18 then
            Ui.border
                { Style = TerminalTheme.foreground palette.Muted
                  FocusedStyle =
                    Some(
                        TerminalTheme.foreground palette.Accent
                        |> Style.withAttributes TextAttributes.Bold
                    )
                  Title = cleanLabel }
                (Ui.pad 0 1 0 0 editorElement |> Ui.fixedHeight 1)
            |> Ui.fixedHeight 3
        else
            let compact = cleanLabel + ":"
            let cellWidth = min (TextWidth.measure compact) (max 1 (width / 3))

            Ui.horizontal [ (text compact).FixedWidth(cellWidth); editorElement ]
            |> Ui.fixedHeight 1

    let private renderField (frame: PanelRenderFrame) onAccept label field value =
        let editor = ClientEditors.panelEditor frame.panel.owner field value frame.state
        let change = renderChange frame

        renderEditorRowWith frame onAccept field label "" editor (fun next ->
            change (PanelAction.SetField(field, next)))

    let renderEntryAccept frame label field value onAccept =
        renderField frame (Some onAccept) label field value

    let renderEntry frame label field value =
        renderField frame None label field value

    let renderPanelEntry (frame: PanelRenderFrame) label field value onAccept =
        let editor = ClientEditors.pageEditor frame.panel field value
        let change = renderChangePage frame

        renderEditorRowWith frame onAccept field label "" editor (fun next ->
            change (PanelAction.SetField(field, next)))

    let renderPageEntryAccept frame label field value onAccept =
        renderPanelEntry frame label field value (Some onAccept)

    let renderMultilineEditor (frame: PanelRenderFrame) label field value =
        let editor = ClientEditors.pageEditor frame.panel field value

        let change next =
            renderChangePage frame (PanelAction.SetField(field, next))

        let editorElement =
            Ui.editor
                { Editor = editor
                  OnChange = change
                  Prompt = " "
                  PromptStyle = TerminalTheme.foreground frame.palette.Accent
                  Placeholder = ""
                  Wrap = true
                  Multiline = true
                  MinimumRows = 5
                  MaximumRows = max 2 (min 8 (frame.height - 6)) }
            |> Ui.key (PanelControlKey.entry frame.panel.name field)
            |> Ui.bind (fun bindings ->
                renderConfigurePanelEditor frame editor change bindings
                TerminalKeys.bindPress bindings (KeyPress.Of Key.Enter) (fun () -> change (editor.Insert "\n")))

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
            | PanelKind.Sessions -> max 1 (height - 9)
            | PanelKind.Search -> max 1 (height - 6)
            | PanelKind.PathPicker -> max 2 (height - 8)
            | PanelKind.Settings ->
                let inlineOpen = panel.settingField.IsSome
                let reserve = if inlineOpen then 14 else 11
                max 3 (height - reserve)
            | PanelKind.ModelPicker -> max 1 (min 7 (height - (if panel.settingField.IsSome then 8 else 5)))
            | PanelKind.Tools -> max 1 (min 10 (height - 8))
            | _ -> max 1 (min 10 (height - 6))

        let listSelections = panel.listSelections
        let rows = max 1 (min listHeight values.Length)

        if values.IsEmpty then
            (mutedNote frame "No matching items.").FixedHeight(rows)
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

            let first = actions |> List.findIndex Option.isSome

            let selected =
                match listSelections.TryFind key with
                | Some saved ->
                    actions
                    |> List.tryFindIndex (Option.exists (fst >> (=) saved))
                    |> Option.defaultValue first
                | None -> first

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
                |> Ui.key key.terminalKey
                |> Ui.bind (fun bindings ->
                    TerminalKeys.configureControl bindings

                    if panel.name = PanelKind.Rewind then
                        for alias, original in [ Key.Left, Key.Down; Key.Right, Key.Up ] do
                            bindings.TryFind(KeyPress.Of original)
                            |> Option.iter (fun action -> TerminalKeys.bindPress bindings (KeyPress.Of alias) action))

            widget.FixedHeight(rows)

    let renderListNamed frame slot values =
        let describe (id, label, activate) = id, PanelRowText.Plain label, activate

        values |> List.map PanelListRow.Item |> renderRows frame slot describe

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
        let prepareReader = frame.prepareReader
        let palette = frame.palette
        let dispatch = renderDispatch frame
        let replaceReader = renderReplaceReader frame
        let contextId = panel.inspection.itemId
        let slotOpt = Some slot
        let displayKey = PanelControlKey.display panel.name slotOpt
        let key = ReaderKey.Panel(panel.owner, panel.name, slotOpt)

        let entry =
            { id = JsonSerializer.Serialize((contextId, title))
              kind = TranscriptKind.Message
              summary = TranscriptSummary.plain (safeDisplay title)
              text = content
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
        prepareReader key layout

        let reader () = frame.currentReader key

        ConversationView.elementFromSnapshot
            displayKey
            palette
            layout
            reader
            (replaceReader key)
            (ClientAction.Copy >> dispatch)
            (fun () -> dispatch (ClientAction.CopySelection key))
            ignore
            ignore
            (ClientAction.OpenLink >> dispatch)
            ignore
            (fun bindings ->
                TerminalKeys.configureNavigation bindings
                bindings.Remove(KeyPress.Of Key.Space)
                bindings.Remove(KeyPress.Of Key.Escape)

                TerminalKeys.bindAction bindings KeyActionId.PanelDismiss (fun () ->
                    renderDispatch frame ClientAction.Escape)

                for keyPress, delta in [ Key.Up, -1; Key.Down, 1 ] do
                    bindings.Bind(
                        KeyPress.Of keyPress,
                        fun () ->
                            let before = (reader ()).Layout(bindings.Bounds.Width, bindings.Bounds.Height)
                            let after = before.MoveCursor(delta, false)

                            if before.Bookmark() = after.Bookmark() then
                                bindings.Focus.FocusVertical delta
                            else
                                replaceReader key after
                    )

                if snapshot.Selection.IsSome then
                    TerminalKeys.bindAction bindings KeyActionId.ConversationClearSelection (fun () ->
                        replaceReader key ((reader ()).ClearSelection())))
        |> fun widget -> widget.FixedHeight(max 1 (min available layout.Rows.Length))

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

    let renderHeading (frame: PanelRenderFrame) =
        let state = frame.state
        let panel = frame.panel
        let palette = frame.palette
        let button = renderButton frame
        let close = renderClose frame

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
              let title =
                  match panel.name with
                  | PanelKind.Settings -> "Config"
                  | PanelKind.SettingsDetail ->
                      match panel.state with
                      | PanelState.SettingsDetail(detail, _) ->
                          match detail with
                          | SettingsDetail.Collection SettingsCollection.Providers -> "Providers"
                          | SettingsDetail.Collection SettingsCollection.Mcp -> "MCP mounts"
                          | SettingsDetail.Collection(SettingsCollection.Hooks group)
                          | SettingsDetail.Hook(group, _) -> group.key + " hooks"
                          | SettingsDetail.Provider name -> defaultArg name "New provider"
                          | SettingsDetail.Mount _ -> "MCP mount"
                          | SettingsDetail.Model false -> "Default model"
                          | SettingsDetail.Model true -> "Classifier model"
                          | SettingsDetail.PermissionsMode -> "Default permission mode"
                          | SettingsDetail.Rules group -> group.key + " rules"
                          | SettingsDetail.Shell -> "Shell pass_env"
                          | SettingsDetail.SessionProfile _ -> "Choose a profile"
                          | SettingsDetail.Instructions -> "Draft instructions"
                          | SettingsDetail.SessionTools -> "Draft allowed tools"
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
                      | PanelState.ProfileDetail(ProfileDetail.Loading name | ProfileDetail.Edit name | ProfileDetail.ConfirmDelete name) ->
                          name
                      | _ -> "Profile"
                  | PanelKind.Sessions -> "Resume chat"
                  | PanelKind.Tools ->
                      let count =
                          ClientState.selectedSession state
                          |> Option.map (fun session -> (ClientState.allowedTools session state).Length)

                      match count with
                      | Some count -> sprintf "Allowed tools · %d selected" count
                      | None -> "Allowed tools"
                  | PanelKind.ModelPicker ->
                      let model, _ = ClientState.modelPickerBinding panel state

                      let scope =
                          if (ClientState.conversation state).session.IsSome then
                              "Session"
                          else
                              "Draft"

                      "Select model · " + scope + " · " + defaultArg model "Default"
                  | PanelKind.PathPicker ->
                      match panel.state with
                      | PanelState.PathPicker picker -> "Choose " + picker.target.label
                      | _ -> "Choose path"
                  | PanelKind.Notice -> "Alerts"
                  | PanelKind.Btw -> "Side question"
                  | PanelKind.Help -> "Shortcuts"
                  | PanelKind.Close -> "Close session"
                  | PanelKind.Leave -> "Leave"
                  | PanelKind.Item -> "Message actions"
                  | PanelKind.Call -> "Tool call"
                  | PanelKind.Rewind -> "Rewind prompt"
                  | _ -> panel.name.key.Substring(0, 1).ToUpperInvariant() + panel.name.key.Substring(1)

              // Pending state and transient confirmations share the title row, so controls below keep their positions
              // when responses arrive and a click cannot land on a shifted control.
              let loading =
                  if panel.notice.IsNone && panel.request.IsSome then
                      [ TerminalTheme.secondary
                            palette
                            (if panel.name = PanelKind.Question then
                                 " · Submitting…"
                             else
                                 " · Loading…") ]
                  else
                      []

              let statusSpans =
                  if panel.name = PanelKind.Btw then
                      loading
                  else
                      feedbackSpans loading

              let emblem =
                  Ui.span
                      "◇ "
                      (TerminalTheme.foreground palette.Accent
                       |> Style.withAttributes TextAttributes.Bold)

              yield
                  (Ui.horizontal
                      [ (Ui.spans
                            Ellipsis
                            [ (emblem :: TerminalTheme.strong palette (safeDisplay title) :: statusSpans) ])
                            .FillWidth()
                        button
                            PanelButton.Back
                            (if panel.name = PanelKind.PathPicker then
                                 "Cancel"
                             else
                                 "Back")
                            close
                        |> Ui.skipVertical ]
                   |> Ui.fixedHeight 1)

              yield
                  (Ui.spans
                      Clip
                      [ [ Ui.span (String.replicate (max 1 frame.width) "─") (TerminalTheme.foreground palette.Hairline) ] ]
                   |> Ui.fixedHeight 1)

              if panel.name <> PanelKind.PathPicker then
                  for n in panel.notice |> Option.toList do
                      let isSuccess = n = ClientFeedback.defaultsSavedNotice
                      let color = if isSuccess then palette.Accent else palette.Attention
                      let prefix = if isSuccess then "✓ " else ""

                      yield Ui.spans Wrap [ [ Ui.span (prefix + safeDisplay n) (TerminalTheme.foreground color) ] ] ]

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
                    Ui.span (" " + String.replicate gap "─") (TerminalTheme.foreground palette.Hairline) ] ]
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
        let palette = frame.palette
        let width = max 1 frame.width

        Ui.vertical
            [ for key, value in pairs do
                  let cleanKey = (safeDisplay key).TrimEnd(':')
                  let keyText = "  " + cleanKey
                  let valStr = safeDisplay value.text
                  let keyStyle = TerminalTheme.foreground palette.Muted
                  let valStyle = TerminalTheme.foreground (valueColor palette value.tone)
                  let availSingle = width - TextWidth.measure keyText - 3

                  if availSingle >= 12 && TextWidth.measure valStr <= availSingle then
                      let gap = max 3 (width - TextWidth.measure keyText - TextWidth.measure valStr)

                      yield
                          Ui.spans
                              Clip
                              [ [ Ui.span keyText keyStyle
                                  Ui.span (String.replicate gap " ") Style.Default
                                  Ui.span valStr valStyle ] ]
                          |> Ui.fixedHeight 1
                  else
                      let paddedKey = "  " + cleanKey.PadRight kvLabelWidth

                      yield
                          Ui.horizontal
                              [ Ui.spans
                                    Clip
                                    [ [ Ui.span paddedKey keyStyle
                                        Ui.span " · " (TerminalTheme.foreground palette.Hairline) ] ]
                                |> Ui.fixedWidth (min (max 16 (width / 2)) (TextWidth.measure paddedKey + 3))
                                Ui.spans Wrap [ [ Ui.span valStr valStyle ] ] |> Ui.fillWidth ] ]

    let renderTabDeck (frame: PanelRenderFrame) (options: (PanelKind * string * bool * (unit -> unit)) list) =
        let palette = frame.palette
        let items = List.toArray options

        let tabsFlow =
            Ui.flow
                [ for idx = 0 to items.Length - 1 do
                      let tab, label, active, action = items[idx]

                      if idx > 0 then
                          yield Ui.text " " |> Ui.fixedWidth 1

                      if active then
                          let activeStyle =
                              { Style.Default with
                                  Foreground = palette.Accent
                                  Background = Color.Default
                                  Attributes = TextAttributes.Bold }

                          yield
                              Ui.styledButton activeStyle ("◂" + safeDisplay label + "▸") action
                              |> Ui.key (PanelControlKey.button frame.panel.name (PanelButton.Tab tab))
                              |> Ui.bind (fun bindings ->
                                  TerminalKeys.configureControl bindings

                                  if items.Length > 1 then
                                      TerminalKeys.bindPress bindings (KeyPress.Of Key.Left) (fun () ->
                                          let _, _, _, prevAction = items[(idx - 1 + items.Length) % items.Length]
                                          prevAction ())

                                      TerminalKeys.bindPress bindings (KeyPress.Of Key.Right) (fun () ->
                                          let _, _, _, nextAction = items[(idx + 1) % items.Length]
                                          nextAction ())

                                  TerminalKeys.bindPress bindings (KeyPress.Of Key.Up) (fun () ->
                                      bindings.Focus.FocusVertical -1)

                                  TerminalKeys.bindPress bindings (KeyPress.Of Key.Down) (fun () ->
                                      bindings.Focus.FocusVertical 1))
                      else
                          let pillText = "[" + safeDisplay label + "]"
                          let pillWidth = TextWidth.measure pillText

                          yield
                              Ui.canvas
                                  { Draw =
                                      fun painter ->
                                          painter.Write(
                                              0,
                                              0,
                                              pillText,
                                              { Style.Default with
                                                  Foreground = palette.Muted
                                                  Background = Color.Default }
                                          )
                                          |> ignore
                                    Measure = fun _ -> 1
                                    Focusable = false }
                              |> Ui.fixedWidth pillWidth
                              |> Ui.fixedHeight 1
                              |> Ui.key (PanelControlKey.button frame.panel.name (PanelButton.Tab tab))
                              |> Ui.bind (fun bindings -> bindings.Click <- Some(fun _ -> action ())) ]

        if frame.width >= 64 && items.Length > 1 then
            let navHint = "←/→ · Alt+←/→"
            let hintW = TextWidth.measure navHint

            Ui.horizontal
                [ tabsFlow |> Ui.fillWidth
                  Ui.spans Clip [ [ Ui.span navHint (TerminalTheme.foreground palette.Muted) ] ]
                  |> Ui.fixedWidth hintW ]
        else
            tabsFlow

    let renderInspectorTabs (frame: PanelRenderFrame) =
        let dispatch = renderDispatch frame

        InspectorDeck.tabs
        |> Array.map (fun (kind, label) ->
            let active = frame.panel.name = kind

            kind,
            label,
            active,
            (fun () ->
                if not active then
                    dispatch (ClientAction.SwitchPanel kind)))
        |> Array.toList
        |> renderTabDeck frame

    let renderMenuHint (frame: PanelRenderFrame) (hint: string) =
        Ui.spans Ellipsis [ [ Ui.span (safeDisplay hint) (TerminalTheme.foreground frame.palette.Muted) ] ]
        |> Ui.fixedHeight 1

    let renderBlastRadiusBanner (frame: PanelRenderFrame) (headline: string) (detail: string) =
        let palette = frame.palette
        let barChar = "┃ "

        Ui.vertical
            [ Ui.spans
                  Clip
                  [ [ Ui.span barChar (TerminalTheme.foreground palette.Attention)
                      Ui.span
                          (safeDisplay headline)
                          (TerminalTheme.foreground palette.Attention
                           |> Style.withAttributes TextAttributes.Bold) ] ]
              if detail <> "" then
                  Ui.spans
                      Clip
                      [ [ Ui.span barChar (TerminalTheme.foreground palette.Attention)
                          Ui.span (safeDisplay detail) (TerminalTheme.foreground palette.Muted) ] ] ]
