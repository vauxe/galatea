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

    let pageEditor (panel: ClientPanel) field fallback =
        panel.editors.TryFind field
        |> Option.defaultWith (fun () -> TextEditor fallback)

    let pageText panel field fallback = (pageEditor panel field fallback).Text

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

module ClientPanelUpdate =
    let private updateEditor key action state =
        match action with
        | PanelAction.SetField(field, editor) -> ClientEditors.set (key field) editor state
        | PanelAction.SetFieldText(field, value) -> ClientEditors.setText (key field) value state
        | _ -> state

    let update owner action state =
        match owner with
        | PanelOwner.Active ->
            let setEditor field (editor: TextEditor) (panel: ClientPanel) =
                { panel with
                    editors = panel.editors.Add(field, editor) }

            let update (panel: ClientPanel) =
                match action with
                | PanelAction.ClearSelectedField -> ClientPanel.clearSettingEdit panel
                | PanelAction.SetField(PanelField.Detail _, _)
                | PanelAction.SetFieldText(PanelField.Detail _, _) when panel.request.IsSome -> panel
                | PanelAction.SetField(field, editor) -> setEditor field editor panel
                | PanelAction.SetFieldText(field, value) ->
                    let editor = ClientEditors.pageEditor panel field value
                    let editor = if editor.Text = value then editor else editor.Replace value

                    setEditor field editor panel
                | _ -> PanelInteraction.update action panel

            let next = ClientPanels.update update state

            match next.panel, action with
            | Some panel, PanelAction.SetWorkspaceRow _ when panel.name = PanelKind.Workspace ->
                let terminal = next.interaction.terminal
                let key = panel.listViewKey PanelListSlot.Main

                { next with
                    interaction =
                        { next.interaction with
                            terminal =
                                { terminal with
                                    View =
                                        { terminal.View with
                                            Lists = terminal.View.Lists.Remove key } } } }
            | Some panel,
              (PanelAction.SetField(PanelField.CustomModel, _) | PanelAction.SetFieldText(PanelField.CustomModel, _)) ->
                { next with
                    interaction =
                        { next.interaction with
                            focusIntent =
                                FocusIntent.Return(
                                    { key = Some(PanelControlKey.entry panel.name PanelField.CustomModel)
                                      region = FocusRegion.Panel },
                                    false
                                ) } }
            | Some _, PanelAction.ClearSelectedField when
                state.panel |> Option.exists (fun panel -> panel.settingField.IsSome)
                ->
                { next with
                    interaction =
                        { next.interaction with
                            focusIntent =
                                FocusIntent.Return(
                                    { key = Some(PanelControlKey.list PanelKind.ModelPicker PanelListSlot.Main)
                                      region = FocusRegion.Panel },
                                    false
                                ) } }
            | _ -> next
        | PanelOwner.Conversation target -> updateEditor (fun field -> EditorKey.Panel(target, field)) action state
        | PanelOwner.RoomMember(room, session) ->
            match action with
            | PanelAction.SetField(PanelField.QuestionAnswer question, editor) ->
                ClientEditors.set (EditorKey.RoomAnswer(room, session, question)) editor state
            | _ -> state
