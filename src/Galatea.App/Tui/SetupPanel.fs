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
        let list = renderList frame
        let defaultDraftControls = renderDefaultDraftControls frame

        rows.Add(renderInspectorTabs frame)
        let saved = settings |> Option.map _.saved

        rows.Add(renderSectionHeader frame "Provider & Credentials")

        for name in
            [ SettingField.Kind
              SettingField.Model
              SettingField.KeyEnvironment
              SettingField.AuthFile
              SettingField.BaseUrl ] do
            let value = defaultValue name (SettingFields.field name saved)

            rows.Add(renderEntryWithLabel frame name.key name.label (PanelField.Default name) value)

        rows.Add(renderSectionHeader frame "Provider Presets")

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

        let currentCandidateModel =
            defaultValue SettingField.Model (SettingFields.field SettingField.Model saved)

        rows.Add(renderSectionHeader frame "Model Presets")

        rows.Add(
            list (
                choices
                |> List.map (fun name ->
                    let tag =
                        if name = currentCandidateModel then
                            "selected"
                        else
                            "select"

                    name, formatMenuRow frame.width name tag, fun () -> editDefault SettingField.Model name)
            )
        )

        rows.Add(mutedNote frame "Variable names or file paths only — never paste secrets.")
        defaultDraftControls ()

        if not savingDefaults then
            rows.Add(buttons [ button "Save defaults" (fun () -> dispatch ClientAction.ApplyDefaults) ])
