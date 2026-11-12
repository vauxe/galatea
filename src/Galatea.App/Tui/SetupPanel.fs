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

module internal SetupPanel =
    let view (frame: PanelRenderFrame) =
        let state = frame.state
        let panel = frame.panel
        let rows = frame.rows
        let dispatch = renderDispatch frame
        let settings = panel.data |> Option.bind ClientPanelData.settings

        let savingDefaults = ClientRequests.savingDefaults state

        let editDefault = renderEditDefault frame
        let defaultValue = renderDefaultValue frame
        let button = renderButton frame
        let entry = renderEntry frame
        let list = renderList frame
        let defaultDraftControls = renderDefaultDraftControls frame

        defaultDraftControls ()
        let saved = settings |> Option.map _.saved

        for name in
            [ SettingField.Kind
              SettingField.Model
              SettingField.KeyEnvironment
              SettingField.AuthFile
              SettingField.BaseUrl ] do
            let value = defaultValue name (SettingFields.field name saved)

            rows.Add(entry name.key (PanelField.Default name) value)

        rows.Add(
            buttons (
                [ "stub"
                  "openai-responses"
                  "openai-chat"
                  "openai-chatgpt"
                  "anthropic"
                  "deepseek-chat"
                  "deepseek-responses" ]
                |> List.map (fun kind -> button kind (fun () -> editDefault SettingField.Kind kind))
            )
        )

        let choices = settings |> Option.map _.model_choices |> Option.defaultValue []

        rows.Add(
            list (
                choices
                |> List.map (fun name -> name, name, fun () -> editDefault SettingField.Model name)
            )
        )

        rows.Add(text "Enter environment variable names or authentication file paths. Never paste a secret here.")

        if not savingDefaults then
            rows.Add(button "Save defaults" (fun () -> dispatch ClientAction.ApplyDefaults))
