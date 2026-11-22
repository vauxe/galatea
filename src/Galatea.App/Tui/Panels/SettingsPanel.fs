namespace Galatea.Tui

open System
open Galatea.App.Common
open Galatea.Terminal
open Galatea.Protocol

open PanelControls

module internal SettingsPanel =
    let private rowDescription (hasSession: bool) =
        function
        | Some(PanelField.Session SettingField.Model) -> "Active model for this Session; takes effect on the next turn."
        | Some(PanelField.Session SettingField.ReasoningEffort) ->
            "Thinking depth for this Session (default uses the model standard)."
        | Some(PanelField.Session SettingField.Workdir) ->
            if hasSession then
                "Workspace directory bound to this Session."
            else
                "Workspace directory bound when starting this conversation."
        | Some(PanelField.Session SettingField.Tools) -> "Choose the tools this Session can call."
        | Some(PanelField.TokenBudget) -> "Maximum total tokens shared by this root Session and its subagents."
        | Some(PanelField.Default SettingField.Kind) ->
            "Default provider protocol saved to config.json (restart backend to apply)."
        | Some(PanelField.Default SettingField.Model) ->
            "Default model for new Sessions in config.json (restart backend to apply)."
        | Some(PanelField.Default SettingField.ReasoningEffort) ->
            "Default thinking depth in config.json (restart backend to apply)."
        | Some(PanelField.Default SettingField.KeyEnvironment) ->
            "Environment variable name holding your API key (e.g. OPENAI_API_KEY)."
        | Some(PanelField.Default SettingField.AuthFile) ->
            "Absolute path to OAuth token file (used by openai-chatgpt only)."
        | Some(PanelField.Default SettingField.BaseUrl) ->
            "HTTPS API endpoint in config.json (leave blank for provider default)."
        | Some(PanelField.Avatar AvatarSettingField.Model) ->
            "PMX 2.0 model saved to tui.json. Clear to disable the avatar."
        | Some(PanelField.Avatar AvatarSettingField.Motion) ->
            "Choose off, authored PMX physics, or a .vmd or .json file."
        | Some(PanelField.Avatar AvatarSettingField.Layout) -> "Split, cinema, or full stage."
        | Some(PanelField.Avatar AvatarSettingField.Display) ->
            "Auto detects the terminal protocol. Choose chars, braille, kitty, or sixel to override."
        | _ -> "Select a row to edit or use Left/Right to switch options immediately."

    type private SettingRow =
        { field: PanelField
          label: string
          value: PanelValue
          display: string
          activate: unit -> unit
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
            | _ ->
                match PathPickerTarget.tryCreate field with
                | Some _ -> renderDispatch frame (ClientAction.BrowseSetting field)
                | None when not field.isClosedChoice -> renderChangePage frame (PanelAction.EditSetting(field, raw))
                | None -> ()

        { field = field
          label = label
          value = value
          display = display
          activate = activate
          canStep = canStep }

    let private editorLabel =
        function
        | PanelField.Session field -> "Edit · " + field.label + " · Session"
        | PanelField.Default field -> "Edit · " + field.label + " · Global"
        | PanelField.TokenBudget -> "Edit · Token budget"
        | field -> field.key

    let private renderRows (frame: PanelRenderFrame) hasSession groups =
        let panel = frame.panel
        let nonEmpty = groups |> List.filter (snd >> List.isEmpty >> not)
        let indexed = nonEmpty |> List.collect (fun (_, rows) -> None :: List.map Some rows)

        let key =
            { panel = panel.name
              slot = PanelListSlot.SettingsFields }

        let focusedRow =
            indexed
            |> List.choose id
            |> List.tryFind (fun row -> Some row.field.key = panel.listSelections.TryFind key)
            |> Option.orElseWith (fun () -> indexed |> List.tryPick id)


        let list =
            nonEmpty
            |> List.map (fun (title, rows) ->
                title,
                rows
                |> List.map (fun row -> row.field.key, (row.label, row.value), row.activate))
            |> renderGroupedMenuList frame PanelListSlot.SettingsFields
            |> Ui.bind (fun bindings ->
                let step delta () =
                    bindings.SelectedListIndex()
                    |> Option.bind (fun index -> List.tryItem index indexed |> Option.flatten)
                    |> Option.filter _.canStep
                    |> Option.iter (fun row -> renderDispatch frame (ClientAction.StepSetting(row.field, delta)))

                TerminalKeys.bindPress bindings (KeyPress.Of Key.Left) (step -1)
                TerminalKeys.bindPress bindings (KeyPress.Of Key.Right) (step 1))

        [ yield list

          for field in Option.toList panel.settingField do
              yield
                  renderPageEntryAccept frame (editorLabel field) field "" (fun () ->
                      renderDispatch frame ClientAction.SubmitInlineSetting)

          if ClientRequests.savingDefaults frame.state then
              yield mutedNote frame "Saving default setting…"

          if frame.state.preferencesPending.IsSome then
              yield mutedNote frame "Saving avatar preferences…"

          let field =
              panel.settingField
              |> Option.orElseWith (fun () -> focusedRow |> Option.map _.field)

          yield renderMenuHint frame (rowDescription hasSession field)

          let hint =
              if panel.settingField.IsSome then
                  "Enter save · Esc cancel"
              elif field = Some(PanelField.Session SettingField.Tools) then
                  "↑↓ row · Enter choose tools · Esc back"
              elif field = Some(PanelField.Avatar AvatarSettingField.Motion) then
                  "↑↓ row · ←→ off/authored · Enter browse · Esc back"
              elif field |> Option.bind PathPickerTarget.tryCreate |> Option.isSome then
                  "↑↓ row · Enter browse · Esc back"
              elif field |> Option.exists _.isClosedChoice then
                  "↑↓ row · ←→ apply · Esc back"
              elif focusedRow |> Option.exists _.canStep then
                  "↑↓ row · ←→ apply · Enter edit · Esc back"
              else
                  "↑↓ row · Enter edit · Esc back"

          yield renderMenuHint frame hint ]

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
                      (not (SettingFields.modelChoices settings).IsEmpty)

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

              yield row (PanelField.Session SettingField.Tools) "Allowed tools" "" tools false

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
                        activate =
                          fun () ->
                              if session.root = session.session && session.state <> SessionRunState.Closed then
                                  edit
                                      PanelField.TokenBudget
                                      (budget |> Option.map string<int64> |> Option.defaultValue "")
                              else
                                  renderDispatch
                                      frame
                                      (ClientAction.VisitSession(
                                          session.root,
                                          SessionDestination.Panel PanelKind.Settings
                                      )) } ]

        let globalRows =
            let kind = settings |> Option.map (fun snapshot -> snapshot.saved.kind)

            let fields =
                [ SettingField.Kind
                  SettingField.Model
                  SettingField.ReasoningEffort
                  match kind with
                  | Some ProviderKind.ChatGpt -> SettingField.AuthFile
                  | Some kind when kind <> ProviderKind.Stub -> SettingField.KeyEnvironment
                  | _ -> ()
                  if kind |> Option.exists ((<>) ProviderKind.Stub) then
                      SettingField.BaseUrl ]

            [ for field in fields do
                  let raw = SettingFields.savedField field settings

                  let display =
                      if raw <> "" then raw.Replace("\n", ", ")
                      elif field = SettingField.ReasoningEffort then "default"
                      else "not set"

                  let key = PanelField.Default field
                  yield row key field.label raw display (not (SettingFields.choices settings key).IsEmpty) ]

        [ "Session", sessionRows; "Global · config.json", globalRows ]

    let private avatarStatus (state: ClientSnapshot) =
        match state.preferences.avatar, state.interaction.avatar with
        | None, _ -> "Disabled · Press Enter on Model to choose a .pmx file."
        | Some options, Some live ->
            let mode =
                match live.mode with
                | Galatea.Avatar.AvatarRenderMode.Full -> "Characters"
                | Galatea.Avatar.AvatarRenderMode.Braille -> "Braille"
                | Galatea.Avatar.AvatarRenderMode.Graphics -> "Kitty"
                | Galatea.Avatar.AvatarRenderMode.Sixel -> "Sixel"

            "Active · " + mode + " · " + IO.Path.GetFileName options.Model
        | Some _, None ->
            state.feedback.conditions
            |> Map.toList
            |> List.choose (fun (owner, condition) ->
                match owner with
                | FeedbackOwner.Local(_, ClientOperation.Avatar) -> Some condition
                | _ -> None)
            |> List.sortByDescending _.order
            |> List.tryHead
            |> Option.map _.text
            |> Option.defaultValue "Avatar renderer unavailable."

    let private avatarGroup (frame: PanelRenderFrame) =
        let options = frame.state.preferences.avatar

        let fields =
            [ AvatarSettingField.Model
              if options.IsSome then
                  AvatarSettingField.Display
                  AvatarSettingField.Layout
                  AvatarSettingField.Motion ]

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

        "Avatar · tui.json · " + avatarStatus frame.state, rows

    let view (frame: PanelRenderFrame) settings =
        let query = (ClientEditors.pageText frame.panel PanelField.SettingsFilter "").Trim()
        let hasSession = (ClientState.selectedSession frame.state).IsSome

        let groups =
            conversationGroups frame settings @ [ avatarGroup frame ]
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

        [ yield renderInspectorTabs frame
          yield renderPanelEntry frame "Filter" PanelField.SettingsFilter "" None

          if frame.panel.notice.IsNone && (settings |> Option.exists _.restart_required) then
              yield renderBlastRadiusBanner frame "Restart required" "Saved config.json differs from running backend."

          yield! renderRows frame hasSession groups ]
