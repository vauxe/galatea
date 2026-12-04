namespace Galatea.Tui

open Galatea.Protocol

module internal QuestionActions =
    open ClientState

    let questions = groupQuestions

    let currentQuestion (state: ClientSnapshot) =
        let waiting = questions state

        waiting
        |> List.tryFind (fun (sid, _, question) -> state.groupQuestion = Some(sid, question.id))
        |> Option.orElseWith (fun () -> List.tryHead waiting)

    let private questionKey (sid, _, (question: QuestionSnapshot)) = sid, question.id

    let private selectQuestion key (state: ClientSnapshot) =
        let next =
            PanelRouter.update
                (fun panel ->
                    match panel.state with
                    | PanelPage.Question _ ->
                        { panel with
                            state = PanelPage.Question(QuestionModel.Group(Some key))
                        }
                    | _ -> panel)
                state

        { next with
            interaction =
                { next.interaction with
                    focusIntent = FocusIntent.PanelOpened PanelKind.Question
                }
        }

    let openQuestion sid (state: ClientSnapshot) =
        match questions state |> List.tryFind (fun (session, _, _) -> session = sid) with
        | Some target ->
            let key = questionKey target

            match state.panel with
            | Some { state = PanelPage.Question _ } -> selectQuestion key state, []
            | _ -> PanelRouter.openPanel (PanelPage.Question(QuestionModel.Group(Some key))) state, []
        | None -> state, []

    let stepQuestion delta (state: ClientSnapshot) =
        let waiting = questions state

        match state.panel, currentQuestion state with
        | Some { state = PanelPage.Question _ }, Some current ->
            let index =
                waiting |> List.findIndex (fun row -> questionKey row = questionKey current)

            let target = waiting[(index + delta + waiting.Length) % waiting.Length]
            selectQuestion (questionKey target) state, []
        | _ -> state, []

    let selectAnswer sid question value (state: ClientSnapshot) =
        if
            currentQuestion state
            |> Option.exists (fun row -> questionKey row = (sid, question))
        then
            { state with
                groupAnswerOptions = state.groupAnswerOptions.Add((state.active.target, sid, question), value)
            },
            []
        else
            state, []

    let reconcileQuestion (state: ClientSnapshot) =
        match state.activeGroup, state.panel, currentQuestion state with
        | Some _, Some { state = PanelPage.Question _ }, Some target ->
            let key = questionKey target

            if state.groupQuestion = Some key then
                state
            else
                selectQuestion key state
        | Some _, Some { state = PanelPage.Question _ }, None when not (hasQuestions state) -> PanelRouter.pop state
        | _ -> state
