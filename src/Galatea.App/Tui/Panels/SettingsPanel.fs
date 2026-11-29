namespace Galatea.Tui

open System
open Galatea.App.Common
open Galatea.Avatar
open Galatea.Terminal
open Galatea.Protocol

open PanelControls

module internal SettingsPanel =
    let private rowDescription (hasSession: bool) =
        function
        | Some(PanelField.Session SettingField.Provider) -> "Provider that answers next in this chat."
        | Some(PanelField.Session SettingField.Model) -> "Model that answers next in this chat."
        | Some(PanelField.Session SettingField.ReasoningEffort) -> "How much the model thinks before replying."
        | Some(PanelField.Session SettingField.Workdir) ->
            if hasSession then
                "Folder the agent works in."
            else
                "Folder to start this chat in."
        | Some(PanelField.Session SettingField.Tools) -> "Tools the agent can use in this chat."
        | Some(PanelField.TokenBudget) -> "Total token limit for this chat and its subagents."
        | Some(PanelField.Default SettingField.Provider) -> "Provider for new chats."
        | Some(PanelField.Default SettingField.Model) -> "Model for new chats."
        | Some(PanelField.Default SettingField.ReasoningEffort) -> "How much the model thinks in new chats."
        | Some(PanelField.Default SettingField.KeyEnvironment) -> "Name of the environment variable with your API key."
        | Some(PanelField.Default SettingField.AuthFile) -> "File that stores your OAuth sign-in."
        | Some(PanelField.Default SettingField.BaseUrl) ->
            "HTTPS address for the provider. Leave blank for its default."
        | Some(PanelField.Avatar AvatarSettingField.Model) -> "Choose a PMX model or clear it to turn off the avatar."
        | Some(PanelField.Avatar AvatarSettingField.Display) -> "Choose how your terminal draws the avatar."
        | Some(PanelField.Avatar AvatarSettingField.Color) -> "Choose full color or theme monochrome."
        | Some PanelField.Notifications -> "Notify when a background session finishes or needs input."
        | Some(PanelField.SettingsRow SettingsRowId.Providers) -> "Manage named model providers and their credentials."
        | Some(PanelField.SettingsRow SettingsRowId.DefaultModel) -> "Set the model and token limits for new chats."
        | Some(PanelField.SettingsRow SettingsRowId.ClassifierModel) ->
            "Choose the model that reviews tool permissions in Auto mode."
        | Some(PanelField.SettingsRow SettingsRowId.GlobalPermissionMode) -> "Set the permission mode for new chats."
        | Some(PanelField.SettingsRow(SettingsRowId.Permissions group)) ->
            "Manage tool permission rules in the " + group.key + " group."
        | Some(PanelField.SettingsRow SettingsRowId.ShellPassEnv) ->
            "Choose which environment variables the shell can inherit."
        | Some(PanelField.SettingsRow SettingsRowId.Mcp) -> "Manage MCP tool servers. Saving reloads the mounts."
        | Some(PanelField.SettingsRow(SettingsRowId.Hooks group)) ->
            "Manage commands that run at the " + group.key + " event."
        | Some(PanelField.SettingsRow SettingsRowId.SessionPermissionMode) ->
            "Choose how tools are approved in this chat."
        | Some(PanelField.SettingsRow SettingsRowId.SessionProfile) ->
            if hasSession then
                "Profile used to create this chat."
            else
                "Choose a profile for the new chat."
        | Some(PanelField.SettingsRow SettingsRowId.SessionRawPrompt) ->
            if hasSession then
                "Raw prompt behavior is fixed at creation."
            else
                "Choose whether the new chat uses the raw prompt."
        | Some(PanelField.SettingsRow SettingsRowId.SessionInstructions) ->
            if hasSession then
                "Session instructions are fixed at creation."
            else
                "Set instructions for the new chat."
        | _ -> "Select a setting."

    [<RequireQualifiedAccess>]
    type private RowMode =
        | Choice of step: (int -> unit)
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

        let step field =
            RowMode.Choice(fun delta -> dispatch (ClientAction.StepSetting(field, delta)))

        let openDetail detail =
            RowMode.Subpage(fun () -> dispatch (ClientAction.Detail(DetailAction.Open detail)))

        let picker destination =
            RowMode.Subpage(fun () -> dispatch (ClientAction.OpenModelPicker destination))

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
            config
            |> Option.map (ConfigForms.providers >> Map.count)
            |> Option.defaultValue 0

        let readiness =
            settings |> Option.map _.provider_readiness |> Option.defaultValue Map.empty

        let providerSummary =
            string<int> providers
            + " configured"
            + (if providers = 0 then
                   ""
               elif
                   readiness.Count = providers
                   && readiness |> Map.forall (fun _ value -> value.credential_present)
               then
                   " · ✓ env"
               else
                   " · ! env")

        [ if ClientState.modelUnconfigured state then
              "Setup",
              [ row
                    (PanelField.Default SettingField.Provider)
                    "Configure provider & model"
                    ""
                    (RowMode.Subpage(fun () -> dispatch (ClientAction.OpenPanel PanelKind.QuickSetup))) ]
          "Session",
          [ row
                (session SettingField.Model)
                "Model"
                (defaultArg view.model "not set")
                (picker ModelPickerDestination.SessionOnly)
            row
                (session SettingField.ReasoningEffort)
                "Reasoning effort"
                (defaultArg view.effort "default")
                (step (session SettingField.ReasoningEffort))
            if providers > 1 then
                row
                    (session SettingField.Provider)
                    "Provider"
                    (defaultArg view.provider "not set")
                    (step (session SettingField.Provider))
            row
                (sf SettingsRowId.SessionPermissionMode)
                "Permission mode"
                (ClientState.permissionMode settings state).key
                (step (sf SettingsRowId.SessionPermissionMode))
            row (session SettingField.Workdir) "Working directory" view.workdir (path (session SettingField.Workdir))
            row
                (session SettingField.Tools)
                "Allowed tools"
                (match current with
                 | None -> DetailForms.toolsLabel view.setup.tools
                 | Some session ->
                     match ClientState.allowedTools session state with
                     | [] -> "None selected"
                     | tools -> sprintf "%d selected" tools.Length)
                (if view.session.IsNone then
                     openDetail SettingsDetail.SessionTools
                 else
                     RowMode.Subpage(fun () -> dispatch ClientAction.BrowseTools))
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
                     elif session.root = session.session && session.state <> SessionRunState.Closed then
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
                (sf SettingsRowId.SessionRawPrompt)
                "Raw prompt"
                (if view.session.IsSome then
                     "Set at creation"
                 else
                     view.setup.rawPrompt
                     |> Option.map (fun value -> if value then "true" else "false")
                     |> Option.defaultValue (
                         if view.setup.profile.IsSome then
                             "From profile"
                         else
                             "false"
                     ))
                (if view.session.IsNone then
                     step (sf SettingsRowId.SessionRawPrompt)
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
                     RowMode.ReadOnly) ]
          "Defaults & providers",
          [ detail
                SettingsRowId.Providers
                "Providers"
                providerSummary
                (SettingsDetail.Collection SettingsCollection.Providers)
            row
                (sf SettingsRowId.DefaultModel)
                "Default model"
                (config |> Option.bind _.model |> modelSummary "Unset")
                (picker ModelPickerDestination.DefaultOnly)
            detail
                SettingsRowId.ClassifierModel
                "Classifier model"
                (config |> Option.bind _.classifier_model |> modelSummary "Same as Session")
                (SettingsDetail.Model true)
            row
                (sf SettingsRowId.GlobalPermissionMode)
                "Default permission mode"
                (permissions |> Option.bind _.mode |> Option.defaultValue "auto")
                (step (sf SettingsRowId.GlobalPermissionMode)) ]
          "Permissions & extensions",
          [ for group, label in
                [ RuleGroup.Allow, "Allow rules"
                  RuleGroup.Ask, "Ask rules"
                  RuleGroup.Deny, "Deny rules" ] do
                detail
                    (SettingsRowId.Permissions group)
                    label
                    (permissions |> Option.bind (ConfigForms.rules group) |> count)
                    (SettingsDetail.Rules group)
            detail
                SettingsRowId.ShellPassEnv
                "Shell pass_env"
                (config |> Option.bind _.shell |> Option.bind _.pass_env |> count)
                SettingsDetail.Shell
            detail
                SettingsRowId.Mcp
                "MCP mounts"
                (config |> Option.bind _.mcp |> count)
                (SettingsDetail.Collection SettingsCollection.Mcp)
            for group, label in
                [ HookGroup.PreToolUse, "Pre-tool hooks"
                  HookGroup.PostToolUse, "Post-tool hooks"
                  HookGroup.Stop, "Stop hooks" ] do
                detail
                    (SettingsRowId.Hooks group)
                    label
                    (config |> Option.bind _.hooks |> Option.bind (ConfigForms.hooks group) |> count)
                    (SettingsDetail.Collection(SettingsCollection.Hooks group)) ]
          "Client",
          [ row
                PanelField.Notifications
                "Notifications"
                (match state.preferences.notifications with
                 | NotificationMode.Desktop -> "Desktop (terminal / bell)"
                 | NotificationMode.Bell -> "Bell"
                 | NotificationMode.Off -> "Off")
                (step PanelField.Notifications)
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
                    (step display)

                let color = PanelField.Avatar AvatarSettingField.Color

                row
                    color
                    "Avatar color"
                    (AvatarSettingFields.displayValue AvatarSettingField.Color state.preferences.avatar)
                    (step color)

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
                    (step character)

                if companion.Mode <> Galatea.Avatar.CompanionMode.Off then
                    let display = PanelField.Companion CompanionSettingField.Display

                    row display "Companion display" companion.Display.Key (step display)

                    let color = PanelField.Companion CompanionSettingField.Color
                    row color "Companion color" companion.Color.Key (step color)

                    let emotes = PanelField.Companion CompanionSettingField.Emotes
                    row emotes "Companion emotes" (if companion.Emotes then "on" else "off") (step emotes) ] ]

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
                  rowDescription (ClientState.conversation frame.state).session.IsSome (Some row.field) ]
                |> List.exists (fun text -> text.Contains(query, StringComparison.OrdinalIgnoreCase))))

    let heading frame settings =
        let all = groups frame settings |> List.sumBy (snd >> List.length)
        let matched = filtered frame settings |> List.sumBy (snd >> List.length)
        let field = PanelField.SettingsFilter
        let editor = ClientEditors.pageEditor frame.panel field ""

        let editing =
            frame.state.focusOrigin.key = Some(PanelControlKey.entry frame.panel.name field)

        if not editing then
            let title =
                if editor.Text = "" then
                    sprintf "◇ Config · %d items" all
                else
                    sprintf "◇ Config · ⌕ %s (%d/%d)" editor.Text matched all

            let title = title + (if frame.panel.request.IsSome then " · Loading…" else "")

            renderFilterRule frame field "/ filter" (fun width -> renderRule { frame with width = width } title "")
            |> Ui.key "settings:heading"
        else
            let prefix = "◇ Config · "
            let prefixWidth = 3 + TextWidth.measure prefix
            let hairline = TerminalTheme.foreground frame.palette.Hairline
            let suffix = sprintf " (%d/%d) " matched all
            let hint = " ──"

            let inputWidth =
                max
                    1
                    (min
                        (TextWidth.measure editor.Text + 3)
                        (frame.width - (prefixWidth + TextWidth.measure (suffix + hint)) - 1))

            let gap =
                max 0 (frame.width - (prefixWidth + TextWidth.measure (suffix + hint)) - inputWidth)

            let change next =
                renderChangePage frame (PanelAction.SetField(field, next))

            Ui.horizontal
                [ Ui.spans Clip [ [ Ui.decoration "── " hairline; Ui.span prefix Style.Default ] ]
                  |> Ui.fixedWidth prefixWidth
                  Ui.editor
                      { Editor = editor
                        OnChange = change
                        Prompt = "⌕ "
                        PromptStyle = TerminalTheme.foreground frame.palette.Accent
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
                          fun () ->
                              bindings.Focus.Focus(
                                  PanelControlKey.list PanelKind.Settings PanelListSlot.SettingsFields
                              )
                      ))
                  |> Ui.fixedWidth inputWidth
                  text suffix |> Ui.fixedWidth (TextWidth.measure suffix)
                  Ui.spans Clip [ [ Ui.decoration (String.replicate gap "─" + hint) hairline ] ]
                  |> Ui.fillWidth ]
            |> Ui.fixedHeight 1

    let view (frame: PanelRenderFrame) settings =
        let rows = filtered frame settings |> flattenMenuGroups

        let tryRow =
            function
            | PanelListRow.Item row -> Some row
            | _ -> None

        let activate row =
            match row.mode with
            | RowMode.Choice step -> step 1
            | RowMode.Subpage openView
            | RowMode.Unavailable openView -> openView ()
            | RowMode.ReadOnly -> ()

        let describe row =
            let value =
                match row.mode with
                | RowMode.Choice _ ->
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

            if settings |> Option.exists _.restart_required then
                yield renderBlastRadiusBanner frame "Saved MCP mounts are pending. Use /reload to apply them." ""

            yield
                rows
                |> renderGroupedMenuList listFrame PanelListSlot.SettingsFields describe
                |> (fun element ->
                    if rows.IsEmpty then
                        element
                        |> Ui.focusable
                        |> Ui.key (PanelControlKey.list PanelKind.Settings PanelListSlot.SettingsFields)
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
                                    | PanelListRow.Item { mode = RowMode.Choice step }, Some(start, _) ->
                                        let previous = 2 + TextWidth.measure (spec.Items[index].Substring(0, start))
                                        step (if args.LocalColumn = previous then -1 else 1)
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
                            | RowMode.Choice step -> step delta
                            | _ -> ())

                    bindings.Bind(KeyPress.Of Key.Left, step -1)
                    bindings.Bind(KeyPress.Of Key.Right, step 1)
                    bindings.Bind(KeyPress.Of Key.Space, fun () -> selected () |> Option.iter activate)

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
                      slot = PanelListSlot.SettingsFields }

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
                | Some { mode = RowMode.Choice _ }, _, _ -> "↑↓ move · ←→/Enter change · / filter · Esc close"
                | Some { mode = RowMode.ReadOnly }, _, _ -> "↑↓ move · Read only · / filter · Esc close"
                | _ -> "↑↓ move · Enter open · / filter · Esc close"

            yield renderMenuHint frame hint
        }
