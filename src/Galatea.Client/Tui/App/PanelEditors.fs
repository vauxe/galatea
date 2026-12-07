namespace Galatea.Tui

open Galatea.Protocol
open Galatea.Terminal

/// All editors live in one immutable store. Keys retain their concrete lifetime owner.
module ClientEditors =
    let editor key fallback (state: ClientSnapshot) =
        state.interaction.editors.TryFind key
        |> Option.defaultWith (fun () -> TextEditor fallback)

    let text key fallback state = (editor key fallback state).Text

    let pageEditor (panel: ClientPanel) field fallback =
        panel.tryEditor field |> Option.defaultWith (fun () -> TextEditor fallback)

    let pageText panel field fallback = (pageEditor panel field fallback).Text

    let set key value (state: ClientSnapshot) =
        { state with
            interaction =
                { state.interaction with
                    editors = state.interaction.editors.Add(key, value)
                }
        }

    let setText key value state =
        let current = editor key value state

        set
            key
            (if current.Text = value then
                 current
             else
                 current.Replace value)
            state

module ClientPanelUpdate =
    let update action state =
        let update (panel: ClientPanel) =
            match action with
            | PanelAction.ClearSelectedField -> ClientPanel.clearSettingEdit panel
            | PanelAction.SetField((FormField.Detail _ | FormField.Group _), _)
            | PanelAction.SetFieldText((FormField.Detail _ | FormField.Group _), _) when
                (PanelRouter.activeRequest state panel).IsSome
                ->
                panel
            | PanelAction.SetField(field, editor) -> ClientPanel.withEditor field editor panel
            | PanelAction.SetFieldText(field, value) ->
                let editor = ClientEditors.pageEditor panel field value
                let editor = if editor.Text = value then editor else editor.Replace value

                ClientPanel.withEditor field editor panel
            | _ -> PanelInteraction.update action panel

        let next = PanelRouter.update update state

        match next.panel, action with
        | Some panel, PanelAction.SetHubRow _ when panel.name = PanelKind.Hub ->
            let terminal = next.interaction.terminal
            let key = panel.listViewKey PanelList.Hub

            { next with
                interaction =
                    { next.interaction with
                        terminal =
                            { terminal with
                                View =
                                    { terminal.View with
                                        Lists = terminal.View.Lists.Remove key
                                    }
                            }
                    }
            }
        | Some panel,
          (PanelAction.SetField(FormField.CustomModel, _) | PanelAction.SetFieldText(FormField.CustomModel, _)) ->
            { next with
                interaction =
                    { next.interaction with
                        focusIntent =
                            FocusIntent.Return(
                                {
                                    key = Some(panel.ControlKey(PanelKeys.entry panel.name FormField.CustomModel))
                                    region = FocusRegion.Panel
                                },
                                false
                            )
                    }
            }
        | Some panel, PanelAction.ClearSelectedField when
            state.panel |> Option.exists (fun panel -> panel.settingField.IsSome)
            ->
            { next with
                interaction =
                    { next.interaction with
                        focusIntent =
                            FocusIntent.Return(
                                {
                                    key = Some(panel.listViewKey PanelList.Models)
                                    region = FocusRegion.Panel
                                },
                                false
                            )
                    }
            }
        | _ -> next
