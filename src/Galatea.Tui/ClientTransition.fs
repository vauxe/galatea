namespace Galatea.Tui

/// The complete client transition, shared by hosts and interaction scenarios.
/// Size is supplied by the host; this function owns no terminal or I/O resources.
module ClientTransition =
    let update columns lines event (state: ClientSnapshot) =
        if not (ClientRequests.accepts event state) then
            state, []
        else
            let event, workspaceText = ClientWorkspaceReads.prepare event state

            let gitTarget snapshot =
                let view = ClientState.conversation snapshot
                snapshot.selected, view.session, view.workdir

            let changed, effects = ClientState.updatePrepared event workspaceText state
            let navigated = ClientNavigation.afterPrepared state event workspaceText changed

            let next, effects =
                if gitTarget state = gitTarget navigated then
                    navigated, effects
                else
                    let refreshed, gitEffects =
                        ClientState.update (ClientEvent.Act ClientAction.RefreshGitBranch) navigated

                    refreshed, effects @ gitEffects

            ClientPresentation.reconcileChanged state (max 1 columns) (max 1 lines) next, effects
