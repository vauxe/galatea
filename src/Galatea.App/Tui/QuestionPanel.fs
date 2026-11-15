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

module internal QuestionPanel =
    let view (frame: PanelRenderFrame) =
        let current = frame.actions.current

        let fieldText =
            (fun field fallback ->
                ClientEditors.panelText frame.actions.target field fallback (frame.actions.current ()))

        let state = frame.state
        let panel = frame.panel
        let rows = frame.rows
        let dispatch = renderDispatch frame
        let actions = renderActions frame
        let view = ClientState.conversation state
        let draftFor = renderDraftFor frame
        let button = renderButton frame
        let listNamed = renderListNamed frame
        let display = renderDisplay frame

        let pending = ClientState.pendingAnswers state

        for id, question, answer in pending do
            rows.Add(
                display
                    (ReaderSlot.Recovered id)
                    "Answer awaiting confirmation"
                    ("Question: " + question + "\n\n" + answer)
            )

            rows.Add(
                if state.connected then
                    button "Retry answer" (fun () -> dispatch (ClientAction.RetryPending id))
                    |> Ui.key ("answer.retry:" + id)
                else
                    button "Reconnect" actions.reconnect |> Ui.key ("answer.reconnect:" + id)
            )

        match panel.data, view.session with
        | Some(ClientPanelData.Question question), Some session ->
            let active =
                ClientState.selectedSession state
                |> Option.bind _.question
                |> Option.exists (fun current -> current.id = question.id)

            let choices =
                question.options
                |> List.mapi (fun index option -> sprintf "%d. %s" (index + 1) option)

            let bodyText = String.concat "\n\n" (question.text :: choices)

            rows.Add(display ReaderSlot.Body ("Question " + question.id) bodyText)

            let submit answer =
                if (current ()).selected = panel.owner then
                    dispatch (ClientAction.AnswerQuestion(session, question.id, answer))

            if pending |> List.exists (fun (_, id, _) -> id = question.id) then
                ()
            elif not active then
                rows.Add(text "This question is no longer awaiting an answer. Your draft has been kept.")

                if ClientState.selectedSession state |> Option.bind _.question |> Option.isSome then
                    rows.Add(button "Next question" (fun () -> dispatch (ClientAction.OpenPanel PanelKind.Question)))
            else
                let keys action =
                    ClientKeys.keysFor action |> String.concat "/"

                let hintText =
                    if frame.height |> Option.exists (fun h -> h <= 12) then
                        "Up/Down choose · "
                        + keys KeyActionId.PanelAccept
                        + " submit · "
                        + keys KeyActionId.PanelNextControl
                        + " next · "
                        + keys KeyActionId.PanelDismiss
                        + " back"
                    else
                        "Up/Down selects; "
                        + keys KeyActionId.PanelAccept
                        + " submits. "
                        + keys KeyActionId.PanelNextControl
                        + " moves between controls; PageUp/Down reads full text. "
                        + keys KeyActionId.PanelDismiss
                        + " returns without answering."

                rows.Add(Ui.wrapped hintText)

                if not state.connected then
                    rows.Add(text "Disconnected. Reconnect before submitting; your answer stays here.")

                if not question.options.IsEmpty then
                    rows.Add(
                        listNamed
                            PanelListSlot.Main
                            (choices
                             |> List.mapi (fun index option ->
                                 question.id + ":" + string (index: int),
                                 option,
                                 (fun () -> submit question.options[index])))
                    )

                let field = PanelField.QuestionAnswer question.id
                let submitAnswer () = submit (fieldText field "")
                rows.Add(renderEntryAccept frame "Your answer" field (draftFor field) submitAnswer)
                rows.Add(button "Submit answer" submitAnswer)
        | _ when pending.IsEmpty -> rows.Add(text "There is no unanswered question in this Session.")
        | _ -> ()
