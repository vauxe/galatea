namespace Galatea.Tui

open System
open Galatea.App.Common
open Galatea.Avatar
open Galatea.Terminal
open Galatea.Protocol

open PanelControls

module internal SettingsPanel =
    let private rowDescription hasSession =
        function
        | PanelField.Session SettingField.Model -> "Model that answers next in this chat."
        | PanelField.Session SettingField.ReasoningEffort -> "How much the model thinks before replying."
        | PanelField.Session SettingField.Workdir -> "Folder the agent works in."
        | PanelField.Session SettingField.Tools -> "Tools the agent can use in this chat."
        | PanelField.SettingsRow SettingsRowId.SessionPermissionMode -> "When tools require approval in this chat."
        | PanelField.SettingsRow SettingsRowId.Providers -> "Configure API endpoints and provider credentials."
        | PanelField.SettingsRow SettingsRowId.ClassifierModel -> "Model used to review tool approval requests."
        | PanelField.SettingsRow SettingsRowId.PermissionRules -> "Allow, ask, or deny matching tool requests."
        | PanelField.SettingsRow SettingsRowId.AllowUnsandboxed -> "Allow approved shell commands outside the sandbox."
        | PanelField.SettingsRow SettingsRowId.ShellPassEnv -> "Environment variables passed to shell commands."
        | PanelField.SettingsRow SettingsRowId.Mcp -> "Connect external tool servers over HTTP or stdio."
        | PanelField.SettingsRow SettingsRowId.Hooks -> "Run commands before or after tools and when a turn stops."
        | PanelField.BackdropDim -> "Adjust how much panels dim the chat behind them."
        | PanelField.Companion CompanionSettingField.Character -> "Choose the 2D companion character."
        | PanelField.Companion CompanionSettingField.Display -> "Choose how your terminal draws the companion."
        | PanelField.Companion CompanionSettingField.Color -> "Choose full color or theme monochrome for the companion."
        | PanelField.Companion CompanionSettingField.Emotes -> "Toggle companion reactions."
        | PanelField.TokenBudget -> "Total token limit for this chat and its subagents."
        | PanelField.Avatar AvatarSettingField.Model -> "Choose a PMX model or clear it to turn off the avatar."
        | PanelField.Avatar AvatarSettingField.Display -> "Choose how your terminal draws the avatar."
        | PanelField.Avatar AvatarSettingField.Color -> "Choose full color or theme monochrome."
        | PanelField.Notifications -> "Notify when a background session finishes or needs input."
        | PanelField.SettingsRow SettingsRowId.SessionProfile ->
            if hasSession then
                "Profile used to create this chat."
            else
                "Choose a profile for the new chat."
        | PanelField.SettingsRow SettingsRowId.SessionRawPrompt ->
            if hasSession then
                "Raw prompt behavior is fixed at creation."
            else
                "Choose raw prompt behavior for the new chat."
        | PanelField.SettingsRow SettingsRowId.SessionInstructions ->
            if hasSession then
                "Session instructions are fixed at creation."
            else
                "Set instructions for the new chat."
        | _ -> ""

    [<RequireQualifiedAccess>]
    type private RowMode =
        | Choice
        | Subpage of openView: (unit -> unit)
        | Unavailable of openView: (unit -> unit)
        | ReadOnly

    type private SettingRow =
        { field: PanelField
          label: string
          display: string
          mode: RowMode }

    let private row field label display mode =
        { field = field
          label = label
          display = display
          mode = mode }

    let private groups (frame: PanelRenderFrame) (settings: SettingsSnapshot option) =
        let state = frame.state
        let view = ClientState.conversation state
        let current = ClientState.selectedSession state
        let config = settings |> Option.map _.config
        let dispatch = renderDispatch frame
        let sf = PanelField.SettingsRow
        let session = PanelField.Session

        let openDetail detail =
            RowMode.Subpage(fun () -> dispatch (ClientAction.Detail(DetailAction.Open detail)))

        let picker = RowMode.Subpage(fun () -> dispatch ClientAction.OpenModelSettings)

        let path field =
            RowMode.Subpage(fun () -> dispatch (ClientAction.BrowseSetting field))

        let count items =
            items |> Option.map (List.length >> string<int>) |> Option.defaultValue "0"

        let modelSummary missing (model: ModelDto option) =
            model
            |> Option.map (fun model -> model.provider + " / " + model.model)
            |> Option.defaultValue missing

        let permissions = config |> Option.bind _.permissions

        let detail id label value target =
            row (sf id) label value (openDetail target)

        let providers =
            config |> Option.map ConfigForms.providers |> Option.defaultValue Map.empty

        let readiness =
            settings |> Option.map _.provider_readiness |> Option.defaultValue Map.empty

        let choice field label mode =
            row field label (mode |> SettingChoices.label) RowMode.Choice

        let choiceRow field label =
            match ClientSettingsActions.settingChoices field state with
            | Some(current, _) -> choice field label current
            | None -> row field label "Unavailable" RowMode.ReadOnly

        let closed =
            current |> Option.exists (fun session -> session.state = SessionRunState.Closed)

        let allowedTools =
            row
                (session SettingField.Tools)
                "Allowed tools"
                (match current with
                 | None -> DetailForms.toolsLabel view.setup.tools
                 | Some session ->
                     match ClientState.allowedTools session state with
                     | [] -> "None selected"
                     | tools -> sprintf "%d selected" tools.Length)
                (RowMode.Subpage(fun () -> dispatch ClientAction.BrowseTools))

        let collection id (target: SettingsCollection) value =
            detail id target.label value (SettingsDetail.Collection target)

        [ if ClientState.modelUnconfigured state then
              "Setup",
              [ row
                    (sf SettingsRowId.Setup)
                    "Configure provider & model"
                    ""
                    (RowMode.Subpage(fun () -> dispatch (ClientAction.OpenPanel PanelKind.QuickSetup))) ]
          "Session",
          [ row
                (session SettingField.Model)
                "Model"
                (match view.provider, view.model with
                 | Some provider, Some model -> provider + " / " + model
                 | _, model -> defaultArg model "Not set")
                picker
            choiceRow (session SettingField.ReasoningEffort) "Reasoning effort"
            let permission =
                choiceRow (sf SettingsRowId.SessionPermissionMode) "Permission mode"

            if closed then
                { permission with
                    mode = RowMode.ReadOnly }
            else
                permission

            row (session SettingField.Workdir) "Working directory" view.workdir (path (session SettingField.Workdir))

            allowedTools

            if view.session.IsNone then
                row PanelField.TokenBudget "Token budget" "Available after the first message" RowMode.ReadOnly

            for session in Option.toList current do
                let root = ClientState.budgetOwner session state

                row
                    PanelField.TokenBudget
                    "Token budget"
                    (match root, root |> Option.bind _.budget_limit with
                     | Some _, Some value -> string<int64> value
                     | Some _, None -> "No limit"
                     | None, _ -> "Unavailable")
                    (let visit () =
                        dispatch (ClientAction.VisitSession(session.root, SessionDestination.Panel PanelKind.Settings))

                     if root.IsNone then
                         RowMode.Unavailable visit
                     elif session.root = session.session then
                         if closed then
                             RowMode.ReadOnly
                         else
                             openDetail SettingsDetail.TokenBudget
                     else
                         RowMode.Subpage visit)

            row
                (sf SettingsRowId.SessionProfile)
                "Profile"
                (if view.session.IsNone then
                     defaultArg view.setup.profile "None"
                 else
                     current |> Option.bind _.profile |> Option.defaultValue "None")
                (if view.session.IsNone then
                     openDetail (SettingsDetail.SessionProfile [])
                 else
                     RowMode.ReadOnly)

            row
                (sf SettingsRowId.SessionInstructions)
                "Instructions"
                (if view.session.IsSome then
                     "Set at creation"
                 else
                     (view.setup.instructions
                      |> Option.map (Utf8.byteCount >> sprintf "%d bytes")
                      |> Option.defaultValue "None")
                     + " · Ctrl+G $EDITOR")
                (if view.session.IsNone then
                     openDetail SettingsDetail.Instructions
                 else
                     RowMode.ReadOnly)

            if view.session.IsNone then
                choiceRow (sf SettingsRowId.SessionRawPrompt) "Raw prompt"
            else
                row (sf SettingsRowId.SessionRawPrompt) "Raw prompt" "Set at creation" RowMode.ReadOnly ]
          "Providers & extensions",
          [ let providerStatus =
                if providers.IsEmpty then
                    ""
                elif
                    providers
                    |> Map.forall (fun name _ -> readiness.TryFind name |> Option.exists _.credential_present)
                then
                    " · ✓ env"
                else
                    " · ! env"

            collection
                SettingsRowId.Providers
                SettingsCollection.Providers
                (sprintf "%d configured%s" providers.Count providerStatus)

            detail
                SettingsRowId.ClassifierModel
                "Classifier model"
                (config |> Option.bind _.classifier_model |> modelSummary "Same as session")
                (SettingsDetail.Model true)

            detail
                SettingsRowId.PermissionRules
                "Permission rules"
                (ConfigForms.ruleGroups
                 |> List.sumBy (fun group ->
                     permissions
                     |> Option.bind (ConfigForms.rules group)
                     |> Option.map List.length
                     |> Option.defaultValue 0)
                 |> string<int>)
                SettingsDetail.Rules

            choiceRow (sf SettingsRowId.AllowUnsandboxed) "Allow unsandboxed"

            detail
                SettingsRowId.ShellPassEnv
                "Shell pass_env"
                (config |> Option.bind _.shell |> Option.bind _.pass_env |> count)
                SettingsDetail.Shell

            let reload =
                if settings |> Option.exists _.restart_required then
                    " · reload pending"
                else
                    ""

            collection
                SettingsRowId.Mcp
                SettingsCollection.Mcp
                ((config |> Option.map ConfigForms.mounts |> count) + reload)

            let hooks =
                ConfigForms.hookGroups
                |> List.sumBy (fun (group, _) ->
                    config
                    |> Option.map (ConfigForms.hookList group >> List.length)
                    |> Option.defaultValue 0)

            collection SettingsRowId.Hooks SettingsCollection.Hooks (string<int> hooks) ]
          "Client",
          [ row PanelField.BackdropDim "Backdrop dim" (sprintf "%d%%" (ClientState.backdropDim state)) RowMode.Choice
            let model = PanelField.Avatar AvatarSettingField.Model

            row
                model
                "Avatar model"
                (AvatarSettingFields.displayValue AvatarSettingField.Model state.preferences.avatar)
                (path model)

            let companion = state.preferences.companion
            let character = PanelField.Companion CompanionSettingField.Character

            if state.preferences.avatar.IsSome then
                let display = PanelField.Avatar AvatarSettingField.Display

                row
                    display
                    "Avatar display"
                    (AvatarSettingFields.displayValue AvatarSettingField.Display state.preferences.avatar)
                    RowMode.Choice

                let color = PanelField.Avatar AvatarSettingField.Color

                row
                    color
                    "Avatar color"
                    (AvatarSettingFields.displayValue AvatarSettingField.Color state.preferences.avatar)
                    RowMode.Choice

                row character "Companion" "inactive (3D set)" RowMode.ReadOnly
            else
                row
                    character
                    "Companion"
                    (match companion.Mode with
                     | Galatea.Avatar.CompanionMode.Auto ->
                         if state.companionPacks.IsEmpty then
                             "auto (no packs installed)"
                         else
                             "auto (" + defaultArg state.companionCharacter "no matching pack" + ")"
                     | Galatea.Avatar.CompanionMode.Character id -> id
                     | Galatea.Avatar.CompanionMode.Off -> "off")
                    RowMode.Choice

                if companion.Mode <> Galatea.Avatar.CompanionMode.Off then
                    let display = PanelField.Companion CompanionSettingField.Display

                    row display "Companion display" companion.Display.Key RowMode.Choice

                    let color = PanelField.Companion CompanionSettingField.Color
                    row color "Companion color" companion.Color.Key RowMode.Choice

                    let emotes = PanelField.Companion CompanionSettingField.Emotes
                    row emotes "Companion emotes" (if companion.Emotes then "on" else "off") RowMode.Choice

            choiceRow PanelField.Notifications "Notifications" ] ]

    let private filtered frame settings =
        let query = (ClientEditors.pageText frame.panel PanelField.SettingsFilter "").Trim()

        groups frame settings
        |> List.map (fun (title, rows) ->
            title,
            rows
            |> List.filter (fun row ->
                [ title
                  row.label
                  row.field.key
                  row.display
                  rowDescription (ClientState.conversation frame.state).session.IsSome row.field ]
                |> List.exists (fun text -> text.Contains(query, StringComparison.OrdinalIgnoreCase))))

    let heading frame settings =
        let all = groups frame settings |> List.sumBy (snd >> List.length)
        let matched = filtered frame settings |> List.sumBy (snd >> List.length)
        let field = PanelField.SettingsFilter
        let editor = ClientEditors.pageEditor frame.panel field ""

        let slot = PanelListSlot.SettingsFields
        let title = "◇ Config"

        let editing =
            frame.state.focusOrigin.key = Some(PanelControlKey.entry frame.panel.name field)

        if not editing then
            let label =
                if editor.Text = "" then
                    sprintf "◇ Config · %d items" all
                else
                    sprintf "◇ Config · ⌕ %s (%d/%d)" editor.Text matched all

            let hint = "/ filter"
            let label = label + (if frame.panel.request.IsSome then " · Loading…" else "")

            (if
                 editor.Text <> ""
                 && TextWidth.measure label + TextWidth.measure ("[" + hint + "]") + 4 > frame.width
             then
                 Ui.spans
                     Clip
                     [ [ Ui.span (title + " ") (TerminalTheme.foreground frame.palette.Accent)
                         Ui.span (safeDisplay ("⌕ " + editor.Text)) Style.Default ] ]
                 |> Ui.fixedHeight 1
             else
                 renderFilterRule frame field hint (fun width -> renderRule { frame with width = width } label ""))
            |> Ui.key "settings:heading"
        else
            let titleWidth = TextWidth.measure title
            let desiredInput = TextWidth.measure editor.Text + 3
            let remaining = frame.width - titleWidth - desiredInput
            let leftRule = if remaining >= 6 then "── " else ""
            let separator = if remaining >= 3 then " · " else " "

            let prefixWidth =
                min (max 0 (frame.width - 3)) (titleWidth + TextWidth.measure (leftRule + separator))

            let hairline = TerminalTheme.foreground frame.palette.Hairline
            let inputWidth = max 1 (min desiredInput (frame.width - prefixWidth))
            let remaining = max 0 (frame.width - prefixWidth - inputWidth)
            let count = sprintf "(%d/%d)" matched all
            let suffix = if TextWidth.measure count <= remaining then count else ""
            let gap = remaining - TextWidth.measure suffix

            let change next =
                renderChangePage frame (PanelAction.SetField(field, next))

            Ui.horizontal
                [ if prefixWidth > 0 then
                      yield
                          Ui.spans
                              Clip
                              [ [ Ui.decoration leftRule hairline; Ui.span (title + separator) Style.Default ] ]
                          |> Ui.fixedWidth prefixWidth
                  yield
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
                      |> Ui.bind (fun bindings ->
                          renderConfigurePanelEditor frame editor change bindings

                          bindings.Bind(
                              KeyPress.Of Key.Down,
                              fun () -> renderDispatch frame (ClientAction.FocusPanelList slot)
                          )

                          TerminalKeys.configureEditorAccept
                              (fun () -> renderDispatch frame (ClientAction.FocusPanelList slot))
                              bindings)
                      |> Ui.fixedWidth inputWidth
                  if suffix <> "" then
                      yield text suffix |> Ui.fixedWidth (TextWidth.measure suffix)
                  if gap > 1 then
                      yield
                          Ui.spans Clip [ [ Ui.decoration (" " + String.replicate (gap - 1) "─") hairline ] ]
                          |> Ui.fillWidth ]
            |> Ui.fixedHeight 1

    let view (frame: PanelRenderFrame) settings =
        let slot = PanelListSlot.SettingsFields
        let rows = filtered frame settings |> flattenMenuGroups

        let tryRow =
            function
            | PanelListRow.Item row -> Some row
            | _ -> None

        let activate row =
            let select () =
                renderChangePage
                    frame
                    (PanelAction.SelectList(
                        { panel = frame.panel.name
                          slot = slot },
                        row.field.key
                    ))

            match row.mode with
            | RowMode.Choice ->
                select ()
                renderDispatch frame (ClientAction.OpenSettingChoice row.field)
            | RowMode.Subpage openView
            | RowMode.Unavailable openView ->
                select ()
                openView ()
            | RowMode.ReadOnly -> ()

        let describe row =
            let value =
                match row.mode with
                | RowMode.Choice ->
                    let display =
                        ClientChrome.abbreviate (max 0 (menuValueWidth frame.width - 4)) (safeDisplay row.display)

                    panelValue PanelTone.SecondaryAccent ("‹ " + display + " ›")
                | RowMode.Subpage _ -> plain (row.display + " ›")
                | RowMode.Unavailable _ -> subdued (row.display + " ›")
                | RowMode.ReadOnly -> subdued row.display

            row.field.key, (row.label, value), fun () -> activate row

        let condition =
            frame.state.feedback.current
            |> Option.bind frame.state.feedback.conditions.TryFind
            |> Option.filter (fun condition ->
                not condition.dismissed
                && (condition.target.IsNone || condition.target = Some frame.state.active.target)
                && frame.panel.notice <> Some condition.text)

        let listFrame =
            { frame with
                height = frame.height - (if condition.IsSome then 1 else 0) }

        PanelContent.build {

            for condition in Option.toList condition do
                yield renderBlastRadiusBanner frame condition.text ""

            yield
                rows
                |> renderGroupedMenuList listFrame slot describe
                |> (fun element ->
                    if rows.IsEmpty then
                        element |> Ui.focusable |> Ui.key (PanelControlKey.list PanelKind.Settings slot)
                    else
                        element)
                |> (fun element ->
                    match element.Node with
                    | ListBox spec ->
                        element
                        |> Ui.bind (fun bindings ->
                            bindings.ListClick <-
                                Some(fun index args ->
                                    match rows[index], spec.ValueColumns[index] with
                                    | PanelListRow.Item({ mode = RowMode.Choice } as row), Some(start, _) ->
                                        let item = spec.Items[index]
                                        let left = 2 + TextWidth.measure (item.Substring(0, start))
                                        let right = 1 + TextWidth.measure item

                                        if args.LocalColumn = left then
                                            renderDispatch frame (ClientAction.StepSetting(row.field, -1))
                                        elif
                                            args.LocalColumn = right && item.EndsWith("›", StringComparison.Ordinal)
                                        then
                                            renderDispatch frame (ClientAction.StepSetting(row.field, 1))
                                        elif args.LocalColumn > left && args.LocalColumn < right then
                                            activate row

                                        true
                                    | _ -> false))
                    | _ -> element)
                |> Ui.bind (fun bindings ->
                    let selected () =
                        bindings.SelectedListIndex()
                        |> Option.bind (fun i -> List.tryItem i rows)
                        |> Option.bind tryRow

                    let step delta () =
                        selected ()
                        |> Option.iter (fun row ->
                            match row.mode with
                            | RowMode.Choice -> renderDispatch frame (ClientAction.StepSetting(row.field, delta))
                            | _ -> ())

                    bindings.Bind(KeyPress.Of Key.Left, step -1)
                    bindings.Bind(KeyPress.Of Key.Right, step 1)
                    bindings.Bind(KeyPress.Of Key.Space, step 1)

                    bindings.Bind(
                        "/",
                        fun () -> renderDispatch frame (ClientAction.FocusPanelFilter PanelField.SettingsFilter)
                    )

                    let up = bindings.TryFind(KeyPress.Of Key.Up)

                    bindings.Bind(
                        KeyPress.Of Key.Up,
                        fun () ->
                            let first = rows |> List.tryFindIndex (tryRow >> Option.isSome)

                            if bindings.SelectedListIndex() = first then
                                renderDispatch frame (ClientAction.FocusPanelFilter PanelField.SettingsFilter)
                            else
                                up |> Option.iter (fun run -> run ())
                    ))

            let selected =
                let key =
                    { panel = PanelKind.Settings
                      slot = slot }

                rows
                |> List.choose tryRow
                |> List.tryFind (fun row -> Some row.field.key = frame.panel.listSelections.TryFind key)
                |> Option.orElseWith (fun () -> rows |> List.tryPick tryRow)

            let hint =
                match selected, frame.terminalLink, frame.state.preferences.avatar with
                | Some { field = PanelField.Avatar AvatarSettingField.Display },
                  Some link,
                  Some { Display = AvatarDisplay.Auto } ->
                    $"Auto uses chars %s{link}. Images may lag or fail to appear."
                | Some { field = PanelField.Avatar AvatarSettingField.Display },
                  Some link,
                  Some { Display = AvatarDisplay.Kitty | AvatarDisplay.Sixel } ->
                    $"Use chars %s{link}. Images may lag or fail to appear."
                | Some { field = PanelField.Companion(CompanionSettingField.Character | CompanionSettingField.Display) },
                  Some link,
                  None when frame.state.preferences.companion.Mode <> Galatea.Avatar.CompanionMode.Off ->
                    if link = "over SSH/Mosh" then
                        $"Use braille/mono %s{link} to save bandwidth, or ssh -C for SSH."
                    else
                        $"Use braille/mono %s{link} to save bandwidth."
                | Some { mode = RowMode.Choice }, _, _ -> "←→ step · Enter choose · / filter · Esc close"
                | Some { mode = RowMode.ReadOnly }, _, _ -> "Read only · / filter · Esc close"
                | _ -> "↑↓ move · Enter open · / filter · Esc close"

            yield renderMenuHint frame hint
        }

    let choicePicker (frame: PanelRenderFrame) (picker: ChoicePickerState) =
        let act action =
            renderDispatch frame (ClientAction.ChoicePicker action)

        PanelContent.build {
            match ClientSettingsActions.settingChoices picker.field frame.state with
            | Some(_, choices) ->
                for saveDefault in Option.toList picker.saveDefault do
                    yield saveDefaultToggle frame saveDefault (fun () -> act ChoicePickerAction.ToggleDefault)

                yield
                    renderList
                        frame
                        [ for value in choices ->
                              value.key, SettingChoices.label value, fun () -> act (ChoicePickerAction.Confirm value) ]
                    |> Ui.bind (fun bindings ->
                        if picker.saveDefault.IsSome then
                            bindings.Bind(KeyPress.Of Key.Space, fun () -> act ChoicePickerAction.ToggleDefault))

                for selected in
                    selectedListItem frame PanelListSlot.Main (fun (value: ChoiceValue) -> value.key) choices
                    |> Option.toList do
                    let _, description = SettingChoices.describe selected
                    yield mutedNote frame description
            | None -> yield mutedNote frame "This setting is unavailable."

            yield renderMenuHint frame "↑↓ move · Enter apply · Esc cancel"
        }

    let backdropDim (frame: PanelRenderFrame) =
        PanelContent.build {
            yield
                renderPageEntryAccept frame "Percent (0–100)" PanelField.BackdropDim "" (fun () ->
                    renderDispatch frame ClientAction.SubmitBackdropDim)

            yield renderMenuHint frame "Enter save · Esc cancel"
        }
