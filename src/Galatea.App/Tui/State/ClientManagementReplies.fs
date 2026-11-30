namespace Galatea.Tui

open Galatea.Protocol

module internal ClientManagementReplies =
    open ClientState
    open ClientRequests

    let private finish id apply (state: ClientSnapshot) =
        match state.pending.TryFind id with
        | Some pending ->
            let next =
                { state with
                    pending = state.pending.Remove id }

            if pending.current then apply pending next else next, []
        | None -> state, []

    let profileReply id reply =
        finish id (fun pending next ->
            let complete update =
                ClientPanels.reply pending id (fun panel ->
                    { update panel with
                        request = None
                        notice = None })

            let updateList update =
                ClientPanels.map (fun panel ->
                    match panel.state with
                    | PanelState.Profiles names ->
                        { panel with
                            state = PanelState.Profiles(update names) }
                    | _ -> panel)

            match reply with
            | ProfileReply.Listed names ->
                complete
                    (fun panel ->
                        match panel.state with
                        | PanelState.ChannelDetail(ChannelDetail.Edit editor) ->
                            { panel with
                                state =
                                    PanelState.ChannelDetail(ChannelDetail.Edit { editor with profiles = Some names }) }
                        | PanelState.SettingsDetail(SettingsDetail.SessionProfile _, _) ->
                            { panel with
                                state = PanelState.SettingsDetail(SettingsDetail.SessionProfile names, None) }
                        | _ ->
                            { panel with
                                state = PanelState.Profiles names })
                    next,
                []
            | ProfileReply.Found profile when
                (match pending.context with
                 | RequestContext.RoomProfile _ -> true
                 | _ -> false)
                ->
                let update (panel: ClientPanel) =
                    match pending.context, panel.state with
                    | RequestContext.RoomProfile index, PanelState.ChannelDetail(ChannelDetail.Edit editor) when
                        List.contains index editor.drafts
                        ->
                        { panel with
                            state = PanelState.ChannelDetail(ChannelDetail.Edit { editor with profiles = None }) }
                        |> DetailForms.mergeValues (DetailForms.roomProfile index profile)
                    | _ -> panel

                complete update next, []
            | ProfileReply.Found profile ->
                let active = next.panel |> Option.exists (ClientPanels.matchesRequest pending id)

                let loaded =
                    complete
                        (fun panel ->
                            { panel with
                                state =
                                    PanelState.ProfileDetail(
                                        ProfileDetail.Edit(profile.name, profile.permission_mode)
                                    ) }
                            |> DetailForms.seedValues (DetailForms.profileValues (Some profile)))
                        next

                if active then
                    { loaded with
                        interaction =
                            { loaded.interaction with
                                focusIntent = FocusIntent.PanelOpened PanelKind.ProfileDetail } },
                    []
                else
                    loaded, []
            | ProfileReply.Saved profile ->
                let changed =
                    complete
                        (fun panel ->
                            { panel with
                                state =
                                    PanelState.ProfileDetail(
                                        ProfileDetail.Edit(profile.name, profile.permission_mode)
                                    ) }
                            |> DetailForms.seedValues (DetailForms.profileValues (Some profile)))
                        next
                    |> updateList (fun names -> profile.name :: names |> List.distinct |> List.sort)

                changed, []
            | ProfileReply.Deleted name ->
                let removed (panel: ClientPanel) =
                    match panel.state with
                    | PanelState.ProfileDetail(ProfileDetail.Edit(original, _) | ProfileDetail.ConfirmDelete original) ->
                        original = name
                    | _ -> false

                let changed =
                    ClientPanels.complete pending id next |> updateList (List.filter ((<>) name))

                let changed =
                    { changed with
                        coveredPanels = changed.coveredPanels |> List.filter (fst >> removed >> not) }
                    |> ClientPanels.evictClosedReaders

                if changed.panel |> Option.exists removed then
                    closePanel changed
                else
                    changed, [])

    let hostStatus id status =
        finish id (fun pending next ->
            let active = next.panel |> Option.exists (ClientPanels.matchesRequest pending id)
            let next = ClientPanels.complete pending id next

            if active then
                { next with hostStatus = Some status }, []
            else
                next, [])

    let deleteRefusal (problem: ProtocolProblem) (pending: PendingRequest) panel =
        match pending.request with
        | Request.DeleteSession(_, session, false) when problem.code = ProblemCode.ActiveSubtree ->
            ClientPanel.updateSessions
                (fun browser ->
                    { browser with
                        deletion = Some(SessionDeletion.ForceSubtree session) })
                panel
        | _ -> panel

    let private subtree root (state: ClientSnapshot) =
        let snapshots =
            seq {
                yield! state.sessions.Values

                for panel in Seq.append (Option.toList state.panel) (Seq.map fst state.coveredPanels) do
                    for page in Option.toList panel.sessionPage do
                        yield! page.entries |> Seq.map _.snapshot
            }

        let children =
            seq {
                for snapshot in snapshots do
                    for parent in Option.toList snapshot.parent do
                        yield parent, snapshot.session

                    if snapshot.root = root && snapshot.session <> root then
                        yield root, snapshot.session

                for status in Option.toList state.hostStatus do
                    for session in status.sessions do
                        for parent in Option.toList session.parent do
                            yield parent, session.session
            }
            |> Seq.groupBy fst
            |> Seq.map (fun (parent, links) -> parent, Seq.map snd links |> Seq.toList)
            |> Map.ofSeq

        let rec visit remaining seen =
            match remaining with
            | [] -> seen
            | id :: rest when Set.contains id seen -> visit rest seen
            | id :: rest ->
                let branch = children.TryFind id |> Option.defaultValue []
                visit (branch @ rest) (Set.add id seen)

        visit [ root ] Set.empty

    let private removeSessions session (state: ClientSnapshot) =
        let ids = subtree session state

        let targets =
            (ids, state.conversations)
            ||> Map.fold (fun targets key view ->
                if Option.exists ids.Contains view.session then
                    Set.add key targets
                else
                    targets)

        let keep target = not (targets.Contains target)
        let keepSession id = not (ids.Contains id)
        let filter map = Map.filter (fun key _ -> keep key) map

        let panelUpdate =
            ClientPanel.updateSessions (fun browser ->
                { browser with
                    page =
                        browser.page
                        |> Option.map (fun (query, page) ->
                            query,
                            { page with
                                entries = List.filter (fun entry -> keepSession entry.snapshot.session) page.entries })
                    expandedSessions = Set.difference browser.expandedSessions ids
                    deletion =
                        browser.deletion
                        |> Option.filter (function
                            | SessionDeletion.Confirm(id, _)
                            | SessionDeletion.ForceSubtree id -> keepSession id) })

        let pending, retired =
            state.pending |> Map.partition (fun _ request -> keep request.target)

        let drafts, retiredDrafts =
            state.drafts
            |> Map.partition (fun id draft ->
                not (retired.ContainsKey id)
                && (match draft with
                    | PromptDraft.Submitted(ActiveSurface.Session key, _)
                    | PromptDraft.Recovered { surface = ActiveSurface.Session key } -> keep key
                    | _ -> true))

        let released =
            [ for KeyValue(target, view) in state.conversations do
                  if not (keep target) then
                      yield! List.map _.path view.attachments

                      for queued in view.queued do
                          yield! queued.message.attachments

              for KeyValue(_, draft) in retiredDrafts do
                  match draft with
                  | PromptDraft.Submitted(_, submitted) -> yield! List.map _.path submitted.attachments
                  | PromptDraft.Recovered recovered -> yield! List.map _.path recovered.attachments

              for KeyValue(_, pending) in retired do
                  match pending.request with
                  | Request.Message message -> yield! message.attachments
                  | _ -> () ]
            |> List.distinct

        let keepEditor key _ =
            match key with
            | EditorKey.ChannelMessage _
            | EditorKey.RoomAnswer _ -> true
            | EditorKey.Message target
            | EditorKey.Shell target
            | EditorKey.Panel(target, _) -> keep target

        let interaction = state.interaction
        let feedback = state.feedback
        let selectedDeleted = not (keep state.selected)

        let channelFeedback =
            function
            | FeedbackOwner.Local(_, operation)
            | FeedbackOwner.Request(_, operation, _) -> operation.isChannel
            | _ -> false

        let next =
            { state with
                conversations = filter state.conversations
                sessions = state.sessions |> Map.filter (fun id _ -> keepSession id)
                turnTimings = state.turnTimings |> Map.filter (fun id _ -> keepSession id)
                liveSessions = Set.difference state.liveSessions ids
                records = state.records |> Map.filter (fun id _ -> keepSession id)
                attention = Set.difference state.attention ids
                presentationUpdates = Set.difference state.presentationUpdates targets
                pending = pending
                messageOrder = state.messageOrder |> List.filter (retired.ContainsKey >> not)
                drafts = drafts
                pendingCopy = state.pendingCopy |> Option.filter (fun copy -> keep copy.target)
                metadataRefresh = List.filter keep state.metadataRefresh
                recordProgress = state.recordProgress |> Map.filter (fun (target, _, _) _ -> keep target)
                hostStatus =
                    state.hostStatus
                    |> Option.map (fun status ->
                        { status with
                            sessions = List.filter (fun row -> keepSession row.session) status.sessions })
                coveredPanels = state.coveredPanels |> List.filter (fun (panel, _) -> keep panel.owner)
                interaction =
                    { interaction with
                        editors = Map.filter keepEditor interaction.editors
                        readers =
                            interaction.readers
                            |> Map.filter (fun key _ ->
                                match key with
                                | ReaderKey.Channel _ -> true
                                | ReaderKey.Conversation target
                                | ReaderKey.Panel(target, _, _) -> keep target)
                        clipboardPending = interaction.clipboardPending |> Option.filter (fun data -> keep data.target)
                        referenceOrigin = interaction.referenceOrigin |> Option.filter (fst >> keep)
                        historyPositions = Map.filter keepEditor interaction.historyPositions }
                feedback =
                    { feedback with
                        conditions =
                            feedback.conditions
                            |> Map.filter (fun owner condition ->
                                channelFeedback owner || Option.forall keep condition.target)
                        actionOwner =
                            feedback.actionOwner
                            |> Option.filter (fun owner -> not selectedDeleted || channelFeedback owner) } }
            |> ClientPanels.map panelUpdate

        let next =
            if selectedDeleted then
                let id, next = requestId next
                let workdir = (conversation state).workdir

                { next with
                    active =
                        match next.active with
                        | ActiveSurface.Session _ -> ActiveSurface.Session id
                        | ActiveSurface.Channel _ -> next.active
                    lastSession = id
                    channelReturn = None
                    conversations = next.conversations.Add(id, draft next workdir)
                    interaction =
                        { next.interaction with
                            focusIntent = FocusIntent.Composer }
                    presentationUpdates = next.presentationUpdates.Add id }
                |> ClientPanels.showConversation
            else
                next

        next,
        [ for KeyValue(target, view) in state.conversations do
              if not (keep target) then
                  for shell in Option.toList view.shellRunning do
                      yield ClientEffect.InterruptShell shell

          if not released.IsEmpty then
              yield ClientEffect.ReleaseAttachments released ]

    let deleted id session count (state: ClientSnapshot) =
        let next =
            match state.pending.TryFind id with
            | Some pending ->
                ClientPanels.complete
                    pending
                    id
                    { state with
                        pending = state.pending.Remove id }
            | None -> state

        let next, interrupted = removeSessions session next

        let next =
            { next with
                feedback = ClientFeedback.confirm (sprintf "Deleted %d session(s)." count) next.feedback }

        match next.panel with
        | Some({ state = PanelState.Workspace _
                 request = None } as panel) when next.connected ->
            let query = sessionQuery panel
            let id, next = requestId next

            let next, refreshed =
                sendRequest RequestContext.Default (Request.Sessions(id, query)) next

            next, interrupted @ refreshed
        | _ -> next, interrupted
