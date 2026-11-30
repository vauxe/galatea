namespace Galatea.Tui

open System
open Galatea.Terminal
open Galatea.Protocol

open PanelControls

module internal QuestionPanel =
    let view (frame: PanelRenderFrame) (question: QuestionSnapshot option) =
        let state = frame.state
        let dispatch = renderDispatch frame
        let button = renderButton frame
        let display = renderDisplay frame
        let room = state.activeChannel.IsSome

        let target =
            if room then
                ClientChannels.currentQuestion state
                |> Option.map (fun (sid, _, question) -> sid, question)
            else
                Option.map2 (fun sid question -> sid, question) (ClientState.conversation state).session question

        let pending = ClientState.pendingAnswers state
        let waiting = ClientChannels.questions state

        let pendingDisplay =
            pending
            |> List.filter (fun (_, sid, id, _) ->
                match target with
                | Some(session, question) when room -> session = sid && question.id = id
                | _ -> true)

        PanelContent.build {

            for id, _, question, answer in pendingDisplay do
                yield
                    (display
                        (ReaderSlot.Recovered id)
                        "Answer awaiting confirmation"
                        ("Question: " + question + "\n\n" + answer))

                yield
                    (if state.connected then
                         button (PanelButton.RetryAnswer id) "Retry answer" (fun () ->
                             dispatch (ClientAction.RetryPending id))
                     else
                         button (PanelButton.ReconnectAnswer id) "Reconnect" (fun () -> dispatch ClientAction.Reconnect))

            match target with
            | Some(session, question) ->
                let active =
                    room
                    || (ClientState.selectedSession state
                        |> Option.bind _.question
                        |> Option.exists (fun current -> current.id = question.id))

                let approval = QuestionSnapshot.isApproval question

                if room then
                    yield
                        buttons
                            [ if waiting.Length > 1 then
                                  yield
                                      button (PanelButton.StepWaitingMember(session, -1)) "‹" (fun () ->
                                          dispatch (ClientAction.ChannelQuestion -1))

                                  yield
                                      button (PanelButton.StepWaitingMember(session, 1)) "›" (fun () ->
                                          dispatch (ClientAction.ChannelQuestion 1))
                              yield
                                  button (PanelButton.OpenMemberSession session) "Open private chat" (fun () ->
                                      dispatch (ClientAction.OpenChannelSession session)) ]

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

                yield (display ReaderSlot.Body ("Question " + question.id) bodyText)

                let submit answer =
                    dispatch (ClientAction.AnswerQuestion(session, question.id, answer))

                if
                    pending
                    |> List.exists (fun (_, sid, id, _) -> sid = session && id = question.id)
                then
                    ()
                elif not active then
                    yield (text "This question was already resolved. Your draft was kept.")

                    if ClientState.selectedSession state |> Option.bind _.question |> Option.isSome then
                        yield
                            (button PanelButton.NextQuestion "Next question" (fun () ->
                                dispatch (ClientAction.OpenPanel PanelKind.Question)))
                else
                    if not state.connected then
                        yield (text "Reconnect to send. Your answer was kept.")

                    let field = PanelField.QuestionAnswer question.id

                    let appendToAnswer typed =
                        dispatch (ClientAction.AppendQuestionAnswer(session, question.id, typed))

                    if not question.options.IsEmpty then
                        let slot =
                            if room then
                                PanelListSlot.RoomQuestionChoices(session, question.id)
                            else
                                PanelListSlot.Main

                        let listElement =
                            renderListNamed
                                frame
                                slot
                                (choices
                                 |> List.mapi (fun index option ->
                                     session + ":" + question.id + ":" + string<int> index,
                                     option,
                                     (fun () -> question.options |> List.tryItem index |> Option.iter submit)))
                            |> Ui.bind (fun bindings ->
                                if room && waiting.Length > 1 then
                                    bindings.Bind(
                                        KeyPress.Of Key.Left,
                                        fun () -> dispatch (ClientAction.ChannelQuestion -1)
                                    )

                                    bindings.Bind(
                                        KeyPress.Of Key.Right,
                                        fun () -> dispatch (ClientAction.ChannelQuestion 1)
                                    )

                                if approval then
                                    question.options
                                    |> List.truncate 9
                                    |> List.iteri (fun index option ->
                                        bindings.Bind(string<int> (index + 1), fun () -> submit option))

                                if not approval then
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

                        let owner = ClientState.answerOwner session state

                        renderEditorRowWith frame (Some submitAnswer) field "Your answer" "" editor (fun next ->
                            dispatch (ClientAction.UpdatePanel(owner, PanelAction.SetField(field, next))))

                    yield
                        Ui.horizontal
                            [ entryElement |> Ui.fillWidth
                              button (PanelButton.SubmitAnswer(session, question.id)) "Submit" submitAnswer ]
                        |> Ui.fixedHeight 1
            | None when pendingDisplay.IsEmpty ->
                yield
                    (text (
                        if room then
                            "No room members are waiting for an answer."
                        else
                            "There is no unanswered question in this Session."
                    ))
            | _ -> ()

            let visible = Option.map snd target

            let hint =
                match visible with
                | Some q when QuestionSnapshot.isApproval q && not q.options.IsEmpty ->
                    let digits =
                        match min 9 q.options.Length with
                        | 1 -> "1 choose"
                        | count -> sprintf "1–%d choose" count

                    "↑↓ select · " + digits + " · Enter confirm · Esc dismiss"
                | _ -> "↑↓ select · Enter submit · Esc dismiss"

            yield renderMenuHint frame hint
        }
