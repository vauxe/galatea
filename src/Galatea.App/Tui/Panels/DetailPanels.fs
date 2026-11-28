namespace Galatea.Tui

open Galatea.Protocol
open Galatea.Terminal

open PanelControls

module internal DetailPanels =
    let private choiceStep frame field direction step =
        renderButton
            frame
            (PanelButton.StepChoice(field, direction))
            (if direction < 0 then "‹" else "›")
            (step direction)

    let quickSetup (frame: PanelRenderFrame) settings (dialect: Galatea.App.Common.ProviderKind) =
        let dispatch = renderDispatch frame
        let panel = frame.panel
        let labelWidth = min 28 (max 14 (frame.width / 3))

        let row label control =
            Ui.horizontal [ text label |> Ui.fixedWidth labelWidth; control |> Ui.fillWidth ]
            |> Ui.fixedHeight 1

        let step delta () =
            dispatch (ClientAction.StepSetupDialect delta)

        let save () = dispatch ClientAction.SaveQuickSetup

        let dialectControl =
            renderButton frame (PanelButton.CycleChoice(DetailFieldId.Provider ProviderField.Kind)) dialect.key (step 1)
            |> Ui.bind (fun bindings ->
                bindings.Bind(KeyPress.Of Key.Left, step -1)
                bindings.Bind(KeyPress.Of Key.Right, step 1)
                bindings.Bind(KeyPress.Of Key.Space, step 1)
                bindings.Bind(KeyPress.Of Key.Enter, save))

        let entry field label placeholder =
            let key = PanelField.Default field

            let editor =
                ClientEditors.pageEditor panel key (QuickSetup.seed settings dialect field)

            let change next =
                renderChangePage frame (PanelAction.SetField(key, next))

            let control =
                Ui.editor
                    { Editor = editor
                      OnChange = change
                      Prompt = "▸ "
                      PromptStyle = TerminalTheme.foreground frame.palette.Accent
                      Placeholder = placeholder
                      Wrap = false
                      Multiline = false
                      MinimumRows = 1
                      MaximumRows = 1 }
                |> Ui.key (PanelControlKey.entry panel.name key)
                |> Ui.bind (fun bindings ->
                    renderConfigurePanelEditor frame editor change bindings
                    TerminalKeys.configureEditorAccept save bindings
                    bindings.Bind(KeyPress.Of Key.Up, fun () -> bindings.Focus.FocusVertical -1)
                    bindings.Bind(KeyPress.Of Key.Down, fun () -> bindings.Focus.FocusVertical 1))

            row label control

        let status, ready = QuickSetup.credentialStatus panel dialect settings

        [ let field = DetailFieldId.Provider ProviderField.Kind

          yield
              row
                  "Dialect"
                  (Ui.horizontal
                      [ choiceStep frame field -1 step
                        dialectControl
                        choiceStep frame field 1 step ])

          yield entry SettingField.Provider "Provider name" ""
          yield entry SettingField.Model "Model ID" "Enter a model ID"

          if dialect = Galatea.App.Common.ProviderKind.ChatGpt then
              yield entry SettingField.AuthFile "Auth file" "Default ChatGPT registration"
          else
              yield entry SettingField.KeyEnvironment "API key variable" "Environment variable name"

          yield
              Ui.spans
                  Wrap
                  [ [ Ui.span
                          status
                          (TerminalTheme.foreground (
                              if ready then
                                  frame.palette.Muted
                              else
                                  frame.palette.Attention
                          )) ] ]

          if dialect <> Galatea.App.Common.ProviderKind.ChatGpt then
              yield
                  entry
                      SettingField.BaseUrl
                      "Base URL"
                      (if dialect = Galatea.App.Common.ProviderKind.OpenAiCompat then
                           "Required endpoint URL"
                       else
                           "Provider default")

          yield
              buttons
                  [ renderButton frame PanelButton.Save "Save & use model" save
                    renderButton frame PanelButton.Cancel "Cancel" (renderClose frame) ] ]

    let private action frame value =
        renderDispatch frame (ClientAction.Detail value)

    let private command frame key label value =
        renderButton frame key label (fun () -> action frame value)

    let private cancel frame =
        renderButton frame PanelButton.Cancel "Cancel" (renderClose frame)

    let fieldView frame browse (field: DetailFieldSpec) =
        let key = PanelField.Detail field.id
        let value = DetailForms.read frame.panel field.id

        match field.input with
        | DetailInput.Text ->
            renderPanelEntry frame field.label key value (Some(fun () -> action frame DetailAction.Save))
        | DetailInput.Multiline -> renderMultilineEditor frame field.label key value
        | DetailInput.Path ->
            Ui.horizontal
                [ renderPanelEntry frame field.label key value (Some(fun () -> action frame DetailAction.Save))
                  |> Ui.fillWidth
                  renderButton frame (PanelButton.BrowseDetail field.id) "Browse" (fun () -> browse key)
                  |> Ui.fixedWidth 10 ]
            |> Ui.fixedHeight 1
        | DetailInput.Choices [] -> mutedNote frame field.label
        | DetailInput.Choices choices ->
            let selected =
                choices |> List.tryFindIndex (fst >> (=) value) |> Option.defaultValue 0

            let _, label = choices[selected]

            let step delta () =
                let next, _ = choices[(selected + delta + choices.Length) % choices.Length]
                renderChangePage frame (PanelAction.SetFieldText(key, next))

            let previous = choiceStep frame field.id -1 step
            let following = choiceStep frame field.id 1 step

            let available =
                max 0 (frame.width - UiMeasure.width previous - UiMeasure.width following)

            let labelWidth = min (min 28 (max 14 (frame.width / 3))) (max 0 (available - 5))
            let valueWidth = min (max 5 (TextWidth.measure label)) (available - labelWidth)

            Ui.horizontal
                [ text field.label |> Ui.fixedWidth labelWidth
                  previous
                  Ui.spans Clip [ [ Ui.span label (TerminalTheme.foreground frame.palette.SecondaryAccent) ] ]
                  |> Ui.fixedWidth valueWidth
                  |> Ui.focusable
                  |> Ui.key (PanelControlKey.button frame.panel.name (PanelButton.CycleChoice field.id))
                  |> Ui.bind (fun bindings ->
                      TerminalKeys.configureNavigation bindings
                      bindings.Click <- Some(fun _ -> step 1 ())
                      bindings.Bind(KeyPress.Of Key.Left, step -1)

                      for press in [ Key.Right; Key.Space; Key.Enter ] do
                          bindings.Bind(KeyPress.Of press, step 1)

                      bindings.Bind(KeyPress.Of Key.Up, fun () -> bindings.Focus.FocusVertical -1)
                      bindings.Bind(KeyPress.Of Key.Down, fun () -> bindings.Focus.FocusVertical 1))
                  following
                  Ui.empty |> Ui.fillWidth ]
            |> Ui.fixedHeight 1

    let private form (frame: PanelRenderFrame) visible (fields: DetailFieldSpec list) actions =
        let fields = fields |> List.filter (fun field -> visible field.id)

        let multiline =
            fields |> List.filter (fun field -> field.input = DetailInput.Multiline)

        let reserved = fields.Length - multiline.Length + 2 + multiline.Length * 2
        let wellHeight = max 1 ((frame.height - reserved) / max 1 multiline.Length)
        let fieldFrame = { frame with height = wellHeight + 4 }

        [ yield!
              fields
              |> List.map (fieldView fieldFrame (ClientAction.BrowseSetting >> renderDispatch frame))
          yield
              buttons (
                  [ command frame PanelButton.Save "Save" DetailAction.Save
                    for field in multiline do
                        let key, label =
                            if multiline.Length = 1 then
                                PanelButton.EditExternal, "Edit in $EDITOR"
                            else
                                let label =
                                    match field.id with
                                    | DetailFieldId.Mount MountField.Arguments -> "Args"
                                    | DetailFieldId.Mount MountField.Environment -> "Env"
                                    | _ -> field.label

                                PanelButton.EditExternalField field.id, "Edit " + label + " in $EDITOR"

                        renderButton frame key label (fun () ->
                            renderDispatch frame (ClientAction.OpenPanelExternalEditor(PanelField.Detail field.id)))
                    cancel frame ]
                  @ actions
              )
              |> Ui.key (frame.panel.name.key + ":actions")
          yield
              renderMenuHint
                  frame
                  (if multiline.IsEmpty then
                       "↑↓ field · Enter/Ctrl+S save · Esc back"
                   else
                       "Enter newline · Ctrl+S save · Ctrl+G $EDITOR · Esc back") ]

    let private listKey frame =
        { panel = frame.panel.name
          slot = PanelListSlot.Main }

    let private collection frame kind config =
        let openForm detail () = action frame (DetailAction.Open detail)
        let key = listKey frame

        let add, rows =
            match kind with
            | SettingsCollection.Providers ->
                SettingsDetail.Provider None,
                [ for KeyValue(name, provider) in ConfigForms.providers config do
                      (name, name + " · " + provider.kind, openForm (SettingsDetail.Provider(Some name))),
                      [ command frame PanelButton.Delete "Delete" (DetailAction.RemoveProvider name) ] ]
            | SettingsCollection.Mcp ->
                SettingsDetail.Mount None,
                [ for index, mount in ConfigForms.mounts config |> List.indexed do
                      let transport = if mount.url.IsSome then "HTTP" else "Stdio"

                      (string<int> index, mount.prefix + " · " + transport, openForm (SettingsDetail.Mount(Some index))),
                      [ command frame PanelButton.Delete "Delete" (DetailAction.RemoveMount index) ] ]
            | SettingsCollection.Hooks group ->
                let hooks = ConfigForms.hookList group config

                SettingsDetail.Hook(group, None),
                [ for index, hook in List.indexed hooks do
                      (string<int> index, hook.command, openForm (SettingsDetail.Hook(group, Some index))),
                      [ if index > 0 then
                            command frame (PanelButton.MoveHook -1) "Move up" (DetailAction.MoveHook(group, index, -1))
                        if index < hooks.Length - 1 then
                            command frame (PanelButton.MoveHook 1) "Move down" (DetailAction.MoveHook(group, index, 1))
                        command frame PanelButton.Delete "Delete" (DetailAction.RemoveHook(group, index)) ] ]

        let selected =
            frame.panel.listSelections.TryFind key
            |> Option.bind (fun id -> List.tryFind (fun ((key, _, _), _) -> key = id) rows)
            |> Option.orElseWith (fun () -> List.tryHead rows)

        [ yield renderList frame (List.map fst rows)
          yield
              buttons (
                  command frame PanelButton.Add "Add" (DetailAction.Open add)
                  :: (selected |> Option.map snd |> Option.defaultValue [])
              ) ]

    let settings (frame: PanelRenderFrame) detail (settings: SettingsSnapshot option) =
        let view = ClientState.conversation frame.state

        match detail with
        | SettingsDetail.Collection kind ->
            [ for snapshot in Option.toList settings do
                  if kind = SettingsCollection.Mcp && snapshot.restart_required then
                      yield renderBlastRadiusBanner frame "Restart the host to apply MCP changes." ""

                  yield! collection frame kind snapshot.config
              yield renderMenuHint frame "↑↓ select · Enter open · Esc back" ]
        | SettingsDetail.SessionProfile names ->
            [ let select name =
                  fun () -> action frame (DetailAction.SetSessionProfile name)

              yield
                  renderList
                      frame
                      [ "", "None", select None
                        for name in names do
                            name,
                            (if view.setup.profile = Some name then
                                 name + " · ✓"
                             else
                                 name),
                            select (Some name) ]

              yield renderMenuHint frame "↑↓ select · Enter open · Esc back" ]
        | _ ->
            let actions =
                match detail with
                | SettingsDetail.TokenBudget ->
                    [ renderButton frame PanelButton.ClearBudget "Clear limit" (fun () ->
                          renderChangePage
                              frame
                              (PanelAction.SetFieldText(PanelField.Detail DetailFieldId.TokenBudget, "0"))

                          action frame DetailAction.Save) ]
                | SettingsDetail.Model _ ->
                    [ command frame PanelButton.ClearModel "Clear model" DetailAction.ClearModel ]
                | _ -> []

            form
                frame
                (ConfigForms.visible detail (DetailForms.read frame.panel))
                (ConfigForms.fieldsFor detail)
                actions

    let profiles frame (names: string list) =
        let names = ClientState.filteredProfiles frame.panel names

        [ yield
              renderList
                  frame
                  [ for name in names -> name, name, fun () -> action frame (DetailAction.OpenProfile name) ]
              |> Ui.bind (fun bindings ->
                  bindListFilter frame PanelField.ProfileFilter bindings

                  let selected action () =
                      bindings.SelectedListIndex()
                      |> Option.bind (fun index -> List.tryItem index names)
                      |> Option.iter (action >> PanelControls.renderDispatch frame)

                  bindings.Bind("N", fun () -> action frame DetailAction.NewProfile)

                  bindings.Bind(
                      "S",
                      selected (fun name -> ClientAction.Detail(DetailAction.StartProfileNamed(name, false)))
                  )

                  bindings.Bind(
                      "W",
                      selected (fun name -> ClientAction.Detail(DetailAction.StartProfileNamed(name, true)))
                  )

                  bindings.Bind("D", selected (DetailAction.ConfirmProfileDeleteNamed >> ClientAction.Detail)))
          yield buttons [ command frame PanelButton.NewProfile "New profile" DetailAction.NewProfile ]
          yield renderMenuHint frame "↑↓ · Enter edit · n new · s start · w folder · d del · / filter · Esc close" ]

    let profile frame detail =
        match detail with
        | ProfileDetail.Loading _ -> []
        | ProfileDetail.ConfirmDelete name ->
            [ mutedNote frame ("Delete profile " + name + "?")
              buttons
                  [ command frame PanelButton.ConfirmDelete "Delete profile" DetailAction.DeleteProfile
                    renderButton frame PanelButton.CancelDelete "Cancel" (fun () ->
                        renderDispatch frame ClientAction.Escape) ]
              renderMenuHint frame "Tab switch · Enter confirm focused · Esc cancel" ]
        | (ProfileDetail.New | ProfileDetail.Edit _) ->
            let isNew = detail = ProfileDetail.New

            let actions =
                [ if not isNew then
                      command frame (PanelButton.StartProfile false) "Start Session" (DetailAction.StartProfile false)
                      command frame (PanelButton.StartProfile true) "Choose directory…" (DetailAction.StartProfile true)
                      command frame PanelButton.Delete "Delete" DetailAction.ConfirmProfileDelete ]

            form
                frame
                (DetailForms.toolsVisible DetailFieldId.ProfileTools (DetailForms.read frame.panel))
                (DetailForms.profileFields isNew)
                actions
