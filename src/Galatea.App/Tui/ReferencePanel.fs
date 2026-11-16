namespace Galatea.Tui

open System
open System.Collections.Generic
open System.IO
open System.Text
open System.Text.Json
open System.Text.RegularExpressions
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
        let selected = ClientComposer.referenceSelected state |> Option.map _.path

        rows.Add(
            text (
                if panel.request.IsSome then
                    "Searching references…"
                else
                    let action = if candidates.IsEmpty then " search" else " attach"

                    let keys action =
                        ClientKeys.keysFor action |> String.concat "/"

                    "References · "
                    + keys KeyActionId.ComposerSend
                    + action
                    + " · "
                    + keys KeyActionId.PanelDismiss
                    + " close"
            )
        )

        if candidates.IsEmpty && panel.request.IsNone then
            rows.Add(text "No matching references")

        rows.Add(
            Ui.listBox
                { Items = candidates |> List.map _.path
                  ValueColumns = []
                  ActiveWhenUnfocused = true
                  ViewKey = Some(panel.listViewKey PanelListSlot.Completion)
                  Selected =
                    candidates
                    |> List.tryFindIndex (fun item -> Some item.path = selected)
                    |> Option.defaultValue 0
                  OnFocus =
                    fun index ->
                        candidates
                        |> List.tryItem index
                        |> Option.iter (fun item ->
                            changePage (
                                PanelAction.SelectList(
                                    { panel = PanelKind.Reference
                                      slot = PanelListSlot.Completion },
                                    item.path
                                )
                            ))
                  OnActivate =
                    fun index ->
                        candidates
                        |> List.tryItem index
                        |> Option.iter (fun item ->
                            dispatch (
                                ClientState.workspace (WorkspaceAction.CaptureFile(item.path, 0L, None, None)) state
                            )) }
            |> Ui.key (PanelControlKey.list PanelKind.Reference PanelListSlot.Completion)
            |> Ui.fixedHeight (max 1 (min 6 candidates.Length))
        )

        panel.notice |> Option.iter (Ui.wrapped >> rows.Add)
