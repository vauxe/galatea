namespace Galatea.Tui

open Galatea.Terminal
open Galatea.Protocol
open Galatea.App.Common

open PanelWidgets

module internal ModelPicker =
    open ClientState
    open ClientRequests
    open ClientConversations

    let update action (state: ClientSnapshot) =
        match state.panel with
        | Some { state = PanelPage.ModelPicker local } ->
            let alsoSaveDefault = local.saveDefault
            let activeModel, _ = modelPickerBinding state
            let activeProvider = modelPickerProvider state

            let apply (provider: string option) (model: string) =
                let model = model.Trim()
                let _, effort = pickerEffort local provider (Some model) state
                let view = conversation state
                let snapshot = state.conversationDefaults

                if model = "" then
                    validationFailed ClientOperation.Binding "Enter a model ID." state
                elif
                    snapshot
                    |> Option.exists (fun config ->
                        provider
                        |> Option.exists (fun name ->
                            config.config.providers |> Option.forall (Map.containsKey name >> not)))
                then
                    validationFailed ClientOperation.Binding "Choose a configured provider." state
                elif alsoSaveDefault && (snapshot.IsNone || provider.IsNone) then
                    validationFailed ClientOperation.Binding "Load configuration and choose a provider first." state
                else
                    let replacement =
                        snapshot
                        |> Option.bind _.config.model
                        |> Option.filter (fun dto -> Some dto.provider = provider)
                        |> Option.defaultValue
                            {
                                provider = defaultArg provider ""
                                model = model
                                reasoning_effort = None
                                reasoning_summary = None
                                max_tokens = None
                                context_window = None
                            }
                        |> fun dto ->
                            { dto with
                                model = model
                                reasoning_effort = effort
                            }

                    let next, effects =
                        match view.session with
                        | Some session ->
                            let binding =
                                { BindingRequest.empty with
                                    provider = provider
                                    model = Some model
                                    reasoning_effort = Change.replace effort
                                }

                            let id, next = requestId state

                            let context =
                                match alsoSaveDefault, snapshot with
                                | true, Some config ->
                                    RequestContext.SaveDefaultAfterBind(
                                        config.version,
                                        ConfigurationSection.Model(Some replacement)
                                    )
                                | _ -> RequestContext.Default

                            sendRequest context (Request.Control(id, ControlRequest.Bind(session, binding))) next
                        | None ->
                            change
                                state.selected
                                (fun view ->
                                    (view
                                     |> ConversationState.providerChoice (view.providerChoice.choose provider)
                                     |> ConversationState.modelChoice (BindingChoice.Explicit model)
                                     |> ConversationState.effortChoice (BindingChoice.effort effort)))
                                state,
                            []

                    if view.session.IsSome && effects.IsEmpty then
                        next, effects
                    else
                        let next, saves =
                            match alsoSaveDefault, view.session, snapshot with
                            | true, None, Some config ->
                                saveChatDefault
                                    state.selected
                                    true
                                    config.version
                                    (ConfigurationSection.Model(Some replacement))
                                    next
                            | _ -> next, []

                        let closed, cleanup = closePanel next

                        let feedback =
                            if not effects.IsEmpty || not saves.IsEmpty then
                                ClientFeedback.progress
                                    (if alsoSaveDefault then
                                         "Saving default model…"
                                     else
                                         "Updating model…")
                                    closed.feedback
                            elif not alsoSaveDefault then
                                ClientFeedback.confirm ("Draft model: " + model + ".") closed.feedback
                            else
                                closed.feedback

                        { closed with feedback = feedback }, effects @ saves @ cleanup

            match action with
            | ModelPickerAction.StepEffort delta ->
                let provider, model = pickerHighlight local state

                match pickerEffort local provider model state with
                | ReasoningSupport.Supported(levels, _), Some effort ->
                    let value =
                        SettingFields.cycleChoice levels effort delta |> Option.defaultValue effort

                    PanelRouter.update
                        (fun panel ->
                            { panel with
                                state = PanelPage.ModelPicker { local with effort = Some value }
                            })
                        state,
                    []
                | _ -> state, []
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
                                            customModel = Some(provider, Galatea.Terminal.TextEditor value)
                                        }
                            })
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
                                        saveDefault = not alsoSaveDefault
                                    }
                        })
                    state,
                []
        | _ -> state, []


    let view (frame: PanelRenderFrame) (local: ModelPickerModel) =
        let panel = frame.panel
        let activeModel, _ = ClientState.modelPickerBinding frame.state
        let settings = frame.state.conversationDefaults
        let activeProvider = ClientState.modelPickerProvider frame.state
        let editing = panel.settingField = Some FormField.CustomModel

        let act action =
            send frame (PanelMsg.ModelPicker(ModelPickerMsg.Edit action))

        let noProviders =
            settings
            |> Option.exists (fun settings -> SettingFields.providerChoices (Some settings) |> List.isEmpty)

        let rows = pickerModels frame.state activeProvider activeModel local
        let filtering = local.filter.Text.Trim() <> ""

        let selected =
            local.selected
            |> Option.orElseWith (fun () ->
                activeModel
                |> Option.map (fun model ->
                    if SettingFields.modelChoicesFor activeProvider settings |> List.contains model then
                        ModelSelection.Model(activeProvider, model)
                    else
                        ModelSelection.Custom activeProvider))

        let groups =
            [
                for provider, models in rows do
                    defaultArg provider "Current provider",
                    [
                        for model, label in models do
                            let marker =
                                if provider = activeProvider && Some model = activeModel then
                                    " · ✓"
                                else
                                    ""

                            ModelSelection.Model(provider, model),
                            label + marker,
                            fun () -> act (ModelPickerAction.ApplyProvider(provider, model))
                        if not filtering then
                            ModelSelection.Custom provider,
                            "Custom model…",
                            fun () -> act (ModelPickerAction.EditCustom provider)
                    ]
                if not filtering then
                    "",
                    [
                        ModelSelection.Advanced,
                        "Model limits & advanced…",
                        fun () -> send frame (PanelMsg.ModelPicker ModelPickerMsg.Advanced)
                    ]
            ]

        let discovery =
            availableModelsTarget panel frame.state
            |> Option.bind frame.state.availableModels.TryFind
            |> Option.map _.state

        let hasModels =
            match discovery with
            | Some(AvailableModelState.Ready(_ :: _)) -> true
            | _ -> false

        let listHeight =
            let extra = if hasModels then 1 else 0
            max 1 (min (7 + extra) (frame.height + extra - (if panel.settingField.IsSome then 6 else 4)))

        let choices =
            groups
            |> List.collect snd
            |> List.mapi (fun index (choice, _, _) -> string<int> index, choice)
            |> Map.ofList

        let keys =
            choices |> Map.toSeq |> Seq.map (fun (id, choice) -> choice, id) |> Map.ofSeq

        let select id =
            send frame (PanelMsg.SelectModel choices[id])

        let modelList =
            groups
            |> List.map (fun (title, rows) ->
                title, List.map (fun (choice, label, activate) -> keys[choice], label, activate) rows)
            |> flattenMenuGroups
            |> renderGroupedList frame PanelList.Models (selected |> Option.bind keys.TryFind) select listHeight None
            |> Ui.bind (fun bindings ->
                TerminalKeys.bindPress bindings (KeyPress.Of Key.Left) (fun () ->
                    act (ModelPickerAction.StepEffort -1))

                TerminalKeys.bindPress bindings (KeyPress.Of Key.Right) (fun () ->
                    act (ModelPickerAction.StepEffort 1))

                bindings.Bind(KeyPress.Of Key.Space, fun () -> act ModelPickerAction.ToggleDefault))

        PanelContent.build {
            if settings.IsSome && not noProviders then
                yield saveDefaultToggle frame local.saveDefault (fun () -> act ModelPickerAction.ToggleDefault)

            let provider, model = pickerHighlight local frame.state

            let opensCustom = not editing && selected = Some(ModelSelection.Custom provider)

            let support = pickerEffort local provider model frame.state

            let effort =
                match model, support with
                | Some slug, (ReasoningSupport.Supported _, Some value) when settings.IsSome && not rows.IsEmpty ->
                    Some(slug, value)
                | _ -> None

            match effort with
            | Some(slug, value) ->
                yield
                    Ui.inlineButton
                        (TerminalTheme.reasoningEffortStyle frame.palette value)
                        ("Reasoning effort  ‹ " + value + " ›  (←/→)")
                        (fun () -> act (ModelPickerAction.StepEffort 1))
                    |> Ui.key (buttonKey panel "reasoning")
                    |> Ui.bind (fun bindings ->
                        bindings.Bind("Left", fun () -> act (ModelPickerAction.StepEffort -1))
                        bindings.Bind("Right", fun () -> act (ModelPickerAction.StepEffort 1))

                        bindings.Bind(
                            KeyPress.Of Key.Enter,
                            fun () ->
                                if opensCustom then
                                    act (ModelPickerAction.EditCustom provider)
                                else
                                    act (ModelPickerAction.ApplyProvider(provider, slug))
                        ))
                    |> Ui.fixedHeight 1
            | _ ->
                match support with
                | ReasoningSupport.Unknown, Some value when not rows.IsEmpty ->
                    yield renderInlineHint frame ("Reasoning effort  " + value + "  (custom · edit in /config)")
                | _ -> ()

            let target = availableModelsTarget panel frame.state
            let label = target |> Option.flatten |> Option.defaultValue "provider"

            match discovery with
            | Some(AvailableModelState.Loading(_, previous)) ->
                yield
                    renderInlineHint
                        frame
                        ((if previous.IsSome then
                              "Refreshing models from "
                          else
                              "Loading models from ")
                         + label
                         + "…")
            | Some(AvailableModelState.Failed(reason, _)) ->
                yield
                    Ui.styled
                        (TerminalTheme.foreground frame.palette.Attention)
                        (safeDisplay (label + ": " + reason + " · R refresh"))
            | Some(AvailableModelState.Ready []) ->
                yield renderInlineHint frame ("No models returned by " + label + " · R refresh")
            | _ -> ()

            if settings.IsNone then
                yield
                    renderInlineHint
                        frame
                        (if panel.request.IsSome then
                             "Loading model settings…"
                         else
                             "Model settings unavailable.")
            elif noProviders then
                yield renderInlineHint frame "No providers configured. Run Setup to add a provider."

                yield
                    renderList
                        frame
                        PanelList.Models
                        (if selected = Some ModelSelection.Advanced then
                             Some "advanced"
                         else
                             None)
                        (fun id ->
                            if id = "advanced" then
                                send frame (PanelMsg.SelectModel ModelSelection.Advanced))
                        listHeight
                        None
                        [
                            "setup", "Setup…", fun () -> send frame (PanelMsg.ModelPicker ModelPickerMsg.Setup)
                            "advanced",
                            "Model limits & advanced…",
                            fun () -> send frame (PanelMsg.ModelPicker ModelPickerMsg.Advanced)
                        ]
            else
                yield modelList

            if editing && not noProviders then
                let custom = ClientEditors.pageText panel FormField.CustomModel ""

                yield
                    renderPanelEntry
                        false
                        frame
                        "Custom model ID"
                        FormField.CustomModel
                        ""
                        (Some(fun () ->
                            act (ModelPickerAction.ApplyProvider(local.customModel |> Option.bind fst, custom))))

            let hint =
                if settings.IsNone then
                    "Esc close"
                elif noProviders then
                    "Enter open · Esc close"
                elif filtering then
                    "↓ list · Enter select · Esc clear filter"
                elif
                    effort.IsSome
                    && frame.state.interaction.terminal.FocusedKey = buttonKey panel "reasoning"
                then
                    (if opensCustom then "Enter edit model" else "Enter apply")
                    + " · ←→ effort · Space cycle"
                elif effort.IsSome then
                    "Enter apply · ←→ effort · Space default"
                else
                    "↑↓ model · Enter apply · Space default"

            let refresh = " · R refresh"

            yield
                renderMenuHint
                    frame
                    (if hasModels && hint.Length + refresh.Length + 4 <= frame.width then
                         hint + refresh
                     else
                         hint)
        }

    let presentation (frame: PanelRenderFrame) (local: ModelPickerModel) =
        let provider = ClientState.modelPickerProvider frame.state
        let model, _ = ClientState.modelPickerBinding frame.state

        let current =
            match provider, model with
            | Some provider, Some model -> provider + " / " + model
            | _, value -> defaultArg value "Not set"

        let configured =
            frame.state.conversationDefaults
            |> SettingFields.providerChoices
            |> List.isEmpty
            |> not

        let header =
            if configured then
                renderFilterHeading
                    frame
                    "Select model"
                    (Some current)
                    None
                    FormField.ModelFilter
                    "/ filter"
                    (fun () -> renderDispatch frame (ClientAction.FocusPanelList PanelList.Models))
                    PanelList.Models
                |> PanelHeader.FilterBar
            else
                PanelHeader.Title("Select model · " + current, "")

        let shortcuts (bindings: Bindings) =
            let focus = frame.state.focusOrigin.key

            if
                configured
                && not (
                    [ FormField.ModelFilter; FormField.CustomModel ]
                    |> List.exists (fun field -> focus = Some(entryKey frame.panel field))
                )
            then
                bindings.Bind("/", fun () -> renderDispatch frame (ClientAction.FocusPanelFilter FormField.ModelFilter))

                match availableModelsTarget frame.panel frame.state with
                | Some provider ->
                    match frame.state.availableModels.TryFind provider |> Option.map _.state with
                    | Some(AvailableModelState.Loading _) -> ()
                    | _ -> bindings.Bind("R", fun () -> send frame (PanelMsg.ModelPicker ModelPickerMsg.Refresh))
                | _ -> ()

        view frame local
        |> PanelWidgets.present (PanelSurface.Dock None) header "↑↓ select · Enter open" shortcuts
