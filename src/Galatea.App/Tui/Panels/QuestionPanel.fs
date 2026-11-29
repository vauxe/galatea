namespace Galatea.Tui

open System
open Galatea.Terminal
open Galatea.Protocol

open PanelControls

module internal QuestionPanel =
    type private Target =
        | SessionQuestion of session: string * QuestionSnapshot
        | ChannelQuestion of session: string * handle: string * QuestionSnapshot


    let view (frame: PanelRenderFrame) (question: QuestionSnapshot option) =
        let state = frame.state
        let dispatch = renderDispatch frame
        let channelQuestion = ClientChannels.currentQuestion state

        let target =
            match state.active with
            | ActiveSurface.Channel _ ->
                channelQuestion
                |> Option.map (fun (sid, handle, value) -> ChannelQuestion(sid, handle, value))
            | ActiveSurface.Session _ ->
                (ClientState.conversation state).session
                |> Option.bind (fun sid -> question |> Option.map (fun value -> SessionQuestion(sid, value)))

        let button = renderButton frame
        let listNamed = renderListNamed frame
        let display = renderDisplay frame

        let pending = ClientState.pendingAnswers state
        let waiting = ClientChannels.questions state

        let pendingDisplay =
            match state.active with
            | ActiveSurface.Channel _ -> []
            | ActiveSurface.Session _ -> pending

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
            | Some target ->
                let session, question, active, channelHandle =
                    match target with
                    | ChannelQuestion(session, handle, question) -> session, question, true, Some handle
                    | SessionQuestion(session, question) ->
                        let active =
                            ClientState.selectedSession state
                            |> Option.bind _.question
                            |> Option.exists (fun current -> current.id = question.id)

                        session, question, active, None

                let approval = QuestionSnapshot.isApproval question

                for name in Option.toList channelHandle do
                    if waiting.Length > 1 then
                        let index = waiting |> List.findIndex (fun (sid, _, _) -> sid = session)

                        yield
                            buttons
                                [ button (PanelButton.StepWaitingMember(session, -1)) "‹" (fun () ->
                                      dispatch (ClientAction.ChannelQuestion -1))
                                  text (sprintf "%d/%d" (index + 1) waiting.Length)
                                  button (PanelButton.StepWaitingMember(session, 1)) "›" (fun () ->
                                      dispatch (ClientAction.ChannelQuestion 1)) ]

                    let label = "@" + name

                    yield renderSectionHeader frame label

                    yield
                        buttons
                            [ button (PanelButton.OpenMemberSession session) ("Open @" + name + " Session") (fun () ->
                                  dispatch (ClientAction.OpenChannelSession session))
                              button (PanelButton.CancelMemberTurn session) "Cancel turn" (fun () ->
                                  dispatch (ClientAction.CancelChannelMember session)) ]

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
                        dispatch (ClientAction.AppendQuestionAnswer(question.id, typed))

                    if not question.options.IsEmpty then
                        let listElement =
                            listNamed
                                PanelListSlot.Main
                                (choices
                                 |> List.mapi (fun index option ->
                                     session + ":" + question.id + ":" + string<int> index,
                                     option,
                                     (fun () -> question.options |> List.tryItem index |> Option.iter submit)))
                            |> Ui.bind (fun bindings ->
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
                        let answerFrame =
                            { frame with
                                panel =
                                    { frame.panel with
                                        owner = ClientState.answerOwner session state } }

                        renderEntryAccept
                            answerFrame
                            "Your answer"
                            field
                            (renderDraftFor answerFrame field)
                            submitAnswer

                    yield
                        Ui.horizontal
                            [ entryElement |> Ui.fillWidth
                              button (PanelButton.SubmitAnswer(session, question.id)) "Submit" submitAnswer ]
                        |> Ui.fixedHeight 1
            | None when pendingDisplay.IsEmpty ->
                yield
                    (text (
                        if state.activeChannel.IsSome then
                            "No channel members are waiting for an answer."
                        else
                            "There is no unanswered question in this Session."
                    ))
            | _ -> ()

            let visible =
                match target with
                | Some(SessionQuestion(_, q) | ChannelQuestion(_, _, q)) -> Some q
                | None -> None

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
