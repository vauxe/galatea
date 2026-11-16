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

            let approvalCall = ClientState.userApprovalCall question.id state

            let choices =
                question.options
                |> List.mapi (fun index option -> sprintf "%d. %s" (index + 1) option)

            let includeChoicesInBody =
                not active
                || (choices
                    |> List.exists (fun choice -> TextWidth.measure choice > max 1 (frame.width - 4)))

            let bodyText =
                if includeChoicesInBody && not choices.IsEmpty then
                    String.concat "\n\n" (question.text :: choices)
                else
                    question.text

            match approvalCall with
            | Some call ->
                let detail =
                    call.summary
                    |> Option.bind (fun s -> s.subject |> Option.orElse s.detail)
                    |> Option.map (fun d -> " · " + safeDisplay d)
                    |> Option.defaultValue ""

                rows.Add(
                    Ui.spans
                        Ellipsis
                        [ [ Ui.span
                                ("✦ Approval required · " + safeDisplay call.target.name)
                                (TerminalTheme.foreground frame.palette.SecondaryAccent
                                 |> Style.withAttributes TextAttributes.Bold)
                            if detail <> "" then
                                Ui.span detail (TerminalTheme.foreground frame.palette.Foreground) ] ]
                    |> Ui.fixedHeight 1
                )
            | None -> ()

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
                let hintText =
                    if approvalCall.IsSome then
                        "↑↓ select · Enter confirm"
                    elif question.options.IsEmpty then
                        "Enter submit · Esc close"
                    else
                        "↑↓ + Enter choose · or type custom answer below"

                rows.Add(Ui.spans Wrap [ [ Ui.span hintText (TerminalTheme.foreground frame.palette.Muted) ] ])

                if not state.connected then
                    rows.Add(text "Disconnected. Reconnect before submitting; your answer stays here.")

                let field = PanelField.QuestionAnswer question.id
                let setDraft = renderSetDraft frame

                let appendToAnswer (typed: string) =
                    let existing = fieldText field ""
                    setDraft field (existing + typed)

                if not question.options.IsEmpty then
                    let listElement =
                        listNamed
                            PanelListSlot.Main
                            (choices
                             |> List.mapi (fun index option ->
                                 question.id + ":" + string<int> index,
                                 option,
                                 (fun () -> submit question.options[index])))
                        |> Ui.bind (fun bindings ->
                            if approvalCall.IsNone then
                                bindings.Text <-
                                    Some(fun part ->
                                        if
                                            not (String.IsNullOrEmpty part) && not (part |> Seq.exists Char.IsControl)
                                        then
                                            appendToAnswer part
                                            bindings.Focus.FocusNext()
                                            true
                                        else
                                            false))

                    rows.Add listElement

                let submitAnswer () = submit (fieldText field "")

                let entryElement =
                    renderEntryAccept frame "Your answer" field (draftFor field) submitAnswer

                rows.Add entryElement
        | _ when pending.IsEmpty -> rows.Add(text "There is no unanswered question in this Session.")
        | _ -> ()
