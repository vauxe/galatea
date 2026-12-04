namespace Galatea.Tui

open Galatea.Protocol

module internal Tools =
    open ClientState
    open ClientConversations

    let initialize refresh (state: ClientSnapshot) =
        match state.panel with
        | Some {
                   state = PanelPage.Tools local
                   owner = owner
               } when state.connected && owner = state.selected ->
            let view = conversation state
            let query = local.filter.Text.Trim()

            if refresh then
                refreshCapabilities query state
            elif view.capabilities |> Option.forall (fun data -> data.sessionId <> view.session) then
                requestCapabilities query None state
            else
                state, []
        | _ -> state, []

    let afterSessionChanged before (next, effects) =
        if (conversation before).session = (conversation next).session then
            next, effects
        else
            let refreshed, read = initialize false next
            refreshed, effects @ read

    let private toggle tool current =
        if List.contains tool current then
            List.filter ((<>) tool) current
        else
            current @ [ tool ]

    let private editDraftTools tools (state: ClientSnapshot) =
        let view = conversation state
        let setup = { view.setup with tools = Some tools }

        match SessionSetup.validateDetails setup.instructions setup.profile setup.tools with
        | Ok() -> change state.selected (ConversationState.setup setup) state, []
        | Error reason -> validationFailed (ClientOperation.Settings SettingsOperation.Capabilities) reason state

    let toggleTool tool (state: ClientSnapshot) =
        let view = conversation state

        if
            not (
                state.connected
                && (state.panel
                    |> Option.exists (fun panel -> panel.name = PanelKind.Tools && panel.owner = state.selected))
                && (view.capabilities
                    |> Option.exists (fun page ->
                        (page.status = CapabilityStatus.Ready || page.status = CapabilityStatus.Loading)
                        && List.exists (fun (entry: CapabilityEntry) -> entry.name = tool) page.entries))
            )
        then
            state, []
        else
            match view.session with
            | Some id ->
                match state.sessions.TryFind id with
                | Some session when session.state <> SessionRunState.Closed ->
                    let tools = toggle tool (allowedTools session state)

                    sendControl
                        (fun session ->
                            ControlRequest.Bind(
                                session,
                                { BindingRequest.empty with
                                    tools = Some tools
                                }
                            ))
                        state
                | _ -> state, []
            | None ->
                match draftToolSelection view with
                | Some tools -> editDraftTools (toggle tool tools) state
                | None -> state, []

    let startEmpty (state: ClientSnapshot) =
        let view = conversation state

        if
            state.connected
            && (state.panel
                |> Option.exists (fun panel -> panel.name = PanelKind.Tools && panel.owner = state.selected))
            && view.session.IsNone
            && view.setup.tools.IsNone
            && (view.capabilities
                |> Option.exists (fun page -> page.baseline = DraftToolBaseline.TooLarge))
        then
            editDraftTools [] state
        else
            state, []
