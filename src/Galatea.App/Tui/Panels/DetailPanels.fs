namespace Galatea.Tui

open Galatea.Protocol
open Galatea.Terminal

open PanelControls

module internal DetailPanels =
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

        [ row "Dialect" dialectControl
          entry SettingField.Provider "Provider name" ""
          entry SettingField.Model "Model ID" "Enter a model ID"
          if dialect = Galatea.App.Common.ProviderKind.ChatGpt then
              entry SettingField.AuthFile "Auth file" "Default ChatGPT registration"
          else
              entry SettingField.KeyEnvironment "API key variable" "Environment variable name"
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
              entry
                  SettingField.BaseUrl
                  "Base URL"
                  (if dialect = Galatea.App.Common.ProviderKind.OpenAiCompat then
                       "Required endpoint URL"
                   else
                       "Provider default")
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
        | DetailInput.Text -> renderPanelEntry frame field.label key value None
        | DetailInput.Multiline -> renderMultilineEditor frame field.label key value
        | DetailInput.Path ->
            Ui.vertical
                [ renderPanelEntry frame field.label key value None
                  renderButton frame (PanelButton.BrowseDetail field.id) ("Browse " + field.label) (fun () ->
                      browse key) ]
        | DetailInput.Choices [] -> mutedNote frame field.label
        | DetailInput.Choices choices ->
            let selected =
                choices |> List.tryFindIndex (fst >> (=) value) |> Option.defaultValue 0

            let _, label = choices[selected]

            renderButton frame (PanelButton.CycleChoice field.id) (field.label + " · " + label) (fun () ->
                let next, _ = choices[(selected + 1) % choices.Length]
                renderChangePage frame (PanelAction.SetFieldText(key, next)))

    let private form frame visible (fields: DetailFieldSpec list) actions =
        [ yield!
              fields
              |> List.filter (fun field -> visible field.id)
              |> List.map (fieldView frame (ClientAction.BrowseSetting >> renderDispatch frame))
          yield
              buttons (
                  [ command frame PanelButton.Save "Save" DetailAction.Save; cancel frame ]
                  @ actions
              ) ]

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

                  yield! collection frame kind snapshot.config ]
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
                            select (Some name) ] ]
        | _ ->
            let actions =
                match detail with
                | SettingsDetail.Model _ ->
                    [ command frame PanelButton.ClearModel "Clear model" DetailAction.ClearModel ]
                | _ -> []

            form
                frame
                (ConfigForms.visible detail (DetailForms.read frame.panel))
                (ConfigForms.fieldsFor detail)
                actions

    let profiles frame names =
        if frame.panel.request.IsSome then
            []
        else
            [ yield
                  renderList
                      frame
                      [ for name in names do
                            name, name, fun () -> action frame (DetailAction.OpenProfile name) ]
              yield command frame PanelButton.NewProfile "New profile" DetailAction.NewProfile ]

    let profile frame detail =
        match detail with
        | ProfileDetail.Loading _ -> []
        | ProfileDetail.ConfirmDelete name ->
            [ mutedNote frame ("Delete profile " + name + "?")
              buttons
                  [ command frame PanelButton.ConfirmDelete "Delete profile" DetailAction.DeleteProfile
                    renderButton frame PanelButton.CancelDelete "Cancel" (fun () ->
                        renderDispatch frame ClientAction.Escape) ] ]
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
