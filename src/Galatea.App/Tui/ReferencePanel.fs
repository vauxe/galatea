namespace Galatea.Tui

open System
open Galatea.Terminal
open Galatea.Protocol

open PanelControls

module internal ReferencePanel =
    let view (frame: PanelRenderFrame) =
        let state = frame.state
        let panel = frame.panel
        let rows = frame.rows
        let dispatch = renderDispatch frame
        let changePage = renderChangePage frame

        let candidates = ClientComposer.referenceCandidates state
        let selected = ClientComposer.referenceSelected state

        let keys action =
            ClientKeys.keysFor action |> String.concat "/"

        let action = if candidates.IsEmpty then " search" else " insert"

        rows.Add(
            text (
                "Paths · "
                + keys KeyActionId.ComposerSend
                + action
                + " · "
                + keys KeyActionId.PanelDismiss
                + " close"
            )
        )

        if candidates.IsEmpty then
            rows.Add(text "No matching paths")

        rows.Add(
            Ui.listBox
                { Items = candidates
                  ValueColumns = []
                  ActiveWhenUnfocused = true
                  ViewKey = Some(panel.listViewKey PanelListSlot.Completion)
                  Selected =
                    candidates
                    |> List.tryFindIndex (fun path -> Some path = selected)
                    |> Option.defaultValue 0
                  OnFocus =
                    fun index ->
                        candidates
                        |> List.tryItem index
                        |> Option.iter (fun path ->
                            changePage (
                                PanelAction.SelectList(
                                    { panel = PanelKind.Reference
                                      slot = PanelListSlot.Completion },
                                    path
                                )
                            ))
                  OnActivate =
                    fun index ->
                        candidates
                        |> List.tryItem index
                        |> Option.iter (fun path -> dispatch (ClientAction.CompleteReference path)) }
            |> Ui.key (PanelControlKey.list PanelKind.Reference PanelListSlot.Completion)
            |> Ui.fixedHeight (max 1 (min 6 candidates.Length))
        )

        panel.notice |> Option.iter (Ui.wrapped >> rows.Add)
