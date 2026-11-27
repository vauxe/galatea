namespace Galatea.Tui

open System
open Galatea.App.Common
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
        | Editable of (unit -> unit)
        | Subpage of (unit -> unit)
        | Choice of (unit -> unit)
        | ReadOnly

    type private SettingRow =
        { field: PanelField
          label: string
          value: PanelValue
          display: string
          mode: RowMode
          canStep: bool }

    let private settingRow frame field label (raw: string) display canStep =
        let value =
            if canStep then
                panelValue PanelTone.SecondaryAccent ("◂ " + display + " ▸")
            elif raw = "" then
                subdued display
            else
                emphasized display

        let activate () =
            match field with
            | PanelField.Session SettingField.Tools -> renderDispatch frame ClientAction.BrowseTools
            | _ when field.isClosedChoice -> renderDispatch frame (ClientAction.StepSetting(field, 1))
            | _ ->
                match PathPickerTarget.tryCreate field with
                | Some _ -> renderDispatch frame (ClientAction.BrowseSetting field)
                | None -> renderChangePage frame (PanelAction.EditSetting(field, raw))

        { field = field
          label = label
          value = value
          display = display
          mode =
            match field with
            | PanelField.Session SettingField.Tools -> RowMode.Subpage activate
            | _ when field.isClosedChoice -> RowMode.Choice activate
            | _ -> RowMode.Editable activate
          canStep = canStep }

    let private editorLabel =
        function
        | PanelField.Session field -> "Edit · " + field.label + " · Session"
        | PanelField.Default field -> "Edit · " + field.label + " · Global"
        | PanelField.TokenBudget -> "Edit · Token budget"
        | field -> field.key

    let private avatarStatus (state: ClientSnapshot) =
        match state.interaction.avatar with
        | Some live ->
            let mode =
                match live.mode with
                | Galatea.Avatar.AvatarRenderMode.Full -> "Characters"
                | Galatea.Avatar.AvatarRenderMode.Braille -> "Braille"
                | Galatea.Avatar.AvatarRenderMode.Graphics -> "Kitty"
                | Galatea.Avatar.AvatarRenderMode.Sixel -> "Sixel"

            Some("Avatar active · " + mode)
        | None ->
            state.feedback.conditions
            |> Map.toList
            |> List.choose (fun (owner, condition) ->
                match owner with
                | FeedbackOwner.Local(_, ClientOperation.Avatar) -> Some condition
                | _ -> None)
            |> List.sortByDescending _.order
            |> List.tryHead
            |> Option.map _.text
            |> Option.orElseWith (fun () -> state.preferences.avatar |> Option.map (fun _ -> "Avatar unavailable."))

    let private renderRows (frame: PanelRenderFrame) hasSession groups =
        let panel = frame.panel
        let rows = flattenMenuGroups groups

        let trySetting =
            function
            | PanelListRow.Item row -> Some row
            | _ -> None

        let key =
            { panel = panel.name
              slot = PanelListSlot.SettingsFields }

        let focusedRow =
            rows
            |> List.choose trySetting
            |> List.tryFind (fun row -> Some row.field.key = panel.listSelections.TryFind key)
            |> Option.orElseWith (fun () -> rows |> List.tryPick trySetting)

        let describe row =
            let activate =
                match row.mode with
                | RowMode.Editable run
                | RowMode.Subpage run
                | RowMode.Choice run -> run
                | RowMode.ReadOnly -> ignore

            row.field.key, (row.label, row.value), activate

        let list =
            rows
            |> renderGroupedMenuList frame PanelListSlot.SettingsFields describe
            |> Ui.bind (fun bindings ->
                let step delta () =
                    bindings.SelectedListIndex()
                    |> Option.bind (fun index -> List.tryItem index rows)
                    |> Option.bind trySetting
                    |> Option.filter _.canStep
                    |> Option.iter (fun row -> renderDispatch frame (ClientAction.StepSetting(row.field, delta)))

                TerminalKeys.bindPress bindings (KeyPress.Of Key.Left) (step -1)
                TerminalKeys.bindPress bindings (KeyPress.Of Key.Right) (step 1)

                bindings.TryFind(KeyPress.Of Key.Enter)
                |> Option.iter (TerminalKeys.bindPress bindings (KeyPress.Of Key.Space)))

        [ yield list

          for field in Option.toList panel.settingField do
              yield
                  renderPageEntryAccept frame (editorLabel field) field "" (fun () ->
                      renderDispatch frame ClientAction.SubmitInlineSetting)

          if ClientRequests.savingDefaults frame.state then
              yield mutedNote frame "Saving default setting…"

          if frame.state.preferencesPending.IsSome then
              yield mutedNote frame "Saving client preferences…"

          let field =
              panel.settingField
              |> Option.orElseWith (fun () -> focusedRow |> Option.map _.field)

          match field with
          | Some(PanelField.Avatar _) ->
              for status in Option.toList (avatarStatus frame.state) do
                  yield renderMenuHint frame status
          | _ -> ()

          yield
              Ui.spans
                  Ellipsis
                  [ [ Ui.span (rowDescription hasSession field) (TerminalTheme.foreground frame.palette.Foreground) ] ]
              |> Ui.fixedHeight 1

          let hint =
              if panel.settingField.IsSome then
                  "Enter save · Esc cancel"
              else
                  match focusedRow with
                  | Some { mode = RowMode.ReadOnly } -> "↑↓ row · Read only · Esc back"
                  | Some { field = PanelField.Session SettingField.Tools } -> "↑↓ row · Enter choose tools · Esc back"
                  | Some { mode = RowMode.Subpage _ } -> "↑↓ row · Enter open · Esc back"
                  | Some { field = field } when (PathPickerTarget.tryCreate field).IsSome ->
                      "↑↓ row · Enter browse · Esc back"
                  | Some { mode = RowMode.Choice _
                           canStep = true } -> "↑↓ row · ←→/Enter switch · Esc back"
                  | Some { mode = RowMode.Choice _ } -> "↑↓ row · Enter switch · Esc back"
                  | Some { canStep = true } -> "↑↓ row · ←→ apply · Enter edit · Esc back"
                  | Some _ -> "↑↓ row · Enter edit · Esc back"
                  | None -> "Esc back"

          yield renderMenuHint frame hint ]

    let private actionRow field label value mode =
        { field = field
          label = label
          value = plain value
          display = value
          mode = mode
          canStep = false }

    let private detailRow frame field label value detail =
        actionRow
            field
            label
            value
            (RowMode.Subpage(fun () -> renderDispatch frame (ClientAction.Detail(DetailAction.Open detail))))

    let private settingsRow id = PanelField.SettingsRow id

    let private globalDetails frame (settings: SettingsSnapshot option) =
        let config = settings |> Option.map _.config

        let count collection =
            collection
            |> Option.map (List.length >> sprintf "%d")
            |> Option.defaultValue "0"

        let modelSummary missing (model: ModelDto option) =
            model
            |> Option.map (fun dto -> dto.provider + "/" + dto.model)
            |> Option.defaultValue missing

        [ detailRow
              frame
              (settingsRow SettingsRowId.Providers)
              "Providers"
              (config
               |> Option.map (ConfigForms.providers >> Map.count >> string<int>)
               |> Option.defaultValue "0")
              (SettingsDetail.Collection SettingsCollection.Providers)
          detailRow
              frame
              (settingsRow SettingsRowId.DefaultModel)
              "Default model details"
              (config |> Option.bind _.model |> modelSummary "Unset")
              (SettingsDetail.Model false)
          detailRow
              frame
              (settingsRow SettingsRowId.ClassifierModel)
              "Classifier model"
              (config |> Option.bind _.classifier_model |> modelSummary "Same as Session")
              (SettingsDetail.Model true)
          let permissions = config |> Option.bind _.permissions

          detailRow
              frame
              (settingsRow SettingsRowId.GlobalPermissionMode)
              "Default permission mode"
              (permissions
               |> Option.bind _.mode
               |> Option.defaultValue SessionPermissionMode.Auto.key)
              SettingsDetail.PermissionsMode

          for group in [ RuleGroup.Allow; RuleGroup.Ask; RuleGroup.Deny ] do
              let key = group.key

              detailRow
                  frame
                  (settingsRow (SettingsRowId.Permissions group))
                  ("Permissions · " + key)
                  (permissions |> Option.bind (ConfigForms.rules group) |> count)
                  (SettingsDetail.Rules group)

          detailRow
              frame
              (settingsRow SettingsRowId.ShellPassEnv)
              "Shell · pass_env"
              (config |> Option.bind _.shell |> Option.bind _.pass_env |> count)
              SettingsDetail.Shell

          detailRow
              frame
              (settingsRow SettingsRowId.Mcp)
              "MCP mounts"
              (config |> Option.bind _.mcp |> count)
              (SettingsDetail.Collection SettingsCollection.Mcp)

          for group in [ HookGroup.PreToolUse; HookGroup.PostToolUse; HookGroup.Stop ] do
              let key = group.key

              detailRow
                  frame
                  (settingsRow (SettingsRowId.Hooks group))
                  ("Hooks · " + key)
                  (config |> Option.bind _.hooks |> Option.bind (ConfigForms.hooks group) |> count)
                  (SettingsDetail.Collection(SettingsCollection.Hooks group)) ]

    let private conversationGroups (frame: PanelRenderFrame) (settings: SettingsSnapshot option) =
        let state = frame.state
        let view = ClientState.conversation state
        let current = ClientState.selectedSession state
        let row = settingRow frame

        let edit field value =
            renderChangePage frame (PanelAction.EditSetting(field, value))

        let sessionRows =
            [ let model = defaultArg view.model ""

              yield
                  row
                      (PanelField.Session SettingField.Model)
                      "Model"
                      model
                      (if model = "" then "not set" else model)
                      (not (SettingFields.modelChoicesFor view.provider settings).IsEmpty)

              let effort = defaultArg view.effort ""

              yield
                  row
                      (PanelField.Session SettingField.ReasoningEffort)
                      "Reasoning effort"
                      effort
                      (if effort = "" then "default" else effort)
                      true

              yield
                  row
                      (PanelField.Session SettingField.Workdir)
                      "Working directory"
                      view.workdir
                      (if view.workdir = "" then "not set" else view.workdir)
                      false

              let tools =
                  match current with
                  | None -> "Create a Session first"
                  | Some session ->
                      match ClientState.allowedTools session state with
                      | [] -> "None selected"
                      | [ tool ] -> tool
                      | [ first; second ] -> first + ", " + second
                      | tools -> sprintf "%d selected" tools.Length

              match current with
              | None when view.session.IsNone ->
                  yield
                      detailRow
                          frame
                          (PanelField.Session SettingField.Tools)
                          "Allowed tools"
                          (DetailForms.toolsLabel view.setup.tools)
                          SettingsDetail.SessionTools
              | _ -> yield row (PanelField.Session SettingField.Tools) "Allowed tools" "" tools false

              if not (SettingFields.providerChoices settings).IsEmpty then
                  let provider = defaultArg view.provider ""

                  yield
                      row
                          (PanelField.Session SettingField.Provider)
                          "Provider"
                          provider
                          (if provider = "" then "not set" else provider)
                          true

              for session in Option.toList current do
                  let root = ClientState.budgetOwner session state
                  let budget = root |> Option.bind _.budget_limit

                  let display =
                      match root, budget with
                      | Some _, Some value -> string<int64> value
                      | Some _, None -> "No limit"
                      | None, _ -> "Unavailable"

                  yield
                      { field = PanelField.TokenBudget
                        label = "Token budget"
                        value =
                          if budget.IsSome then
                              emphasized display
                          else
                              subdued display
                        display = display
                        canStep = false
                        mode =
                          if session.root = session.session && session.state <> SessionRunState.Closed then
                              RowMode.Editable(fun () ->
                                  edit
                                      PanelField.TokenBudget
                                      (budget |> Option.map string<int64> |> Option.defaultValue ""))
                          else
                              RowMode.Subpage(fun () ->
                                  renderDispatch
                                      frame
                                      (ClientAction.VisitSession(
                                          session.root,
                                          SessionDestination.Panel PanelKind.Settings
                                      ))) }

              let mode = ClientState.permissionMode settings state

              let next =
                  match mode with
                  | SessionPermissionMode.Auto -> SessionPermissionMode.Ask
                  | SessionPermissionMode.Ask -> SessionPermissionMode.Plan
                  | SessionPermissionMode.Plan -> SessionPermissionMode.Bypass
                  | SessionPermissionMode.Bypass -> SessionPermissionMode.Auto

              yield
                  actionRow
                      (settingsRow SettingsRowId.SessionPermissionMode)
                      "Permission mode"
                      mode.key
                      (RowMode.Choice(fun () ->
                          renderDispatch frame (ClientAction.Detail(DetailAction.SetSessionPermission next))))

              if view.session.IsNone then
                  yield
                      detailRow
                          frame
                          (settingsRow SettingsRowId.SessionProfile)
                          "Profile"
                          (defaultArg view.setup.profile "None")
                          (SettingsDetail.SessionProfile [])

                  let raw =
                      view.setup.rawPrompt
                      |> Option.map (fun enabled -> if enabled then "true" else "false")
                      |> Option.defaultValue (
                          if view.setup.profile.IsSome then
                              "From profile"
                          else
                              "false"
                      )

                  yield
                      actionRow
                          (settingsRow SettingsRowId.SessionRawPrompt)
                          "Raw prompt"
                          raw
                          (RowMode.Choice(fun () ->
                              renderDispatch frame (ClientAction.Detail DetailAction.ToggleRawPrompt)))

                  let instructions =
                      view.setup.instructions
                      |> Option.map (Utf8.byteCount >> sprintf "%d bytes")
                      |> Option.defaultValue "None"

                  yield
                      detailRow
                          frame
                          (settingsRow SettingsRowId.SessionInstructions)
                          "Instructions"
                          instructions
                          SettingsDetail.Instructions
              else
                  yield
                      actionRow
                          (settingsRow SettingsRowId.SessionProfile)
                          "Profile"
                          (current |> Option.bind _.profile |> Option.defaultValue "None")
                          RowMode.ReadOnly

                  yield
                      actionRow
                          (settingsRow SettingsRowId.SessionRawPrompt)
                          "Raw prompt"
                          "Set at creation"
                          RowMode.ReadOnly

                  yield
                      actionRow
                          (settingsRow SettingsRowId.SessionInstructions)
                          "Instructions"
                          "Set at creation"
                          RowMode.ReadOnly ]

        let globalRows =
            let saved = settings |> Option.bind _.saved

            let fields =
                [ SettingField.Provider
                  SettingField.Model
                  SettingField.ReasoningEffort
                  match saved |> Option.map _.kind with
                  | Some ProviderKind.ChatGpt -> SettingField.AuthFile
                  | _ -> SettingField.KeyEnvironment
                  SettingField.BaseUrl ]

            [ for field in fields do
                  let raw = SettingFields.savedField field settings

                  let display =
                      if raw <> "" then
                          raw.Replace("\n", ", ")
                      elif saved.IsSome && field = SettingField.ReasoningEffort then
                          "default"
                      else
                          "not set"

                  let key = PanelField.Default field
                  yield row key field.label raw display (not (SettingFields.choices settings key).IsEmpty) ]

        [ "Session", sessionRows; "Global", globalRows @ globalDetails frame settings ]

    let private clientGroups (frame: PanelRenderFrame) =
        let options = frame.state.preferences.avatar

        let fields =
            [ AvatarSettingField.Model
              if options.IsSome then
                  AvatarSettingField.Display ]

        let rows =
            [ for field in fields do
                  yield
                      settingRow
                          frame
                          (PanelField.Avatar field)
                          field.label
                          (AvatarSettingFields.rawValue field options)
                          (AvatarSettingFields.displayValue field options)
                          (not (AvatarSettingFields.choices field).IsEmpty) ]

        let mode = frame.state.preferences.notifications

        let notifications =
            settingRow frame PanelField.Notifications "Notifications" mode.key (NotificationSetting.label mode) true

        [ "Avatar", rows; "Client preferences", [ notifications ] ]

    let view (frame: PanelRenderFrame) settings =
        let query = (ClientEditors.pageText frame.panel PanelField.SettingsFilter "").Trim()
        let hasSession = (ClientState.conversation frame.state).session.IsSome

        let groups =
            conversationGroups frame settings @ clientGroups frame
            |> List.map (fun (title, rows) ->
                title,
                rows
                |> List.filter (fun row ->
                    [ title
                      row.label
                      row.field.key
                      row.display
                      rowDescription hasSession (Some row.field) ]
                    |> List.exists (fun value -> value.Contains(query, StringComparison.OrdinalIgnoreCase))))

        [ if ClientState.modelUnconfigured frame.state then
              yield
                  renderButton frame PanelButton.Add "Quick setup…" (fun () ->
                      renderDispatch frame (ClientAction.OpenPanel PanelKind.QuickSetup))

          if settings |> Option.exists _.restart_required then
              yield renderBlastRadiusBanner frame "Saved MCP mounts are pending. Use /reload to apply them." ""

          yield! renderRows frame hasSession groups ]
