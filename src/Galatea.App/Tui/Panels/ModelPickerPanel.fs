namespace Galatea.Tui

open Galatea.Terminal

open PanelControls

module internal ModelPickerPanel =
    let view (frame: PanelRenderFrame) destination customProvider =
        let panel = frame.panel
        let activeModel, _ = ClientState.modelPickerBinding panel frame.state
        let settings = ClientState.modelPickerSettings panel frame.state
        let activeProvider = ClientState.modelPickerProvider panel frame.state
        let editing = panel.settingField = Some PanelField.CustomModel

        let act action =
            renderDispatch frame (ClientAction.ModelPicker action)

        let noProviders =
            settings
            |> Option.exists (fun settings -> SettingFields.providerChoices (Some settings) |> List.isEmpty)

        let providers =
            match SettingFields.providerChoices settings with
            | [] -> [ activeProvider ]
            | names -> List.map Some names

        let identity provider suffix = defaultArg provider "" + ":" + suffix
        let customKey provider = identity provider "custom"
        let modelKey provider model = identity provider ("model:" + model)

        let listKey =
            { panel = panel.name
              slot = PanelListSlot.Main }

        let frame =
            if panel.listSelections.ContainsKey listKey then
                frame
            else
                let selected =
                    activeModel
                    |> Option.map (fun model ->
                        if SettingFields.modelChoicesFor activeProvider settings |> List.contains model then
                            modelKey activeProvider model
                        else
                            customKey activeProvider)

                { frame with
                    panel =
                        { panel with
                            listSelections =
                                selected
                                |> Option.map (fun key -> panel.listSelections.Add(listKey, key))
                                |> Option.defaultValue panel.listSelections } }

        let groups =
            [ for provider in providers do
                  let models = SettingFields.modelChoicesFor provider settings

                  defaultArg provider "Current provider",
                  [ for index, model in List.indexed models do
                        let marker =
                            if provider = activeProvider && Some model = activeModel then
                                " · ✓"
                            else
                                ""

                        modelKey provider model,
                        (sprintf "%d. %s%s" (index + 1) model marker, plain ""),
                        fun () -> act (ModelPickerAction.ApplyProvider(provider, model))
                    customKey provider,
                    ("Custom model…", plain ""),
                    fun () -> act (ModelPickerAction.EditCustom provider) ]
              if destination = ModelPickerDestination.DefaultOnly then
                  "",
                  [ "advanced",
                    ("Model limits & advanced…", plain ""),
                    fun () -> renderDispatch frame (ClientAction.Detail(DetailAction.Open(SettingsDetail.Model false))) ] ]

        let modelList =
            groups
            |> flattenMenuGroups
            |> renderGroupedMenuList frame PanelListSlot.Main id
            |> Ui.bind (fun bindings ->
                TerminalKeys.bindPress bindings (KeyPress.Of Key.Left) (fun () ->
                    act (ModelPickerAction.StepEffort -1))

                TerminalKeys.bindPress bindings (KeyPress.Of Key.Right) (fun () ->
                    act (ModelPickerAction.StepEffort 1))

                if destination = ModelPickerDestination.Interactive then
                    bindings.Bind(
                        "S",
                        fun () ->
                            let selected = bindings.SelectedListIndex()
                            let entries = groups |> flattenMenuGroups

                            selected
                            |> Option.bind (fun index -> List.tryItem index entries)
                            |> Option.iter (function
                                | PanelListRow.Item(key, _, _) ->
                                    providers
                                    |> List.tryPick (fun provider ->
                                        SettingFields.modelChoicesFor provider settings
                                        |> List.tryFind (fun model -> modelKey provider model = key)
                                        |> Option.map (fun model -> provider, model))
                                    |> Option.iter (fun (provider, model) ->
                                        act (ModelPickerAction.ApplySessionOnly(provider, model)))
                                | _ -> ())
                    ))


        PanelContent.build {


            if noProviders then
                yield
                    renderList
                        frame
                        [ "quick-setup",
                          "Quick setup…",
                          fun () -> renderDispatch frame (ClientAction.OpenPanel PanelKind.QuickSetup)
                          if destination = ModelPickerDestination.DefaultOnly then
                              "advanced",
                              "Model limits & advanced…",
                              fun () ->
                                  renderDispatch
                                      frame
                                      (ClientAction.Detail(DetailAction.Open(SettingsDetail.Model false))) ]
            else
                yield modelList

            if editing then
                let custom = ClientEditors.pageText panel PanelField.CustomModel ""

                yield
                    renderPageEntryAccept frame "Custom model ID" PanelField.CustomModel "" (fun () ->
                        act (ModelPickerAction.ApplyProvider(customProvider, custom)))

            yield
                renderMenuHint
                    frame
                    (match destination with
                     | ModelPickerDestination.Interactive ->
                         "↑↓ model · ←→ effort · Enter save default · s this session · Esc cancel"
                     | ModelPickerDestination.SessionOnly -> "↑↓ model · ←→ effort · Enter apply to chat · Esc back"
                     | ModelPickerDestination.DefaultOnly -> "↑↓ model · ←→ effort · Enter save default · Esc back")
        }
