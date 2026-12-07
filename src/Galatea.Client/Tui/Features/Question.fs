namespace Galatea.Tui

open System
open Galatea.Terminal
open Galatea.Protocol

open PanelWidgets

module internal Question =
    let isApproval question (state: ClientSnapshot) =
        let visible =
            match state.active with
            | ActiveSurface.Group _ -> QuestionActions.currentQuestion state |> Option.map (fun (_, _, q) -> q)
            | ActiveSurface.Session _ -> question

        visible |> Option.exists QuestionSnapshot.isApproval

    let private view (frame: PanelRenderFrame) (question: QuestionSnapshot option) selectedOption switchMembers =
        let state = frame.state
        let dispatch = renderDispatch frame
        let button = renderButton frame

        let display source slot title content =
            PanelWidgets.reader
                state
                frame.panel
                frame.palette
                frame.width
                frame.height
                (fun () -> dispatch ClientAction.Escape)
                (fun slot action -> send frame (PanelMsg.Read(slot, action)))
                source
                slot
                title
                content

        let group = state.activeGroup.IsSome

        let target =
            if group then
                QuestionActions.currentQuestion state
                |> Option.map (fun (sid, _, question) -> sid, question)
            else
                Option.map2 (fun sid question -> sid, question) (ClientState.conversation state).session question

        let pending = ClientState.pendingAnswers state

        let pendingDisplay =
            pending
            |> List.filter (fun (_, sid, id, _) ->
                match target with
                | Some(session, question) when group -> session = sid && question.id = id
                | _ -> true)

        PanelContent.build {

            for id, _, question, answer in pendingDisplay do
                let submitting = state.connected && not state.pending[id].unconfirmed

                yield
                    (display
                        id
                        (ReaderSlot.Recovered id)
                        (if submitting then
                             "Submitting answer…"
                         else
                             "Answer awaiting confirmation")
                        ("Question: " + question + "\n\n" + answer))

                if not submitting then
                    yield
                        (if state.connected then
                             button (("retry-answer:" + id)) "Retry answer" (fun () ->
                                 dispatch (ClientAction.RetryPending id))
                         else
                             button (("reconnect-answer:" + id)) "Reconnect" (fun () -> dispatch ClientAction.Reconnect))

            match target with
            | Some(session, question) ->
                let active =
                    group
                    || (ClientState.selectedSession state
                        |> Option.bind _.question
                        |> Option.exists (fun current -> current.id = question.id))

                let approval = QuestionSnapshot.isApproval question

                if group then
                    yield
                        buttons
                            [
                                if switchMembers then
                                    yield
                                        button (("detail:previous-member:" + session)) "‹" (fun () ->
                                            dispatch (ClientAction.GroupQuestion -1))

                                    yield
                                        button (("detail:next-member:" + session)) "›" (fun () ->
                                            dispatch (ClientAction.GroupQuestion 1))
                                yield
                                    button (("detail:open-member-session:" + session)) "Inspect Session" (fun () ->
                                        dispatch (ClientAction.OpenGroupSession session))
                            ]

                let choices =
                    question.options |> List.mapi (fun index option -> $"{(index + 1)}. {option}")

                let includeChoicesInBody =
                    not active
                    || (choices
                        |> List.exists (fun choice -> TextWidth.measure choice > max 1 (frame.width - 4)))

                let bodyText =
                    if includeChoicesInBody && not choices.IsEmpty then
                        String.concat "\n\n" (question.text :: choices)
                    else
                        question.text

                yield (display session ReaderSlot.Body "" bodyText)

                let submit answer =
                    dispatch (ClientAction.AnswerQuestion(session, question.id, answer))

                if
                    pending
                    |> List.exists (fun (_, sid, id, _) -> sid = session && id = question.id)
                then
                    ()
                elif not active then
                    yield mutedNote frame "This question was already resolved. Your draft was kept."

                    if ClientState.selectedSession state |> Option.bind _.question |> Option.isSome then
                        yield
                            (button "next-question" "Next question" (fun () ->
                                dispatch (ClientAction.OpenPanel PanelKind.Question)))
                else
                    if not state.connected then
                        yield PanelWidgets.attentionNote frame.palette "Reconnect to send. Your answer was kept."

                    let entry = frame.panel.ControlKey(QuestionModel.answerKey question.id)

                    let appendToAnswer typed =
                        dispatch (ClientAction.AppendQuestionAnswer(session, question.id, typed))

                    if not question.options.IsEmpty then
                        let slot =
                            if group then
                                PanelList.GroupQuestionOptions(session, question.id)
                            else
                                PanelList.QuestionOptions

                        let rows =
                            choices
                            |> List.mapi (fun index option ->
                                session + ":" + question.id + ":" + string<int> index,
                                option,
                                (fun () -> question.options |> List.tryItem index |> Option.iter submit))

                        let selected, select =
                            if group then
                                state.activeGroup
                                |> Option.bind (fun view -> view.answerOptions.TryFind(session, question.id)),
                                (fun value -> dispatch (ClientAction.SelectGroupAnswer(session, question.id, value)))
                            else
                                selectedOption, (PanelMsg.SelectQuestionOption >> send frame)

                        let listElement =
                            PanelWidgets.listWithKey
                                (frame.panel.listViewKey slot)
                                (max 1 (frame.height - 6))
                                selected
                                select
                                rows
                            |> Ui.bind (fun bindings ->
                                let down = bindings.TryFind(KeyPress.Of Key.Down)
                                let lastRow = rows.Length - 1

                                bindings.Bind(
                                    KeyPress.Of Key.Down,
                                    fun () ->
                                        if bindings.SelectedListIndex() = Some lastRow then
                                            bindings.Focus.FocusVertical 1
                                        else
                                            down |> Option.iter (fun run -> run ())
                                )

                                if approval then
                                    question.options
                                    |> List.truncate 9
                                    |> List.iteri (fun index option ->
                                        bindings.Bind(string<int>(index + 1), fun () -> submit option))
                                else
                                    bindings.Text <-
                                        Some(fun part ->
                                            if
                                                not (String.IsNullOrEmpty part)
                                                && not (part |> Seq.exists Char.IsControl)
                                            then
                                                appendToAnswer part
                                                bindings.Focus.FocusNext()
                                                true
                                            else
                                                false))

                        yield listElement

                    let submitAnswer () =
                        dispatch (ClientAction.SubmitQuestionAnswer(session, question.id))

                    let entryElement =
                        let editor =
                            ClientEditors.editor (ClientState.answerEditorKey session question.id state) "" state

                        let key = ClientState.answerEditorKey session question.id state

                        renderEditorRowWith
                            false
                            frame
                            (Some submitAnswer)
                            entry
                            false
                            "Your answer"
                            ""
                            editor
                            (fun next -> dispatch (ClientAction.SetQuestionDraft(key, next)))
                            (fun bindings ->
                                if switchMembers && editor.Length = 0 then
                                    bindings.Remove(KeyPress.Of Key.Left)
                                    bindings.Remove(KeyPress.Of Key.Right))

                    yield
                        Ui.horizontal
                            [
                                entryElement |> Ui.fillWidth
                                button (("submit-answer:" + session + ":" + question.id)) "Submit" submitAnswer
                            ]
                        |> Ui.fixedHeight 1

                    let hint =
                        if question.options.IsEmpty then
                            "Enter submit"
                        elif approval then
                            let digits =
                                match min 9 question.options.Length with
                                | 1 -> "1 choose"
                                | count -> $"1–{count} choose"

                            "↑↓ select · " + digits + " · Enter confirm"
                        else
                            "↑↓ select · Enter submit"

                    yield renderMenuHint frame (if switchMembers then "←→ member · " + hint else hint)
            | None when pendingDisplay.IsEmpty ->
                yield
                    mutedNote
                        frame
                        (if group then
                             "No group members are waiting for an answer."
                         else
                             "There is no unanswered question in this Session.")
            | _ -> ()
        }

    let presentation (frame: PanelRenderFrame) width model =
        let question, selected =
            match model with
            | QuestionModel.Private(question, selected) -> question, selected
            | QuestionModel.Group _ -> None, None

        let state = frame.state

        let waiting = QuestionActions.questions state
        let switchMembers = waiting.Length > 1

        let title =
            match QuestionActions.currentQuestion state with
            | Some(sid, handle, _) ->
                let index = waiting |> List.findIndex (fun (id, _, _) -> id = sid)
                $"@{handle} · {(index + 1)}/{waiting.Length}"
            | None ->
                match question with
                | Some question when QuestionSnapshot.isApproval question ->
                    let call = ClientState.userApprovalCall question.id state

                    "Approval required"
                    + (call
                       |> Option.map (fun c ->
                           " · "
                           + c.target.name
                           + (c.summary
                              |> Option.bind _.subject
                              |> Option.map ((+) " · ")
                              |> Option.defaultValue ""))
                       |> Option.defaultValue "")
                | _ -> "Question"

        let approval = isApproval question state

        let palette =
            { frame.palette with
                Accent =
                    if approval then
                        frame.palette.SecondaryAccent
                    else
                        frame.palette.Attention
            }

        let glyph = if approval then "✦ " else "◇ "
        let header = PanelHeader.FilterBar(rule palette width (glyph + title) "")

        let shortcuts (bindings: Bindings) =
            if switchMembers then
                for key, delta in [ Key.Left, -1; Key.Right, 1 ] do
                    let step () =
                        renderDispatch frame (ClientAction.GroupQuestion delta)

                    bindings.Bind(KeyPress.Of key, step)
                    bindings.Bind(KeyPress.Of(key, Modifiers.Alt), step)

        view frame question selected switchMembers
        |> PanelWidgets.present (PanelSurface.Dock None) header (if switchMembers then "←→ member" else "") shortcuts
