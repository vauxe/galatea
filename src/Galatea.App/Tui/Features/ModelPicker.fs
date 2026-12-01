namespace Galatea.Tui

open Galatea.Terminal
open Galatea.Protocol

open PanelWidgets

module internal ModelPicker =
    open ClientState
    open ClientRequests
    open ClientConversations

    let update action (state: ClientSnapshot) =
        match state.panel with
        | Some({ state = PanelPage.ModelPicker local } as panel) ->
            let selection = local.effort
            let alsoSaveDefault = local.saveDefault
            let activeModel, activeEffort = modelPickerBinding panel state
            let activeProvider = modelPickerProvider panel state
            let effort = selection |> Option.defaultValue (defaultArg activeEffort "")
            let optional value = if value = "" then None else Some value

            let apply (provider: string option) (model: string) =
                let model = model.Trim()
                let view = conversation state
                let snapshot = modelPickerSettings panel state

                if model = "" then
                    validationFailed ClientOperation.Binding "Enter a model ID." state
                elif alsoSaveDefault && (snapshot.IsNone || provider.IsNone) then
                    validationFailed ClientOperation.Binding "Load configuration and choose a provider first." state
                else
                    let replacement =
                        snapshot
                        |> Option.bind _.config.model
                        |> Option.filter (fun dto -> Some dto.provider = provider)
                        |> Option.defaultValue
                            { provider = defaultArg provider ""
                              model = model
                              reasoning_effort = None
                              reasoning_summary = None
                              max_tokens = None
                              context_window = None }
                        |> fun dto ->
                            { dto with
                                model = model
                                reasoning_effort = optional effort }

                    let changedEffort =
                        if provider <> activeProvider || selection.IsSome then
                            Some(optional effort)
                        else
                            None

                    let next, effects =
                        match view.session with
                        | Some session ->
                            let binding =
                                { BindingRequest.empty with
                                    provider = if provider <> activeProvider then provider else None
                                    model = Some model
                                    reasoning_effort = changedEffort }

                            let id, next = requestId state

                            let context =
                                if alsoSaveDefault then
                                    RequestContext.SaveDefaultAfterBind(
                                        snapshot.Value.version,
                                        ConfigurationSection.Model(Some replacement)
                                    )
                                else
                                    RequestContext.Default

                            sendRequest context (Request.Control(id, ControlRequest.Bind(session, binding))) next
                        | None ->
                            change
                                state.selected
                                (fun view ->
                                    (view
                                     |> ConversationState.providerChoice (view.providerChoice.choose provider)
                                     |> ConversationState.modelChoice (BindingChoice.Explicit model)
                                     |> ConversationState.effortChoice (
                                         match changedEffort with
                                         | Some(Some value) -> BindingChoice.Explicit value
                                         | Some None -> BindingChoice.Inherited None
                                         | None -> view.effortChoice
                                     )))
                                state,
                            []

                    if view.session.IsSome && effects.IsEmpty then
                        next, effects
                    else
                        let next, saves =
                            if alsoSaveDefault && view.session.IsNone then
                                saveChatDefault
                                    state.selected
                                    true
                                    snapshot.Value.version
                                    (ConfigurationSection.Model(Some replacement))
                                    next
                            else
                                next, []

                        let closed, cleanup = closePanel next
                        closed, effects @ saves @ cleanup

            match action with
            | ModelPickerAction.StepEffort delta ->
                let choices = "" :: SettingFields.reasoningChoices (modelPickerSettings panel state)

                match SettingFields.cycleChoice choices effort delta with
                | Some value ->
                    PanelRouter.update
                        (fun panel ->
                            { panel with
                                state = PanelPage.ModelPicker { local with effort = Some value } })
                        state,
                    []
                | None -> state, []
            | ModelPickerAction.EditCustom provider ->
                let value =
                    if provider = activeProvider then
                        defaultArg activeModel ""
                    else
                        ""

                let next =
                    PanelRouter.update
                        (fun panel ->
                            { panel with
                                state =
                                    PanelPage.ModelPicker
                                        { local with
                                            customModel = Some(provider, Galatea.Terminal.TextEditor value) } })
                        state

                ClientPanelUpdate.update

                    (PanelAction.SetField(FormField.CustomModel, Galatea.Terminal.TextEditor value))
                    next,
                []
            | ModelPickerAction.ApplyProvider(provider, model) -> apply provider model
            | ModelPickerAction.ToggleDefault ->
                PanelRouter.update
                    (fun panel ->
                        { panel with
                            state =
                                PanelPage.ModelPicker
                                    { local with
                                        saveDefault = not alsoSaveDefault } })
                    state,
                []
        | _ -> state, []


    let view (frame: PanelRenderFrame) customProvider saveDefault =
        let panel = frame.panel
        let activeModel, _ = ClientState.modelPickerBinding panel frame.state
        let settings = ClientState.modelPickerSettings panel frame.state
        let activeProvider = ClientState.modelPickerProvider panel frame.state
        let editing = panel.settingField = Some FormField.CustomModel

        let act action =
            send frame (PanelMsg.ModelPicker(ModelPickerMsg.Edit action))

        let noProviders =
            settings
            |> Option.exists (fun settings -> SettingFields.providerChoices (Some settings) |> List.isEmpty)

        let providers =
            match SettingFields.providerChoices settings with
            | [] -> [ activeProvider ]
            | names -> List.map Some names

        let customKey = ModelPickerModel.customKey
        let modelKey = ModelPickerModel.modelKey
        let listKey = ModelPickerModel.listKey

        let frame =
            if (panel.selectedList listKey).IsSome then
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
                        selected
                        |> Option.map (fun key -> PanelInteraction.update (PanelAction.SelectList(listKey, key)) panel)
                        |> Option.defaultValue panel }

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
                fun () -> send frame (PanelMsg.ModelPicker ModelPickerMsg.Advanced) ] ]

        let listHeight = min 7 (frame.height - (if panel.settingField.IsSome then 4 else 2))

        let modelList =
            groups
            |> flattenMenuGroups
            |> renderGroupedList frame "" listHeight None
            |> Ui.bind (fun bindings ->
                TerminalKeys.bindPress bindings (KeyPress.Of Key.Left) (fun () ->
                    act (ModelPickerAction.StepEffort -1))

                TerminalKeys.bindPress bindings (KeyPress.Of Key.Right) (fun () ->
                    act (ModelPickerAction.StepEffort 1))

                bindings.Bind(KeyPress.Of Key.Space, fun () -> act ModelPickerAction.ToggleDefault)

                if panel.availableModels.IsSome then
                    bindings.Bind("R", fun () -> send frame (PanelMsg.ModelPicker ModelPickerMsg.Refresh)))

        PanelContent.build {
            yield saveDefaultToggle frame saveDefault (fun () -> act ModelPickerAction.ToggleDefault)

            if noProviders then
                yield
                    renderList
                        frame
                        ""
                        listHeight
                        None
                        [ "quick-setup",
                          "Quick setup…",
                          fun () -> send frame (PanelMsg.ModelPicker ModelPickerMsg.QuickSetup)
                          "advanced",
                          "Model limits & advanced…",
                          fun () -> send frame (PanelMsg.ModelPicker ModelPickerMsg.Advanced) ]
            else
                yield modelList

            match panel.availableModels |> Option.map snd with
            | Some(AvailableModelState.Loading _) -> yield renderInlineHint frame "Loading ChatGPT models…"
            | Some(AvailableModelState.Failed reason) -> yield renderInlineHint frame (reason + " · R refresh")
            | Some(AvailableModelState.Ready []) -> yield renderInlineHint frame "No visible ChatGPT models · R refresh"
            | Some(AvailableModelState.Ready _) -> yield renderInlineHint frame "R refresh ChatGPT models"
            | None -> ()

            if editing then
                let custom = ClientEditors.pageText panel FormField.CustomModel ""

                yield
                    renderPanelEntry
                        false
                        frame
                        "Custom model ID"
                        FormField.CustomModel
                        ""
                        (Some(fun () -> act (ModelPickerAction.ApplyProvider(customProvider, custom))))

            yield renderMenuHint frame "↑↓ model · ←→ effort · Enter apply · Space toggle default · Esc cancel"
        }

    let presentation frame (local: ModelPickerModel) =
        let provider = ClientState.modelPickerProvider frame.panel frame.state
        let model, effort = ClientState.modelPickerBinding frame.panel frame.state

        let current =
            match provider, model with
            | Some provider, Some model -> provider + " / " + model
            | _, value -> defaultArg value "Not set"

        let effort =
            local.effort
            |> Option.orElse effort
            |> Option.filter ((<>) "")
            |> Option.defaultValue "default"

        view frame (local.customModel |> Option.bind fst) local.saveDefault
        |> PanelWidgets.present
            (PanelSurface.Dock None)
            (PanelHeader.Title("Select model · " + current, "effort: " + effort + " (←/→)"))
            "↑↓ select · Enter open"
            ignore
