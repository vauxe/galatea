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

module internal RenamePanel =
    let view (frame: PanelRenderFrame) =
        let state = frame.state
        let panel = frame.panel
        let rows = frame.rows
        let dispatch = renderDispatch frame
        let panelState = ClientState.panelModel state

        let defaultsDraft = panelState.defaultsDraft

        let selectedField =
            if panelState.settingsScope = SettingsScope.Defaults then
                defaultsDraft |> Option.bind _.selectedField
            else
                panelState.selectedSessionField

        let settingsScope = panelState.settingsScope

        let fieldKey =
            match panel.name with
            | PanelKind.Settings ->
                selectedField
                |> Option.map (
                    if settingsScope = SettingsScope.Defaults then
                        PanelField.Default
                    else
                        PanelField.Session
                )
            | PanelKind.Rename -> Some PanelField.SessionTitle
            | _ -> None

        let liveDraft = renderLiveDraft frame
        let button = renderButton frame
        let entry = renderEntry frame

        rows.Add(
            text (
                "Current Session: "
                + (ClientState.selectedSession state
                   |> Option.map SessionDisplay.snapshot
                   |> Option.defaultValue "New session")
            )
        )

        rows.Add(entry "Title" fieldKey.Value (liveDraft ()))
        frame.enterAction <- (fun () -> dispatch (ClientAction.RenameSession(liveDraft ())))
        rows.Add(button "Rename" frame.enterAction)
