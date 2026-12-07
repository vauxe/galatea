namespace Galatea.Tui

open Galatea.Terminal
open Galatea.Protocol
open Galatea.App.Common

open PanelWidgets

module internal ModelPicker =
    open ClientState
    open ClientConversations

    let update action (state: ClientSnapshot) =
        match state.panel with
        | Some { state = PanelPage.ModelPicker local } ->
            let activeModel, _ = modelPickerBinding state
            let activeProvider = modelPickerProvider state

            let apply (provider: string option) (model: string) =
                let model = model.Trim()

                let _, effort =
                    pickerEffort local (provider |> Option.orElse activeProvider) (Some model) state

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
                else
                    let defaults = SettingsActions.modelDefault provider (Some model) effort state

                    let next, effects =
                        match view.session with
                        | Some session ->
                            let binding =
                                { BindingRequest.empty with
                                    provider = provider
                                    model = Some model
                                    reasoning_effort = Change.replace effort
                                }

                            SettingsActions.bindWithDefault session binding defaults state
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
                            match view.session, defaults with
                            | None, Some(version, section) -> saveChatDefault state.selected true version section next
                            | _ -> next, []

                        let closed, cleanup = closePanel next

                        let feedback =
                            if not effects.IsEmpty || not saves.IsEmpty then
                                ClientFeedback.progress
                                    (if defaults.IsSome then
                                         "Saving default model…"
                                     else
                                         "Updating model…")
                                    closed.feedback
                            elif defaults.IsNone then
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
                    if provider.IsNone || provider = activeProvider then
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
        | _ -> state, []


    let private discovery panel (state: ClientSnapshot) =
        availableModelsTarget panel state
        |> Option.bind (fun target ->
            state.availableModels.TryFind target
            |> Option.map (fun entry -> defaultArg target "provider", entry.state))

    let discoveryActivity panel state =
        match discovery panel state with
        | Some(label, AvailableModelState.Loading(_, previous)) ->
            let activity =
                if previous.IsSome then
                    "Refreshing models from "
                else
                    "Loading models from "

            Some(safeDisplay (activity + label + "…"))
        | _ -> None

    let view (frame: PanelRenderFrame) (local: ModelPickerModel) =
        let panel = frame.panel
        let activeModel, _ = ClientState.modelPickerBinding frame.state
        let settings = frame.state.conversationDefaults
        let activeProvider = ClientState.modelPickerProvider frame.state
        let editing = panel.settingField = Some FormField.CustomModel

        let act action =
            send frame (PanelMsg.ModelPicker(ModelPickerMsg.Edit action))

        let select selection =
            send frame (PanelMsg.SelectModel selection)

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
                    if
                        rows
                        |> List.exists (fun (provider, models) ->
                            provider = activeProvider && models |> List.exists (fst >> (=) model))
                    then
                        ModelSelection.Model(activeProvider, model)
                    else
                        ModelSelection.Custom activeProvider))

        let groups =
            [
                for provider, models in rows do
                    defaultArg provider "Current provider",
                    [
                        for model, (label, secondary) in models do
                            ModelSelection.Model(provider, model),
                            PanelRowText.Styled
                                [
                                    label, None
                                    for text in Option.toList secondary do
                                        " · " + text, Some frame.palette.Muted
                                    if provider = activeProvider && Some model = activeModel then
                                        " · ✓", Some frame.palette.Accent
                                ],
                            fun () -> act (ModelPickerAction.ApplyProvider(provider, model))
                        if not filtering then
                            ModelSelection.Custom provider,
                            PanelRowText.Plain "Custom model…",
                            fun () -> act (ModelPickerAction.EditCustom provider)
                    ]
                if not filtering then
                    "",
                    [
                        ModelSelection.Advanced,
                        PanelRowText.Plain "Model limits & advanced…",
                        fun () -> send frame (PanelMsg.ModelPicker ModelPickerMsg.Advanced)
                    ]
            ]

        let discovery = discovery panel frame.state

        let hasModels =
            match discovery with
            | Some(_, AvailableModelState.Ready(_ :: _)) -> true
            | _ -> false

        let provider, model = pickerHighlight local frame.state
        let showEffortRow = settings.IsSome && not noProviders && not rows.IsEmpty

        let effort =
            match selected, model, pickerEffort local provider model frame.state with
            | Some(ModelSelection.Custom _), _, _ -> None
            | _, Some slug, (ReasoningSupport.Supported _, Some value) when showEffortRow -> Some(slug, value)
            | _ -> None

        let details =
            [
                if showEffortRow then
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
                                    fun () -> act (ModelPickerAction.ApplyProvider(provider, slug))
                                ))
                            |> Ui.fixedHeight 1
                    | None -> yield Ui.empty |> Ui.fixedHeight 1

                match discovery with
                | Some(label, AvailableModelState.Failed(reason, _)) ->
                    yield PanelWidgets.attentionNote frame.palette (label + ": " + reason + " · R refresh")
                | Some(label, AvailableModelState.Ready []) ->
                    yield mutedNote frame ("No models returned by " + label + " · R refresh")
                | _ -> ()

                let settingsHint =
                    match settings with
                    | Some _ when noProviders -> Some "No providers configured. Run Setup to add a provider."
                    | None when panel.request.IsSome -> Some "Loading model settings…"
                    | None -> Some "Model settings unavailable."
                    | _ -> None

                for hint in Option.toList settingsHint do
                    yield
                        Ui.spans Ellipsis [ [ Ui.span hint (TerminalTheme.foreground frame.palette.Muted) ] ]
                        |> Ui.fixedHeight 1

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
            ]

        let listHeight =
            let nonListRows =
                details |> List.sumBy (fun element -> UiMeasure.height element frame.width)

            max 1 (frame.height - nonListRows)

        let body =
            if settings.IsNone || noProviders then
                [
                    yield
                        renderList
                            frame
                            PanelList.Models
                            (match local.selected with
                             | Some ModelSelection.Advanced when noProviders -> Some "advanced"
                             | _ -> None)
                            (fun id ->
                                let selection =
                                    match id with
                                    | "advanced" -> Some ModelSelection.Advanced
                                    | _ -> None

                                select selection)
                            listHeight
                            None
                            [
                                if noProviders then
                                    yield
                                        "setup",
                                        "Setup…",
                                        fun () -> send frame (PanelMsg.ModelPicker ModelPickerMsg.Setup)

                                    yield
                                        "advanced",
                                        "Model limits & advanced…",
                                        fun () -> send frame (PanelMsg.ModelPicker ModelPickerMsg.Advanced)
                                else
                                    yield "custom", "Custom model…", fun () -> act (ModelPickerAction.EditCustom None)
                            ]
                    yield! details
                ]
            else
                let choices =
                    groups
                    |> List.collect snd
                    |> List.mapi (fun index (choice, _, _) -> string<int> index, choice)
                    |> Map.ofList

                let keys =
                    choices |> Map.toSeq |> Seq.map (fun (id, choice) -> choice, id) |> Map.ofSeq

                let modelList =
                    groups
                    |> List.map (fun (title, rows) ->
                        title, List.map (fun (choice, label, activate) -> keys[choice], label, activate) rows)
                    |> flattenMenuGroups
                    |> renderRows
                        frame
                        PanelList.Models
                        (selected |> Option.bind keys.TryFind)
                        (fun id -> select (Some choices[id]))
                        listHeight
                        None
                        id
                    |> Ui.bind (fun bindings ->
                        if effort.IsSome then
                            TerminalKeys.bindPress bindings (KeyPress.Of Key.Left) (fun () ->
                                act (ModelPickerAction.StepEffort -1))

                            TerminalKeys.bindPress bindings (KeyPress.Of Key.Right) (fun () ->
                                act (ModelPickerAction.StepEffort 1)))

                modelList :: details

        PanelContent.build {
            yield! body

            let hint =
                if settings.IsNone || noProviders then
                    "Enter open"
                elif filtering then
                    "↓ list · Enter select"
                elif
                    effort.IsSome
                    && frame.state.interaction.terminal.FocusedKey = buttonKey panel "reasoning"
                then
                    "Enter apply · ←→ effort · Space cycle"
                elif effort.IsSome then
                    "Enter apply · ←→ effort"
                else
                    "↑↓ model · Enter apply"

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
        let model, effort = ClientState.modelPickerBinding frame.state

        let current =
            match provider, model with
            | Some provider, Some model -> provider + " / " + model
            | _, value -> defaultArg value "Not set"

        let current =
            match effort with
            | Some value when
                reasoningSupport frame.state.conversationDefaults provider model frame.state = ReasoningSupport.Unknown
                ->
                current + " · " + value + " (custom · /config)"
            | _ -> current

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
        |> PanelWidgets.present (PanelSurface.Dock None) header "" shortcuts
