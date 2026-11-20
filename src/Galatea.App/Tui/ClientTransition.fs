namespace Galatea.Tui

/// The complete client transition, shared by hosts and interaction scenarios.
/// Size is supplied by the host; this function owns no terminal or I/O resources.
module ClientTransition =
    let rec update columns lines event (state: ClientSnapshot) =
        match event with
        | ClientEvent.Act(ClientAction.FromPage(id, actions)) ->
            if ClientPanels.isActive id state then
                ((state, []), actions)
                ||> List.fold (fun (current, effects) action ->
                    let next, added = update columns lines (ClientEvent.Act action) current
                    next, effects @ added)
            else
                state, []
        | _ when not (ClientRequests.accepts event state) -> state, []
        | _ ->
            let event = ClientWorkspaceReads.prepare event state

            let gitTarget snapshot =
                let view = ClientState.conversation snapshot
                snapshot.selected, view.session, view.workdir

            let changed, effects = ClientActions.reduce event state
            let navigated = ClientNavigation.afterPrepared state event changed

            let next, effects =
                if gitTarget state = gitTarget navigated then
                    navigated, effects
                else
                    let refreshed, gitEffects = ClientState.refreshGitBranch navigated

                    refreshed, effects @ gitEffects

            ClientPresentation.present next.presentationUpdates (Some state) (max 1 columns) (max 1 lines) next, effects

    /// Frame feedback stores view state only. It runs no transition and has no effects.
    let commitTerminal value (state: ClientSnapshot) =
        { state with
            interaction =
                { state.interaction with
                    terminal = value } }

    let commitReaders readers (state: ClientSnapshot) =
        { state with
            interaction =
                { state.interaction with
                    readers = readers } }
