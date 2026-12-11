namespace Galatea.Tui

open Galatea.Core
open Galatea.Protocol

module internal HubActions =
    open ClientState

    let private setConfirmation value =
        PanelRouter.update (ClientPanel.updateSessions (fun browser -> { browser with confirmation = value }))

    let session id (state: ClientSnapshot) = (state.sessions.entry id).summary

    let canClose id state =
        session id state |> Option.exists (fun s -> s.state <> SessionRunState.Closed)

    let applyTarget id state =
        session id state
        |> Option.bind (fun s ->
            match s.workspace, s.parent with
            | WorkspaceSnapshot.Worktree(_, wt, _, _, SnapshotWorktreeState.Sealed, _, WorkspaceAccess.ReadWrite),
              Some parent ->
                session parent state
                |> Option.bind (fun p ->
                    match p.workspace with
                    | WorkspaceSnapshot.Dir(dir, WorkspaceAccess.ReadWrite) -> Some(wt, dir)
                    | _ -> None)
            | _ -> None)

    let reclaimable id state =
        session id state
        |> Option.bind (fun snapshot ->
            match snapshot.workspace with
            | WorkspaceSnapshot.Worktree(_,
                                         wt,
                                         _,
                                         _,
                                         (SnapshotWorktreeState.Sealed | SnapshotWorktreeState.ReclaimPending),
                                         _,
                                         WorkspaceAccess.ReadWrite) -> Some wt
            | _ -> None)

    let private workspace action browser (panel: ClientPanel) (state: ClientSnapshot) =
        match action with
        | DetailAction.CancelHubConfirmation when (PanelRouter.activeRequest state panel).IsNone ->
            setConfirmation None state
            |> PanelRouter.requestFocus (fun _ -> HubModel.listKey),
            []
        | _ when (PanelRouter.activeRequest state panel).IsSome -> state, []
        | DetailAction.ConfirmSessionClose id
        | DetailAction.ConfirmWorktreeApply id
        | DetailAction.ConfirmSessionDelete id
        | DetailAction.ConfirmWorktreeReclaim id ->
            let confirmation =
                match action with
                | DetailAction.ConfirmSessionClose _ ->
                    if canClose id state then
                        Some(HubConfirmation.CloseSession id)
                    else
                        None
                | DetailAction.ConfirmWorktreeApply _ ->
                    applyTarget id state
                    |> Option.map (fun (wt, dir) -> HubConfirmation.ApplyWorktree(id, wt, dir))
                | DetailAction.ConfirmWorktreeReclaim _ ->
                    reclaimable id state
                    |> Option.map (fun wt -> HubConfirmation.ReclaimWorktree(id, wt))
                | _ ->
                    session id state
                    |> Option.map (fun s -> HubConfirmation.DeleteSession(id, s.state <> SessionRunState.Closed))

            match confirmation with
            | Some _ ->
                setConfirmation confirmation state
                |> PanelRouter.requestFocus (fun _ -> HubModel.cancelKey),
                []
            | None -> state, []
        | DetailAction.AcceptHubConfirmation ->
            match browser.confirmation with
            | Some(HubConfirmation.CloseSession session) when canClose session state ->
                submitPanelRequest (fun id -> Request.Control(id, ControlRequest.Close session)) state
            | Some(HubConfirmation.ApplyWorktree(session, wt, dir)) when applyTarget session state = Some(wt, dir) ->
                match WorktreeId.tryCreate wt, AbsolutePath.tryCreate dir with
                | Ok worktree, Ok target when Galatea.App.Common.Utf8.byteCount target.value <= 4096 ->
                    submitPanelRequest
                        (fun id -> Request.Worktree(id, WorktreeRequest.Apply(worktree, target, false)))
                        state
                | _ -> state, []
            | Some(HubConfirmation.ReclaimWorktree(session, wt)) when reclaimable session state = Some wt ->
                match WorktreeId.tryCreate wt with
                | Ok worktree ->
                    submitPanelRequest (fun id -> Request.Worktree(id, WorktreeRequest.Reclaim worktree)) state
                | Error _ -> state, []
            | Some(HubConfirmation.DeleteSession(target, force)) when
                session target state
                |> Option.exists (fun s -> (s.state <> SessionRunState.Closed) = force)
                ->
                submitPanelRequest (fun id -> Request.DeleteSession(id, target, force)) state
            | Some(HubConfirmation.ForceSubtree target) when (session target state).IsSome ->
                submitPanelRequest (fun id -> Request.DeleteSession(id, target, true)) state
            | Some _ ->
                PanelRouter.attention "Session details changed. Review the action again." (setConfirmation None state)
            | None -> state, []
        | _ -> state, []

    let act action (state: ClientSnapshot) =
        match state.panel with
        | Some({ state = PanelPage.Hub browser } as panel) -> workspace action browser panel state
        | _ -> state, []

    let completed message (panel: ClientPanel) =
        match panel.state with
        | PanelPage.Hub hub ->
            { panel with
                state = PanelPage.Hub { hub with confirmation = None }
                notice = Some(PanelNotice.Info message)
            },
            PanelRouter.focusOutcome HubModel.listKey panel
        | _ -> panel, PanelOutcome.Stay

    let refuse (problem: ProtocolProblem) (pending: PendingRequest) (panel: ClientPanel) =
        match pending.request, panel.state with
        | Request.DeleteSession(_, session, false), PanelPage.Hub _ when problem.code = ProblemCode.ActiveSubtree ->
            ClientPanel.updateSessions
                (fun browser ->
                    { browser with
                        confirmation = Some(HubConfirmation.ForceSubtree session)
                    })
                panel,
            PanelRouter.focusOutcome HubModel.cancelKey panel
        | Request.Control(_, ControlRequest.Close _), PanelPage.Hub _
        | Request.Worktree(_, (WorktreeRequest.Apply _ | WorktreeRequest.Reclaim _)), PanelPage.Hub _ ->
            ClientPanel.updateSessions (fun browser -> { browser with confirmation = None }) panel,
            PanelRouter.focusOutcome HubModel.listKey panel
        | _ -> panel, PanelOutcome.Stay

    let private querySessions query (state: ClientSnapshot) =
        let id, next = ClientRequests.requestId state
        sendPanelRequest RequestContext.Default (Request.Sessions(id, query)) next

    let search cursor (state: ClientSnapshot) =
        match state.panel with
        | Some({ state = PanelPage.Hub browser } as panel) when
            browser.confirmation.IsNone
            && (cursor
                |> Option.forall (fun value ->
                    HubModel.cursor (PanelRouter.activeRequest state panel).IsSome browser = Some value))
            ->
            let query =
                { HubModel.query browser with
                    cursor = cursor
                }

            let next, sessions = querySessions query state

            if cursor.IsNone && not browser.attentionOnly then
                let next, groups = ClientGroups.refilter query.query next
                next, sessions @ groups
            else
                next, sessions
        | _ -> state, []

    let sessionSearchMatches query (current: SessionListEntry) (model: HubModel) =

        (not model.attentionOnly || current.priority = 0L)
        && (model.page |> Option.exists (fun (accepted, _) -> accepted = query)
            || SessionSummary.matchesQuery query current.snapshot)

    let canOpenSession id index (model: HubModel) =
        let visibleEntries =
            HubModel.rows index model
            |> List.filter (fun entry -> sessionSearchMatches (model.filter.Text.Trim()) entry model)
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

        model.confirmation.IsNone && visible (Set.singleton id) id
