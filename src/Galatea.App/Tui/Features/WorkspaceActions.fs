namespace Galatea.Tui

open Galatea.Protocol

module internal WorkspaceActions =
    open ClientState

    let private notice text state =
        PanelRouter.update (fun panel -> { panel with notice = Some text }) state, []

    let private send make state =
        if state.connected then
            let id, next = ClientRequests.requestId state
            sendRequest RequestContext.Default (make id) next
        else
            notice "Reconnect to send." state

    let private setDeletion value =
        PanelRouter.update (ClientPanel.updateSessions (fun browser -> { browser with deletion = value }))

    let private workspace action browser (panel: ClientPanel) (state: ClientSnapshot) =
        match action with
        | DetailAction.CancelSessionDelete when panel.request.IsNone ->
            PanelRouter.applyFocus
                (PanelOutcome.Focus
                    { scope = panel.keyScope
                      local = WorkspaceModel.listKey })
                (setDeletion None state),
            []
        | _ when panel.request.IsSome -> state, []
        | DetailAction.ConfirmSessionDelete id ->
            let snapshot =
                state.sessions.TryFind id
                |> Option.orElseWith (fun () -> panel.sessionRows.TryFind id |> Option.map _.snapshot)

            match snapshot with
            | Some snapshot ->
                let confirmation =
                    SessionDeletion.Confirm(id, snapshot.state <> SessionRunState.Closed)

                PanelRouter.applyFocus
                    (PanelOutcome.Focus
                        { scope = panel.keyScope
                          local = WorkspaceModel.cancelKey })
                    (setDeletion (Some confirmation) state),
                []
            | None -> state, []
        | DetailAction.DeleteSession ->
            match browser.deletion with
            | Some(SessionDeletion.Confirm(session, force)) ->
                send (fun id -> Request.DeleteSession(id, session, force)) state
            | Some(SessionDeletion.ForceSubtree session) ->
                send (fun id -> Request.DeleteSession(id, session, true)) state
            | None -> state, []
        | _ -> state, []

    let act action (state: ClientSnapshot) =
        match state.panel with
        | Some({ state = PanelPage.Workspace browser } as panel) -> workspace action browser panel state
        | _ -> state, []

    let refuse (problem: ProtocolProblem) (pending: PendingRequest) (panel: ClientPanel) =
        match pending.request, panel.state with
        | Request.DeleteSession(_, session, false), PanelPage.Workspace _ when problem.code = ProblemCode.ActiveSubtree ->
            ClientPanel.updateSessions
                (fun browser ->
                    { browser with
                        deletion = Some(SessionDeletion.ForceSubtree session) })
                panel,
            PanelOutcome.Focus
                { scope = panel.keyScope
                  local = WorkspaceModel.cancelKey }
        | _ -> panel, PanelOutcome.Stay

    let private querySessions query (state: ClientSnapshot) =
        let id, next = ClientRequests.requestId state
        sendRequest RequestContext.Default (Request.Sessions(id, query)) next

    let search cursor (state: ClientSnapshot) =
        match state.panel with
        | Some({ state = PanelPage.Workspace browser } as panel) when
            browser.deletion.IsNone
            && (cursor
                |> Option.forall (fun value -> WorkspaceModel.cursor panel.request.IsSome browser = Some value))
            ->
            querySessions
                { WorkspaceModel.query browser with
                    cursor = cursor }
                state
        | _ -> state, []

    let sessionSearchMatches query (entry: SessionListEntry) (state: ClientSnapshot) =
        let snapshot =
            state.sessions.TryFind entry.snapshot.session
            |> Option.defaultValue entry.snapshot

        SessionSnapshot.matchesQuery query snapshot

    let canOpenSession id (state: ClientSnapshot) (model: WorkspaceModel) =
        let visibleEntries =
            model.page
            |> Option.map (snd >> _.entries)
            |> Option.defaultValue []
            |> List.filter (fun entry -> sessionSearchMatches (model.filter.Text.Trim()) entry state)
            |> List.map (fun entry -> entry.snapshot.session, entry.snapshot.parent)
            |> Map.ofList

        let rec visible seen id =
            match visibleEntries.TryFind id with
            | Some(Some parent) when visibleEntries.ContainsKey parent ->
                not (Set.contains parent seen)
                && model.expandedSessions.Contains parent
                && visible (Set.add parent seen) parent
            | Some _ -> true
            | None -> false

        model.deletion.IsNone && visible (Set.singleton id) id
