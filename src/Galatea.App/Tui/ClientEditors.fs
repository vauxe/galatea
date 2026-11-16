namespace Galatea.Tui

open Galatea.Protocol
open Galatea.Terminal

/// All editors live in one immutable store. Keys retain their concrete lifetime owner.
module ClientEditors =
    let editor key fallback (state: ClientSnapshot) =
        state.interaction.editors.TryFind key
        |> Option.defaultWith (fun () -> TextEditor fallback)

    let text key fallback state = (editor key fallback state).Text

    let panelEditor target field fallback state =
        editor (EditorKey.Panel(target, field)) fallback state

    let panelText target field fallback state =
        text (EditorKey.Panel(target, field)) fallback state

    let pageEditor (panel: ClientPanel) field fallback state =
        editor (EditorKey.Page(panel.viewIdentity, field)) fallback state

    let pageText panel field fallback state =
        (pageEditor panel field fallback state).Text

    let set key value (state: ClientSnapshot) =
        { state with
            interaction =
                { state.interaction with
                    editors = state.interaction.editors.Add(key, value) } }

    let setText key value state =
        let current = editor key value state

        set
            key
            (if current.Text = value then
                 current
             else
                 current.Replace value)
            state

    let setPanelText target field value state =
        setText (EditorKey.Panel(target, field)) value state

    let defaultValues target (model: ConversationPanelState) state =
        model.settings.defaultsDraft
        |> Option.map (fun draft ->
            draft.fields
            |> Seq.map (fun field -> field, panelText target (PanelField.Default field) "" state)
            |> Map.ofSeq)
        |> Option.defaultValue Map.empty

    let private refreshFields settings (state: ClientSnapshot) =
        let editors =
            state.interaction.editors
            |> Map.map (fun key editor ->
                match key with
                | EditorKey.Panel(target, PanelField.Default field) when
                    state.panelStates.TryFind target
                    |> Option.bind _.settings.defaultsDraft
                    |> Option.forall (fun draft -> not (draft.fields.Contains field))
                    ->
                    let value = SettingFields.savedField field (Some settings)
                    if editor.Text = value then editor else editor.Replace value
                | _ -> editor)

        { state with
            interaction =
                { state.interaction with
                    editors = editors } }

    let refreshDefaults target settings (state: ClientSnapshot) =
        let model =
            state.panelStates.TryFind target
            |> Option.defaultValue ConversationPanelState.empty

        let editors =
            state.interaction.editors
            |> Map.map (fun key editor ->
                match key with
                | EditorKey.Panel(owner, PanelField.Default field) when
                    owner = target
                    && model.settings.defaultsDraft
                       |> Option.forall (fun draft -> not (draft.fields.Contains field))
                    ->
                    let value = SettingFields.savedField field (Some settings)
                    if editor.Text = value then editor else editor.Replace value
                | _ -> editor)

        { state with
            interaction =
                { state.interaction with
                    editors = editors } }

    let confirmDefaults target submitted settings (state: ClientSnapshot) =
        let models =
            state.panelStates
            |> Map.change
                target
                (Option.map (fun model ->
                    match model.settings.defaultsDraft with
                    | Some draft when
                        ConfigurationDraft.request (defaultValues target model state) draft = Ok submitted
                        ->
                        { model with
                            settings =
                                { model.settings with
                                    defaultsDraft = None } }
                    | _ -> model))

        refreshFields settings { state with panelStates = models }

    let retainPages (state: ClientSnapshot) =
        let retained =
            seq {
                yield! state.panels |> Map.values |> Seq.map _.viewIdentity

                for model in state.panelStates |> Map.values do
                    yield! model.browserCache.browsers |> Map.values |> Seq.map _.viewIdentity
            }
            |> Set.ofSeq

        let editors =
            state.interaction.editors
            |> Map.filter (fun key _ ->
                match key with
                | EditorKey.Page(id, _) -> retained.Contains id
                | _ -> true)

        { state with
            interaction =
                { state.interaction with
                    editors = editors } }

/// Page and conversation actions share one typed route and one editor store.
module ClientPanelUpdate =
    let private conversation target action (state: ClientSnapshot) =
        let model =
            state.panelStates.TryFind target
            |> Option.defaultValue ConversationPanelState.empty

        let writeModel model state =
            { state with
                panelStates = state.panelStates.Add(target, model) }

        let key field = EditorKey.Panel(target, field)

        match action with
        | PanelAction.SetField(field, editor) -> state |> ClientEditors.set (key field) editor |> writeModel model
        | PanelAction.SetFieldText(field, value) -> state |> ClientEditors.setText (key field) value |> writeModel model
        | PanelAction.EditDefault(field, editor, version) ->
            state
            |> ClientEditors.set (key (PanelField.Default field)) editor
            |> writeModel
                { model with
                    settings =
                        { model.settings with
                            defaultsDraft = Some(ConfigurationDraft.set version field model.settings.defaultsDraft) } }
        | PanelAction.SelectDefaultField(field, value, version) ->
            let state =
                if state.interaction.editors.ContainsKey(key (PanelField.Default field)) then
                    state
                else
                    ClientEditors.setText (key (PanelField.Default field)) value state

            let draft = ConfigurationDraft.set version field model.settings.defaultsDraft

            writeModel
                { model with
                    settings =
                        { model.settings with
                            defaultsDraft =
                                Some
                                    { draft with
                                        selectedField = Some field } } }
                state
        | PanelAction.ReviewDefaults version ->
            writeModel
                { model with
                    settings =
                        { model.settings with
                            defaultsDraft =
                                model.settings.defaultsDraft
                                |> Option.map (fun draft -> { draft with version = version }) } }
                state
        | PanelAction.DiscardDefaults ->
            let editors =
                state.interaction.editors
                |> Map.filter (fun k _ ->
                    match k with
                    | EditorKey.Panel(owner, PanelField.Default _) -> owner <> target
                    | _ -> true)

            { state with
                interaction =
                    { state.interaction with
                        editors = editors } }
            |> writeModel
                { model with
                    settings =
                        { model.settings with
                            defaultsDraft = None } }
        | PanelAction.SetPart index ->
            writeModel
                { model with
                    item =
                        { model.item with
                            selectedPartIndex = index } }
                state
        | PanelAction.SetSettingsScope value ->
            writeModel
                { model with
                    settings = { model.settings with scope = value } }
                state
        | PanelAction.SelectSessionBudget value ->
            state
            |> ClientEditors.setText (key PanelField.TokenBudget) value
            |> writeModel
                { model with
                    settings =
                        { model.settings with
                            editingSessionBudget = true
                            selectedSessionField = None
                            defaultsDraft =
                                model.settings.defaultsDraft
                                |> Option.map (fun draft -> { draft with selectedField = None }) } }
        | PanelAction.SelectSessionField(field, value) ->
            state
            |> ClientEditors.setText (key (PanelField.Session field)) value
            |> writeModel
                { model with
                    settings =
                        { model.settings with
                            editingSessionBudget = false
                            selectedSessionField = Some field } }
        | PanelAction.ClearSelectedField ->
            writeModel
                { model with
                    settings =
                        { model.settings with
                            editingSessionBudget = false
                            selectedSessionField = None
                            defaultsDraft =
                                model.settings.defaultsDraft
                                |> Option.map (fun draft -> { draft with selectedField = None }) } }
                state
        | PanelAction.CancelGoalEdit ->
            writeModel
                { model with
                    goalEdit = GoalEdit.Viewing }
                state
        | _ -> state

    let update owner action state =
        match owner with
        | PanelOwner.Page id when ClientPanels.isActive id state ->
            let panel = state.panels[id]

            match action with
            | PanelAction.SetField(field, editor) ->
                ClientEditors.set (EditorKey.Page(panel.viewIdentity, field)) editor state
            | PanelAction.SetFieldText(field, value) ->
                ClientEditors.setText (EditorKey.Page(panel.viewIdentity, field)) value state
            | _ ->
                ClientPanels.update
                    id
                    (fun panel ->
                        { panel with
                            view = PanelViewState.update action panel.view })
                    state
        | PanelOwner.Page _ -> state
        | PanelOwner.Conversation target -> conversation target action state
