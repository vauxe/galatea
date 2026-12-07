namespace Galatea.Tui

open System
open Galatea.App.Common
open Galatea.Avatar
open Galatea.Terminal
open Galatea.Protocol

open PanelWidgets

module internal SettingsPanel =
    let private rowDescription hasSession =
        function
        | FormField.Session SettingField.Model -> "Model for this chat and new chats."
        | FormField.Session SettingField.ReasoningEffort -> "Reasoning depth for this chat and new chats."
        | FormField.Session SettingField.Workdir -> "Folder the agent works in."
        | FormField.Session SettingField.Tools -> "Tools the agent can use in this chat."
        | FormField.SettingsRow SettingsRowId.SessionPermissionMode -> "Approval mode for this chat and new chats."
        | FormField.SettingsRow SettingsRowId.Providers -> "Configure API endpoints and provider credentials."
        | FormField.SettingsRow SettingsRowId.ClassifierModel -> "Model used to review tool approval requests."
        | FormField.SettingsRow SettingsRowId.PermissionRules -> "Allow, ask, or deny matching tool requests."
        | FormField.SettingsRow SettingsRowId.AllowUnsandboxed -> "Allow approved shell commands outside the sandbox."
        | FormField.SettingsRow SettingsRowId.ShellPassEnv -> "Environment variables passed to shell commands."
        | FormField.SettingsRow SettingsRowId.Mcp -> "Connect external tool servers over HTTP or stdio."
        | FormField.SettingsRow SettingsRowId.Hooks -> "Run commands before or after tools and when a turn stops."
        | FormField.BackdropDim -> "Adjust how much panels dim the chat behind them."
        | FormField.Companion CompanionSettingField.Character -> "Choose the 2D companion character."
        | FormField.Companion CompanionSettingField.Display -> "Choose how your terminal draws the companion."
        | FormField.Companion CompanionSettingField.Color -> "Choose full color or theme monochrome for the companion."
        | FormField.Companion CompanionSettingField.Emotes -> "Toggle companion reactions."
        | FormField.TokenBudget -> "Total token limit for this chat and its subagents."
        | FormField.Avatar AvatarSettingField.Model -> "Choose a PMX model or clear it to turn off the avatar."
        | FormField.Avatar AvatarSettingField.Display -> "Choose how your terminal draws the avatar."
        | FormField.Avatar AvatarSettingField.Color -> "Choose full color or theme monochrome."
        | FormField.Theme -> "Choose the interface palette and canvas."
        | FormField.Notifications -> "Notify when a background session finishes or needs input."
        | FormField.SettingsRow SettingsRowId.SessionProfile ->
            if hasSession then
                "Profile used to create this chat."
            else
                "Choose a profile for the new chat."
        | FormField.SettingsRow SettingsRowId.SessionRawPrompt ->
            if hasSession then
                "Raw prompt behavior is fixed at creation."
            else
                "Choose raw prompt behavior for the new chat."
        | FormField.SettingsRow SettingsRowId.SessionInstructions ->
            if hasSession then
                "Session instructions are fixed at creation."
            else
                "Set instructions for the new chat."
        | _ -> ""

    [<RequireQualifiedAccess>]
    [<NoEquality; NoComparison>]
    type private RowMode =
        | Choice of PanelTone
        | Subpage of openView: (unit -> unit)
        | Unavailable of openView: (unit -> unit)
        | ReadOnly

    [<NoEquality; NoComparison>]
    type private SettingRow =
        {
            field: FormField
            label: string
            display: string
            mode: RowMode
        }

    let private row field label display mode =
        {
            field = field
            label = label
            display = display
            mode = mode
        }

    let private groups (frame: PanelRenderFrame) (settings: SettingsSnapshot option) =
        let state = frame.state
        let view = ClientState.conversation state
        let current = ClientState.selectedSession state
        let config = settings |> Option.map _.config
        let dispatch = renderDispatch frame
        let choose = send frame << PanelMsg.Config << ListInput.Invoke
        let sf = FormField.SettingsRow
        let session = FormField.Session

        let openDetail detail =
            RowMode.Subpage(fun () -> choose (SettingsMsg.OpenDetail detail))

        let picker = RowMode.Subpage(fun () -> choose SettingsMsg.OpenModelPicker)

        let path field =
            RowMode.Subpage(fun () -> choose (SettingsMsg.BrowsePath field))

        let count items =
            items |> Option.map (List.length >> string<int>) |> Option.defaultValue "0"

        let modelSummary missing (model: ModelDto option) =
            model
            |> Option.map (fun model -> model.provider + " / " + model.model)
            |> Option.defaultValue missing

        let permissions = config |> Option.bind _.permissions

        let detail id label value target =
            match settings with
            | Some _ -> row (sf id) label value (openDetail target)
            | None ->
                row
                    (sf id)
                    label
                    (if frame.panel.request.IsSome then
                         "Loading…"
                     else
                         "Unavailable")
                    RowMode.ReadOnly

        let providers =
            config |> Option.map ConfigForms.providers |> Option.defaultValue Map.empty

        let readiness =
            settings |> Option.map _.provider_readiness |> Option.defaultValue Map.empty

        let defaultChoice = RowMode.Choice PanelTone.SecondaryAccent

        let choice field label mode =
            row field label (mode |> SettingChoices.label state.customThemes) defaultChoice

        let choiceRow field label =
            match SettingsActions.settingChoices field state with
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
                     | tools -> $"{tools.Length} selected")
                (RowMode.Subpage(fun () -> choose SettingsMsg.OpenTools))

        let collection id (target: SettingsCollection) value =
            detail id target.label value (SettingsDetail.Collection target)

        [
            "Session",
            [
                row
                    (session SettingField.Model)
                    "Model"
                    (match (view.Provider(state.sessions)), (view.Model(state.sessions)) with
                     | Some provider, Some model -> provider + " / " + model
                     | _, model -> defaultArg model "Not set")
                    picker
                let field = session SettingField.ReasoningEffort

                match SettingsActions.conversationReasoning state with
                | ReasoningSupport.Supported(levels, _), Some effort when not (List.contains effort levels) ->
                    row field "Reasoning effort" (effort + " (unsupported)") (RowMode.Choice PanelTone.Attention)
                | ReasoningSupport.Supported(_, preferred), effort ->
                    let value = defaultArg effort preferred

                    row
                        field
                        "Reasoning effort"
                        value
                        (RowMode.Choice(PanelTone.Styled(TerminalTheme.reasoningEffortStyle frame.palette value)))
                | ReasoningSupport.Unsupported, _ -> row field "Reasoning effort" "Not supported" RowMode.ReadOnly
                | ReasoningSupport.Unknown, effort ->
                    row field "Reasoning effort" (defaultArg effort "Manual") (openDetail SettingsDetail.SessionEffort)

                let permission =
                    choiceRow (sf SettingsRowId.SessionPermissionMode) "Permission mode"

                if closed then
                    { permission with
                        mode = RowMode.ReadOnly
                    }
                else
                    permission

                row
                    (session SettingField.Workdir)
                    "Working directory"
                    (view.Workdir(state.sessions))
                    (path (session SettingField.Workdir))

                allowedTools

                if view.session.IsNone then
                    row FormField.TokenBudget "Token budget" "Available after the first message" RowMode.ReadOnly

                for session in Option.toList current do
                    let root = ClientState.budgetOwner session state

                    row
                        FormField.TokenBudget
                        "Token budget"
                        (match root, root |> Option.bind _.budget_limit with
                         | Some _, Some value -> string<int64> value
                         | Some _, None -> "No limit"
                         | None, _ -> "Unavailable")
                        (let visit () =
                            dispatch (
                                ClientAction.VisitSession(session.root, SessionDestination.Panel PanelKind.Settings)
                            )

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
                          |> Option.map (Utf8.byteCount >> (fun value1 -> $"{value1} bytes"))
                          |> Option.defaultValue "None")
                         + " · Ctrl+G $EDITOR")
                    (if view.session.IsNone then
                         openDetail SettingsDetail.Instructions
                     else
                         RowMode.ReadOnly)

                if view.session.IsNone then
                    choiceRow (sf SettingsRowId.SessionRawPrompt) "Raw prompt"
                else
                    row (sf SettingsRowId.SessionRawPrompt) "Raw prompt" "Set at creation" RowMode.ReadOnly
            ]
            if state.connected && settings.IsSome then
                "Setup",
                [
                    row
                        (sf SettingsRowId.Setup)
                        "Configure provider & model"
                        ""
                        (RowMode.Subpage(fun () -> choose SettingsMsg.OpenSetup))
                ]
            "Providers & extensions",
            [
                let providerStatus =
                    if providers.IsEmpty then
                        ""
                    elif
                        providers
                        |> Map.forall (fun name _ -> readiness.TryFind name |> Option.exists _.credential_present)
                    then
                        " · ✓ ready"
                    else
                        " · ! auth"

                collection
                    SettingsRowId.Providers
                    SettingsCollection.Providers
                    ($"{providers.Count} configured{providerStatus}")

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

                collection SettingsRowId.Hooks SettingsCollection.Hooks (string<int> hooks)
            ]
            "Client",
            [
                choiceRow FormField.Theme "Theme"
                row FormField.BackdropDim "Backdrop dim" ($"{(ClientState.backdropDim state)}%%") defaultChoice
                let model = FormField.Avatar AvatarSettingField.Model

                row
                    model
                    "Avatar model"
                    (AvatarSettingFields.displayValue AvatarSettingField.Model state.preferences.avatar)
                    (path model)

                let companion = state.preferences.companion
                let character = FormField.Companion CompanionSettingField.Character

                if state.preferences.avatar.IsSome then
                    let display = FormField.Avatar AvatarSettingField.Display

                    row
                        display
                        "Avatar display"
                        (AvatarSettingFields.displayValue AvatarSettingField.Display state.preferences.avatar)
                        defaultChoice

                    let color = FormField.Avatar AvatarSettingField.Color

                    row
                        color
                        "Avatar color"
                        (AvatarSettingFields.displayValue AvatarSettingField.Color state.preferences.avatar)
                        defaultChoice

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
                                 "auto ("
                                 + defaultArg
                                     (DirectorInput.resolveCompanion state |> Option.map _.Id)
                                     "no matching pack"
                                 + ")"
                         | Galatea.Avatar.CompanionMode.Character id ->
                             if List.exists (fun (pack: CompanionPack) -> pack.Id = id) state.companionPacks then
                                 id
                             else
                                 id + " (not installed)"
                         | Galatea.Avatar.CompanionMode.Off -> "off")
                        defaultChoice

                    if companion.Mode <> Galatea.Avatar.CompanionMode.Off then
                        let display = FormField.Companion CompanionSettingField.Display

                        row display "Companion display" companion.Display.Key defaultChoice

                        let color = FormField.Companion CompanionSettingField.Color
                        row color "Companion color" companion.Color.Key defaultChoice

                        let emotes = FormField.Companion CompanionSettingField.Emotes
                        row emotes "Companion emotes" (if companion.Emotes then "on" else "off") defaultChoice

                choiceRow FormField.Notifications "Notifications"
            ]
        ]

    let private filtered frame settings =
        let query = (ClientEditors.pageText frame.panel FormField.SettingsFilter "").Trim()

        groups frame settings
        |> List.map (fun (title, rows) ->
            title,
            rows
            |> List.filter (fun row ->
                [
                    title
                    row.label
                    row.field.key
                    row.display
                    rowDescription (ClientState.conversation frame.state).session.IsSome row.field
                ]
                |> List.exists (fun text -> text.Contains(query, StringComparison.OrdinalIgnoreCase))))

    let heading frame settings =
        let all = groups frame settings |> List.sumBy (snd >> List.length)
        let matched = filtered frame settings |> List.sumBy (snd >> List.length)
        let field = FormField.SettingsFilter
        let editor = ClientEditors.pageEditor frame.panel field ""

        let slot = PanelList.SettingsFields
        let title = "◇ Config"

        let editing = frame.state.focusOrigin.key = Some(entryKey frame.panel field)

        if not editing then
            let label =
                if editor.Text = "" then
                    $"◇ Config · {all} items"
                else
                    $"◇ Config · ⌕ {editor.Text} ({matched}/{all})"

            let hint = "/ filter"

            (if
                 editor.Text <> ""
                 && TextWidth.measure label + TextWidth.measure ("[" + hint + "]") + 4 > frame.width
             then
                 Ui.spans
                     Clip
                     [
                         [
                             Ui.span (title + " ") (TerminalTheme.foreground frame.palette.Accent)
                             Ui.span (safeDisplay ("⌕ " + editor.Text)) Style.Default
                         ]
                     ]
                 |> Ui.fixedHeight 1
             else
                 renderFilterRule frame field hint (fun width -> renderRule { frame with width = width } label ""))
            |> Ui.key (frame.panel.ControlKey "settings:heading")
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
            let count = $"({matched}/{all})"
            let suffix = if TextWidth.measure count <= remaining then count else ""
            let gap = remaining - TextWidth.measure suffix

            let change next =
                renderChangePage frame (PanelAction.SetField(field, next))

            Ui.horizontal
                [
                    if prefixWidth > 0 then
                        yield
                            Ui.spans
                                Clip
                                [
                                    [ Ui.decoration leftRule hairline; Ui.span (title + separator) Style.Default ]
                                ]
                            |> Ui.fixedWidth prefixWidth
                    yield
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
                        |> Ui.bind (fun bindings ->
                            renderConfigurePanelEditor frame editor change bindings

                            bindings.Bind(
                                KeyPress.Of Key.Down,
                                fun () -> renderDispatch frame (ClientAction.FocusPanelList slot)
                            )

                            TerminalKeys.configureEditorAccept
                                (fun () -> renderDispatch frame (ClientAction.FocusPanelList slot))
                                bindings)
                        |> TerminalTheme.inputWell frame.palette
                        |> Ui.fixedWidth inputWidth
                    if suffix <> "" then
                        yield text suffix |> Ui.fixedWidth (TextWidth.measure suffix)
                    if gap > 1 then
                        yield
                            Ui.spans Clip [ [ Ui.decoration (" " + String.replicate (gap - 1) "─") hairline ] ]
                            |> Ui.fillWidth
                ]
            |> Ui.fixedHeight 1

    let view (frame: PanelRenderFrame) (local: SettingsModel) =
        let settings = frame.state.conversationDefaults
        let select = ListInput.Select >> PanelMsg.Config >> send frame
        let slot = PanelList.SettingsFields
        let rows = filtered frame settings |> flattenMenuGroups

        let tryRow =
            function
            | PanelListRow.Item row -> Some row
            | _ -> None

        let activate row =
            match row.mode with
            | RowMode.Choice _ ->
                select row.field.key
                send frame (PanelMsg.Config(ListInput.Invoke(SettingsMsg.Choose row.field)))
            | RowMode.Subpage openView
            | RowMode.Unavailable openView ->
                select row.field.key
                openView ()
            | RowMode.ReadOnly -> ()

        let valueWidth =
            rows
            |> Seq.choose (tryRow >> Option.map _.label)
            |> menuLabelWidth frame.width
            |> menuValueWidth frame.width

        let describe row =
            let value =
                match row.mode with
                | RowMode.Choice tone ->
                    let display =
                        ClientChrome.abbreviate (max 0 (valueWidth - 4)) (safeDisplay row.display)

                    panelValue tone ("‹ " + display + " ›")
                | RowMode.Subpage _ -> plain (row.display + " ›")
                | RowMode.Unavailable _ -> subdued (row.display + " ›")
                | RowMode.ReadOnly -> subdued row.display

            row.field.key, (row.label, value), fun () -> activate row

        PanelContent.build {
            yield
                rows
                |> renderGroupedMenuList frame slot local.selected select frame.height describe
                |> (fun element ->
                    if rows.IsEmpty then
                        element |> Ui.focusable |> Ui.key (frame.panel.listViewKey slot)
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
                                    | PanelListRow.Item({ mode = RowMode.Choice _ } as row), Some(start, _) ->
                                        let item = spec.Items[index]
                                        let left = 2 + TextWidth.measureSpan (item.AsSpan(0, start))
                                        let right = 1 + TextWidth.measure item

                                        if args.LocalColumn = left then
                                            send
                                                frame
                                                (PanelMsg.Config(ListInput.Invoke(SettingsMsg.Step(row.field, -1))))
                                        elif
                                            args.LocalColumn = right && item.EndsWith("›", StringComparison.Ordinal)
                                        then
                                            send
                                                frame
                                                (PanelMsg.Config(ListInput.Invoke(SettingsMsg.Step(row.field, 1))))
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
                            | RowMode.Choice _ ->
                                send frame (PanelMsg.Config(ListInput.Invoke(SettingsMsg.Step(row.field, delta))))
                            | _ -> ())

                    bindings.Bind(KeyPress.Of Key.Left, step -1)
                    bindings.Bind(KeyPress.Of Key.Right, step 1)
                    bindings.Bind(KeyPress.Of Key.Space, step 1)

                    bindings.Bind(
                        "/",
                        fun () -> renderDispatch frame (ClientAction.FocusPanelFilter FormField.SettingsFilter)
                    )

                    let up = bindings.TryFind(KeyPress.Of Key.Up)

                    bindings.Bind(
                        KeyPress.Of Key.Up,
                        fun () ->
                            let first = rows |> List.tryFindIndex (tryRow >> Option.isSome)

                            if bindings.SelectedListIndex() = first then
                                renderDispatch frame (ClientAction.FocusPanelFilter FormField.SettingsFilter)
                            else
                                up |> Option.iter (fun run -> run ())
                    ))

            let selected =
                rows
                |> List.choose tryRow
                |> List.tryFind (fun row -> Some row.field.key = local.selected)
                |> Option.orElseWith (fun () -> rows |> List.tryPick tryRow)

            let hint =
                match selected, frame.terminalLink, frame.state.preferences.avatar with
                | Some {
                           field = FormField.Avatar AvatarSettingField.Display
                       },
                  Some link,
                  Some { Display = AvatarDisplay.Auto } ->
                    $"Auto uses chars %s{link}. Images may lag or fail to appear."
                | Some {
                           field = FormField.Avatar AvatarSettingField.Display
                       },
                  Some link,
                  Some {
                           Display = AvatarDisplay.Kitty | AvatarDisplay.Sixel
                       } -> $"Use chars %s{link}. Images may lag or fail to appear."
                | Some {
                           field = FormField.Companion(CompanionSettingField.Character | CompanionSettingField.Display)
                       },
                  Some link,
                  None when frame.state.preferences.companion.Mode <> Galatea.Avatar.CompanionMode.Off ->
                    if link = "over SSH/Mosh" then
                        $"Use braille/mono %s{link} to save bandwidth, or ssh -C for SSH."
                    else
                        $"Use braille/mono %s{link} to save bandwidth."
                | Some { mode = RowMode.Choice _ }, _, _ -> "←→ step · Enter choose · / filter"
                | Some { mode = RowMode.ReadOnly }, _, _ -> "Read only · / filter"
                | _ -> "↑↓ move · Enter open · / filter"

            yield renderMenuHint frame hint
        }

    let presentation (frame: PanelRenderFrame) width (local: SettingsModel) =
        let settings = frame.state.conversationDefaults
        let header = PanelHeader.FilterBar(heading { frame with width = width } settings)

        view frame local |> PanelWidgets.present PanelSurface.Sheet header "" ignore
