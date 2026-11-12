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

module internal SettingsPanel =
    let view (frame: PanelRenderFrame) =
        let state = frame.state
        let panel = frame.panel
        let rows = frame.rows
        let dispatch = renderDispatch frame
        let change = renderChange frame
        let view = ClientState.conversation state
        let panelState = ClientState.panelModel state

        let settings = panel.data |> Option.bind ClientPanelData.settings

        let settingsVersion = settings |> Option.map _.version |> Option.defaultValue ""
        let defaultsDraft = panelState.defaultsDraft
        let savingDefaults = ClientRequests.savingDefaults state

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
        let setFieldValue = renderSetFieldValue frame
        let button = renderButton frame
        let entry = renderEntry frame
        let listNamed = renderListNamed frame
        let control = renderControl frame
        let defaultDraftControls = renderDefaultDraftControls frame
        let settingsChoices = renderSettingsChoices frame

        if settingsScope = SettingsScope.Defaults then
            defaultDraftControls ()

        rows.Add(
            buttons
                [ button "Current Session" (fun () -> change (PanelAction.SetSettingsScope SettingsScope.Session))
                  button "New Session defaults" (fun () -> change (PanelAction.SetSettingsScope SettingsScope.Defaults))
                  button "Tools and access" (fun () -> dispatch (ClientAction.OpenPanel PanelKind.Tools))
                  button "Interface" (fun () -> dispatch (ClientAction.OpenPanel PanelKind.Preferences)) ]
        )

        rows.Add(
            text (
                if settingsScope = SettingsScope.Defaults then
                    "Saved defaults; backend restart required. Running Sessions are unchanged."
                else
                    "Current Session. Changes are refused while a model request is running."
            )
        )

        if settings |> Option.exists _.restart_required then
            rows.Add(text "Saved and effective configuration differ. Restart the backend when its work permits.")

        if selectedField.IsSome then
            rows.Add(entry selectedField.Value.key fieldKey.Value (liveDraft ()))

            if settingsScope = SettingsScope.Session || not savingDefaults then
                rows.Add(
                    button "Apply" (fun () ->
                        if settingsScope = SettingsScope.Session then
                            match selectedField.Value with
                            | SettingField.Model -> dispatch (ClientAction.SetBinding(None, Some(liveDraft ()), None))
                            | SettingField.Workdir ->
                                dispatch (ClientAction.SetBinding(Some(liveDraft ()), None, None))
                            | SettingField.ReasoningEffort when (liveDraft ()) = "" ->
                                dispatch ClientAction.ClearEffort
                            | SettingField.ReasoningEffort ->
                                dispatch (ClientAction.SetBinding(None, None, Some(liveDraft ())))
                            | _ ->
                                let values =
                                    (liveDraft ()).Split('\n', StringSplitOptions.RemoveEmptyEntries)
                                    |> Array.toList
                                    |> Some

                                let change =
                                    match selectedField.Value with
                                    | SettingField.Tools ->
                                        { BindingRequest.empty with
                                            tools = values }
                                    | _ -> invalidOp "Unknown binding field."

                                control (fun session -> ControlRequest.Bind(session, change))
                        else
                            dispatch ClientAction.ApplyDefaults)
                )

        if selectedField = Some SettingField.Model then
            rows.Add(text "Model choices (or enter a model name):")

            rows.Add(
                listNamed
                    PanelListSlot.ModelChoices
                    (settingsChoices _.model_choices
                     |> List.map (fun name -> name, name, fun () -> setFieldValue name))
            )

        if selectedField = Some SettingField.ReasoningEffort then
            rows.Add(text "Reasoning choices (or enter a value):")

            rows.Add(
                listNamed
                    PanelListSlot.ReasoningChoices
                    (("", "clear", fun () -> setFieldValue "")
                     :: (settingsChoices _.reasoning_choices
                         |> List.map (fun name -> name, name, fun () -> setFieldValue name)))
            )

        let current = ClientState.selectedSession state

        let settingFields =
            if settingsScope = SettingsScope.Defaults then
                [ SettingField.Kind
                  SettingField.Model
                  SettingField.ReasoningEffort
                  SettingField.KeyEnvironment
                  SettingField.AuthFile
                  SettingField.BaseUrl
                  SettingField.ContextWindow
                  SettingField.MaxTokens
                  SettingField.LocalEnabled
                  SettingField.LocalRoot ]
                |> List.map (fun name -> name, SettingFields.savedField name settings)
            else
                [ SettingField.Model, defaultArg view.model ""
                  SettingField.ReasoningEffort, defaultArg view.effort ""
                  SettingField.Workdir, view.workdir
                  SettingField.Tools,
                  current
                  |> Option.map (fun s -> String.concat "\n" s.binding.tools)
                  |> Option.defaultValue "" ]

        rows.Add(
            listNamed
                PanelListSlot.SettingsFields
                (settingFields
                 |> List.map (fun (name, value) ->
                     name.key,
                     name.key + " · " + value.Replace("\n", ", "),
                     fun () ->
                         change (
                             if settingsScope = SettingsScope.Defaults then
                                 PanelAction.SelectDefaultField(name, value, settingsVersion)
                             else
                                 PanelAction.SelectSessionField(name, value)
                         )))
        )

        rows.Add(button "Connection setup" (fun () -> dispatch (ClientAction.OpenPanel PanelKind.Setup)))
