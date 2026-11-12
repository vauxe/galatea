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
        let entry = renderEntry frame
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

        rows.Add(
            text (
                if view.session.IsSome then
                    "Current Session · "
                    + (ClientState.selectedSession state
                       |> Option.map SessionDisplay.snapshot
                       |> Option.defaultValue "New session")
                else
                    "New conversation · local choice until the first message"
            )
        )

        rows.Add(text ("Current model: " + (if currentModel = "" then "unspecified" else currentModel)))

        rows.Add(
            text (
                "Current reasoning: "
                + (if currentEffort = "" then "default" else currentEffort)
            )
        )

        rows.Add(text ("Saved default: " + SettingFields.field SettingField.Model saved))
        rows.Add(text ("Candidate: " + (if chosenModel = "" then "none" else chosenModel)))
        rows.Add(entry "Model" PanelField.Model chosenModel)

        rows.Add(
            listNamed
                PanelListSlot.ModelChoices
                (settingsChoices _.model_choices
                 |> List.map (fun name -> name, name, fun () -> setDraft PanelField.Model name))
        )

        rows.Add(entry "Reasoning effort" PanelField.ReasoningEffort chosenEffort)

        rows.Add(
            listNamed
                PanelListSlot.ReasoningChoices
                (("", "Default reasoning", fun () -> setDraft PanelField.ReasoningEffort "")
                 :: (settingsChoices _.reasoning_choices
                     |> List.map (fun name -> name, name, fun () -> setDraft PanelField.ReasoningEffort name)))
        )

        rows.Add(text "The backend checks model and reasoning choices when applied.")
        frame.enterAction <- apply

        rows.Add(
            buttons
                [ button
                      (if view.session.IsSome then
                           "Use in this Session"
                       else
                           "Use for this conversation")
                      apply
                  button "More settings" (fun () -> dispatch ClientAction.OpenSettings) ]
        )
