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

module internal ModelPanel =
    let view (frame: PanelRenderFrame) =
        let current = frame.actions.current

        let fieldText =
            (fun field fallback ->
                ClientEditors.panelText frame.actions.target field fallback (frame.actions.current ()))

        let state = frame.state
        let panel = frame.panel
        let rows = frame.rows
        let dispatch = renderDispatch frame
        let view = ClientState.conversation state
        let settings = panel.data |> Option.bind ClientPanelData.settings

        let setDraft = renderSetDraft frame
        let button = renderButton frame
        let listNamed = renderListNamed frame
        let settingsChoices = renderSettingsChoices frame

        let currentModel =
            view.model
            |> Option.defaultValue (settings |> Option.map _.effective.model |> Option.defaultValue "")

        let currentEffort = view.effort |> Option.defaultValue ""
        let saved = settings |> Option.map _.saved

        let candidate field fallback = fieldText field fallback

        let chosenModel = candidate PanelField.Model currentModel
        let chosenEffort = candidate PanelField.ReasoningEffort currentEffort

        let apply () =
            let latest = current ()
            let current = ClientState.conversation latest
            let modelName = candidate PanelField.Model (current.model |> Option.defaultValue "")

            let effort =
                candidate PanelField.ReasoningEffort (current.effort |> Option.defaultValue "")

            let modelChanged = current.model <> Some modelName
            let effortChanged = current.effort <> (if effort = "" then None else Some effort)

            if String.IsNullOrWhiteSpace modelName then
                dispatch (ClientAction.ValidationFailed(ClientOperation.Binding, "Choose a model before applying it."))
            elif not modelChanged && not effortChanged then
                dispatch (
                    ClientAction.ValidationFailed(
                        ClientOperation.Binding,
                        "This model and reasoning effort are already in use."
                    )
                )
            elif current.session.IsNone then
                dispatch (
                    ClientAction.SetBinding(
                        None,
                        (if modelChanged then Some modelName else None),
                        (if effortChanged && effort <> "" then Some effort else None)
                    )
                )

                if effortChanged && effort = "" then
                    dispatch ClientAction.ClearEffort
            else
                let change =
                    { BindingRequest.empty with
                        model = if modelChanged then Some modelName else None
                        reasoning_effort =
                            if effortChanged then
                                Some(if effort = "" then None else Some effort)
                            else
                                None }

                dispatch (ClientState.control (fun session -> ControlRequest.Bind(session, change)) latest)

        rows.Add(renderInspectorTabs frame)
        rows.Add(renderSectionHeader frame "Active Binding")

        rows.Add(
            renderKvGrid
                frame
                [ "Scope",
                  (if view.session.IsSome then
                       "Current Session · "
                       + (ClientState.selectedSession state
                          |> Option.map SessionDisplay.snapshot
                          |> Option.defaultValue "New session")
                   else
                       "New conversation")
                  "Current model", (if currentModel = "" then "unspecified" else currentModel)
                  "Current reasoning", (if currentEffort = "" then "default" else currentEffort)
                  "Saved default", SettingFields.field SettingField.Model saved
                  "Candidate", (if chosenModel = "" then "none" else chosenModel) ]
        )

        rows.Add(renderSectionHeader frame "Model")
        rows.Add(renderEntryAccept frame "Model" PanelField.Model chosenModel apply)

        let modelFilter = (fieldText PanelField.ModelFilter "").Trim()

        let filteredModels =
            settingsChoices _.model_choices
            |> List.filter (fun name ->
                modelFilter = ""
                || name.Contains(modelFilter, StringComparison.OrdinalIgnoreCase))

        let savedDefaultModel = SettingFields.field SettingField.Model saved

        rows.Add(
            listNamed
                PanelListSlot.ModelChoices
                (filteredModels
                 |> List.map (fun name ->
                     let tag =
                         if name = currentModel then "current"
                         elif name = savedDefaultModel then "default"
                         else "select"

                     name, formatMenuRow frame.width name tag, fun () -> setDraft PanelField.Model name))
        )

        if (settingsChoices _.model_choices).Length > 4 then
            rows.Add(renderFilterRow frame PanelField.ModelFilter)

        rows.Add(renderSectionHeader frame "Reasoning")
        rows.Add(renderEntryAccept frame "Reasoning effort" PanelField.ReasoningEffort chosenEffort apply)

        rows.Add(
            listNamed
                PanelListSlot.ReasoningChoices
                (("",
                  formatMenuRow frame.width "Default reasoning" (if currentEffort = "" then "current" else "select"),
                  fun () -> setDraft PanelField.ReasoningEffort "")
                 :: (settingsChoices _.reasoning_choices
                     |> List.map (fun name ->
                         name,
                         formatMenuRow frame.width name (if name = currentEffort then "current" else "select"),
                         fun () -> setDraft PanelField.ReasoningEffort name)))
        )

        rows.Add(
            buttons
                [ button
                      (if view.session.IsSome then
                           "Use in this Session"
                       else
                           "Use for this conversation")
                      apply ]
        )
