namespace Galatea.Tui

open Galatea.Terminal
open Galatea.Protocol

open PanelControls

module internal ModelPickerPanel =
    let view (frame: PanelRenderFrame) customProvider saveDefault =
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

        let customKey = ClientState.modelPickerCustomKey
        let modelKey = ClientState.modelPickerModelKey
        let listKey = ClientState.modelPickerList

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
                  let local = SettingFields.modelChoicesFor provider settings

                  let remote =
                      panel.availableModels
                      |> Option.bind (fun (target, value) -> if target = provider then Some value else None)

                  let models =
                      match remote with
                      | Some(AvailableModelState.Ready listed) ->
                          [ for item in listed -> item.slug, item.display_name + " · " + item.slug
                            if provider = activeProvider then
                                for model in Option.toList activeModel do
                                    if listed |> List.exists (fun item -> item.slug = model) |> not then
                                        yield model, model + " · bound, outside account list" ]
                      | _ ->
                          local
                          |> List.mapi (fun index model -> model, sprintf "%d. %s" (index + 1) model)

                  defaultArg provider "Current provider",
                  [ for model, label in models do
                        let marker =
                            if provider = activeProvider && Some model = activeModel then
                                " · ✓"
                            else
                                ""

                        modelKey provider model,
                        label + marker,
                        fun () -> act (ModelPickerAction.ApplyProvider(provider, model))
                    customKey provider, "Custom model…", fun () -> act (ModelPickerAction.EditCustom provider) ]
              "",
              [ "advanced",
                "Model limits & advanced…",
                fun () -> renderDispatch frame (ClientAction.Detail(DetailAction.Open(SettingsDetail.Model false))) ] ]

        let modelList =
            groups
            |> flattenMenuGroups
            |> renderGroupedList frame PanelListSlot.Main
            |> Ui.bind (fun bindings ->
                TerminalKeys.bindPress bindings (KeyPress.Of Key.Left) (fun () ->
                    act (ModelPickerAction.StepEffort -1))

                TerminalKeys.bindPress bindings (KeyPress.Of Key.Right) (fun () ->
                    act (ModelPickerAction.StepEffort 1))

                bindings.Bind(KeyPress.Of Key.Space, fun () -> act ModelPickerAction.ToggleDefault)

                if panel.availableModels.IsSome then
                    bindings.Bind("R", fun () -> renderDispatch frame ClientAction.RefreshAvailableModels))

        PanelContent.build {
            yield saveDefaultToggle frame saveDefault (fun () -> act ModelPickerAction.ToggleDefault)

            if noProviders then
                yield
                    renderList
                        frame
                        [ "quick-setup",
                          "Quick setup…",
                          fun () -> renderDispatch frame (ClientAction.OpenPanel PanelKind.QuickSetup)
                          "advanced",
                          "Model limits & advanced…",
                          fun () ->
                              renderDispatch frame (ClientAction.Detail(DetailAction.Open(SettingsDetail.Model false))) ]
            else
                yield modelList

            match panel.availableModels |> Option.map snd with
            | Some(AvailableModelState.Loading _) -> yield renderInlineHint frame "Loading ChatGPT models…"
            | Some(AvailableModelState.Failed reason) -> yield renderInlineHint frame (reason + " · R refresh")
            | Some(AvailableModelState.Ready []) -> yield renderInlineHint frame "No visible ChatGPT models · R refresh"
            | Some(AvailableModelState.Ready _) -> yield renderInlineHint frame "R refresh ChatGPT models"
            | None -> ()

            if editing then
                let custom = ClientEditors.pageText panel PanelField.CustomModel ""

                yield
                    renderPageEntryAccept frame "Custom model ID" PanelField.CustomModel "" (fun () ->
                        act (ModelPickerAction.ApplyProvider(customProvider, custom)))

            yield renderMenuHint frame "↑↓ model · ←→ effort · Enter apply · Space toggle default · Esc cancel"
        }
