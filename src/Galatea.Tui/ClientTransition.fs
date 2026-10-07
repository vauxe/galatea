namespace Galatea.Tui

/// The complete client transition, shared by hosts and interaction scenarios.
/// Size is supplied by the host; this function owns no terminal or I/O resources.
module ClientTransition =
    let update columns lines event (state: ClientState) =
        if not (ClientState.accepts event state) then
            state, []
        else
            let gitTarget snapshot =
                let view = ClientState.conversation snapshot
                snapshot.selected, view.session, view.workdir

            let changed, effects = ClientState.update event state
            let navigated = ClientNavigation.afterUpdate state event changed

            let next, effects =
                if gitTarget state = gitTarget navigated then
                    navigated, effects
                else
                    let refreshed, gitEffects =
                        ClientState.update (ClientEvent.Act ClientAction.RefreshGitBranch) navigated

                    refreshed, effects @ gitEffects

            ClientPresentation.reconcileChanged state (max 1 columns) (max 1 lines) next, effects
