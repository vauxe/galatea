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

        [ for id, _, question, answer in pendingDisplay do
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
              let session, question, active, approvalCall, channelHandle =
                  match target with
                  | ChannelQuestion(session, handle, question) -> session, question, true, None, Some handle
                  | SessionQuestion(session, question) ->
                      let active =
                          ClientState.selectedSession state
                          |> Option.bind _.question
                          |> Option.exists (fun current -> current.id = question.id)

                      let call =
                          if QuestionSnapshot.isApproval question then
                              ClientState.userApprovalCall question.id state
                          else
                              None

                      session, question, active, call, None

              let approval = QuestionSnapshot.isApproval question

              for name in Option.toList channelHandle do
                  if waiting.Length > 1 then
                      let index = waiting |> List.findIndex (fun (sid, _, _) -> sid = session)

                      yield
                          buttons
                              [ button (PanelButton.StepWaitingMember -1) "‹" (fun () ->
                                    dispatch (ClientAction.ChannelQuestion -1))
                                text (sprintf "%d/%d" (index + 1) waiting.Length)
                                button (PanelButton.StepWaitingMember 1) "›" (fun () ->
                                    dispatch (ClientAction.ChannelQuestion 1)) ]

                  let label =
                      "@" + name + (if approval then " · Approval required" else " · Question")

                  yield renderSectionHeader frame label

                  yield
                      buttons
                          [ button PanelButton.OpenMemberSession ("Open @" + name + " Session") (fun () ->
                                dispatch (ClientAction.OpenChannelSession session))
                            button PanelButton.CancelMemberTurn "Cancel turn" (fun () ->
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

              match approvalCall with
              | Some call ->
                  let detail =
                      call.summary
                      |> Option.bind _.subject
                      |> Option.map (fun d -> " · " + safeDisplay d)
                      |> Option.defaultValue ""

                  yield
                      (Ui.spans
                          Ellipsis
                          [ [ Ui.span
                                  ("✦ Approval required · " + safeDisplay call.target.name)
                                  (TerminalTheme.foreground frame.palette.SecondaryAccent
                                   |> Style.withAttributes TextAttributes.Bold)
                              if detail <> "" then
                                  Ui.span detail (TerminalTheme.foreground frame.palette.Foreground) ] ]
                       |> Ui.fixedHeight 1)
              | None -> ()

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
                  let hintText =
                      if approval then
                          "↑↓ select · Enter confirm"
                      elif question.options.IsEmpty then
                          "Enter submit · Esc close"
                      else
                          "↑↓ + Enter choose · or type custom answer below"

                  yield (Ui.spans Wrap [ [ Ui.span hintText (TerminalTheme.foreground frame.palette.Muted) ] ])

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
                                   question.id + ":" + string<int> index,
                                   option,
                                   (fun () -> question.options |> List.tryItem index |> Option.iter submit)))
                          |> Ui.bind (fun bindings ->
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

                      renderEntryAccept answerFrame "Your answer" field (renderDraftFor answerFrame field) submitAnswer

                  yield entryElement
          | None when pendingDisplay.IsEmpty ->
              yield
                  (text (
                      if state.activeChannel.IsSome then
                          "No channel members are waiting for an answer."
                      else
                          "There is no unanswered question in this Session."
                  ))
          | _ -> () ]
