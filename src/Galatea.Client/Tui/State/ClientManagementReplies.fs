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
                    pending = state.pending.Remove id
                }

            if pending.current then apply pending next else next, []
        | None -> state, []

    let worktreeReply id reply =
        finish id (fun pending state ->
            PanelRouter.replyWithFocus
                pending
                id
                (fun panel ->
                    match reply with
                    | WorktreeReply.Reclaimed _ ->
                        HubActions.completed "Worktree reclaimed; Session history kept." panel
                    | WorktreeReply.Applied(wt, dir, _) ->
                        HubActions.completed $"Applied worktree %s{wt.id} to %s{dir}." panel
                    | _ -> panel, PanelOutcome.Stay)
                state,
            [])

    let groupPresetReply id reply =
        finish id (fun pending state ->
            let apply (panel: ClientPanel) =
                match panel.state with
                | PanelPage.GroupEditor(GroupDetail.Edit({
                                                             mode = GroupEditorMode.Create creation
                                                         } as editor)) ->
                    let changed, message =
                        match reply with
                        | GroupPresetReply.Listed names -> { creation with presets = Some names }, None
                        | GroupPresetReply.Found preset ->
                            { creation with
                                selectedPreset = Some preset
                            },
                            None
                        | GroupPresetReply.Saved preset ->
                            { creation with
                                presets =
                                    Some(preset.name :: defaultArg creation.presets [] |> List.distinct |> List.sort)
                                selectedPreset = Some preset
                            },
                            Some("Saved preset " + preset.name)
                        | GroupPresetReply.Deleted name ->
                            { creation with
                                presets = creation.presets |> Option.map (List.filter ((<>) name))
                                selectedPreset = None
                            },
                            Some("Deleted preset " + name)

                    { panel with
                        request = None
                        notice = Option.map PanelNotice.Info message
                        state =
                            PanelPage.GroupEditor(
                                GroupDetail.Edit
                                    { editor with
                                        mode =
                                            GroupEditorMode.Create
                                                { changed with
                                                    confirmPresetDelete = false
                                                }
                                    }
                            )
                    }
                | PanelPage.GroupEditor(GroupDetail.Edit { mode = GroupEditorMode.Manage _ }) ->
                    match reply with
                    | GroupPresetReply.Saved preset ->
                        { panel with
                            request = None
                            notice = Some(PanelNotice.Info("Saved preset " + preset.name))
                        }
                    | _ -> { panel with request = None }
                | _ -> panel

            PanelRouter.reply pending id apply state, [])

    let profileReply id reply =
        finish id (fun pending next ->
            let complete update =
                PanelRouter.reply pending id (fun panel ->
                    update
                        { panel with
                            request = None
                            notice = None
                        })

            let updateList update =
                PanelRouter.map (fun panel ->
                    match panel.state with
                    | PanelPage.Profiles local ->
                        { panel with
                            state =
                                PanelPage.Profiles
                                    { local with
                                        names = update local.names
                                    }
                        }
                    | _ -> panel)

            match reply with
            | ProfileReply.Listed names ->
                complete
                    (fun panel ->
                        match panel.state with
                        | PanelPage.GroupEditor(GroupDetail.Edit editor) ->
                            { panel with
                                state = PanelPage.GroupEditor(GroupDetail.Edit { editor with profiles = Some names })
                            }
                        | PanelPage.SettingsDetail {
                                                       detail = SettingsDetail.SessionProfile _
                                                   } ->
                            { panel with
                                state =
                                    PanelPage.SettingsDetail(
                                        ConfigDetailModel.Create(SettingsDetail.SessionProfile names, None)
                                    )
                            }
                        | PanelPage.Profiles local ->
                            { panel with
                                state = PanelPage.Profiles { local with names = names }
                            }
                        | _ -> panel)
                    next,
                []
            | ProfileReply.Found profile when
                (match pending.context with
                 | RequestContext.GroupProfile _ -> true
                 | _ -> false)
                ->
                let update (panel: ClientPanel) =
                    match pending.context, panel.state with
                    | RequestContext.GroupProfile index, PanelPage.GroupEditor(GroupDetail.Edit editor) when
                        List.contains index editor.drafts
                        ->
                        { panel with
                            state =
                                PanelPage.GroupEditor(
                                    GroupDetail.Edit(
                                        GroupEditorModel.seed
                                            (GroupForms.groupProfile index profile)
                                            { editor with profiles = None }
                                    )
                                )
                        }
                    | _ -> panel

                complete update next, []
            | ProfileReply.Found profile ->
                let active = next.panel |> Option.exists (PanelRouter.matchesRequest pending id)

                let loaded =
                    complete
                        (fun panel ->
                            { panel with
                                state =
                                    PanelPage.ProfileDetail(
                                        ProfileForm.Create(ProfileDetail.Edit(profile.name, profile.permission_mode))
                                    )
                            }
                            |> DetailForms.seedValues (DetailForms.profileValues (Some profile)))
                        next

                if active then
                    { loaded with
                        interaction =
                            { loaded.interaction with
                                focusIntent = FocusIntent.PanelOpened PanelKind.ProfileDetail
                            }
                    },
                    []
                else
                    loaded, []
            | ProfileReply.Saved profile ->
                let changed =
                    complete
                        (fun panel ->
                            { panel with
                                notice = Some(PanelNotice.Info "Profile saved.")
                                state =
                                    PanelPage.ProfileDetail(
                                        ProfileForm.Create(ProfileDetail.Edit(profile.name, profile.permission_mode))
                                    )
                            }
                            |> DetailForms.seedValues (DetailForms.profileValues (Some profile)))
                        next
                    |> updateList (fun names -> profile.name :: names |> List.distinct |> List.sort)

                changed, []
            | ProfileReply.Deleted name ->
                let removed (panel: ClientPanel) =
                    match panel.state with
                    | PanelPage.ProfileDetail {
                                                  mode = ProfileDetail.Edit(original, _) | ProfileDetail.ConfirmDelete original
                                              } -> original = name
                    | _ -> false

                let changed =
                    PanelRouter.complete pending id next |> updateList (List.filter ((<>) name))

                let changed =
                    { changed with
                        panelStack =
                            PanelStack.create
                                changed.panel
                                (changed.coveredPanels |> List.filter (fst >> removed >> not))
                    }
                    |> PanelRouter.evictClosed

                if changed.panel |> Option.exists removed then
                    closePanel changed
                else
                    changed, [])

    let hostStatus id status =
        finish id (fun pending next ->
            match pending.request with
            | Request.HostStatus(_, cursor, size) when PanelRouter.exists (PanelRouter.matchesRequest pending id) next ->
                let accepted = PanelRouter.acceptHostStatus pending id cursor.IsSome status next

                match status.cursor with
                | None -> accepted, []
                | Some token ->
                    let nextId, next = requestId accepted

                    sendBackground
                        pending.target
                        pending.panelScope
                        RequestContext.Default
                        (Request.HostStatus(nextId, Some token, size))
                        next
            | _ -> next, [])

    let private subtree root (state: ClientSnapshot) =
        let children =
            seq {
                for KeyValue(id, entry) in state.sessions.entries do
                    for parent in Option.toList entry.parent do
                        yield parent, id

                for snapshot in state.sessions.details do
                    if snapshot.root = root && snapshot.session <> root then
                        yield root, snapshot.session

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

    let removeSessions session (state: ClientSnapshot) =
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

        let panelUpdate = ClientPanel.updateSessions (HubModel.remove ids)

        let pending, retired =
            state.pending
            |> Map.partition (fun _ pending ->
                keep pending.target
                || match pending.request with
                   | Request.DeleteSession _ -> true
                   | _ -> false)

        let drafts, retiredDrafts =
            state.drafts
            |> Map.partition (fun id draft ->
                not (retired.ContainsKey id)
                && (match draft with
                    | PromptDraft.Submitted(ActiveSurface.Session key, _)
                    | PromptDraft.Recovered { surface = ActiveSurface.Session key } -> keep key
                    | _ -> true))

        let released =
            [
                for KeyValue(target, view) in state.conversations do
                    if not (keep target) then
                        yield! (view.attachments |> List.map _.path)

                        for queued in view.queued do
                            yield! queued.message.attachments

                for KeyValue(_, draft) in retiredDrafts do
                    match draft with
                    | PromptDraft.Submitted(_, submitted) -> yield! (submitted.attachments |> List.map _.path)
                    | PromptDraft.Recovered recovered -> yield! (recovered.attachments |> List.map _.path)

                for KeyValue(_, pending) in retired do
                    match pending.request with
                    | Request.Message message -> yield! message.attachments
                    | _ -> ()
            ]
            |> List.distinct

        let keepEditor key _ =
            match key with
            | EditorKey.GroupMessage _
            | EditorKey.GroupAnswer _ -> true
            | EditorKey.Message target
            | EditorKey.Shell target
            | EditorKey.PrivateAnswer(target, _, _) -> keep target

        let interaction = state.interaction
        let feedback = state.feedback
        let selectedDeleted = not (keep state.selected)

        let groupFeedback =
            function
            | FeedbackOwner.Local(_, operation)
            | FeedbackOwner.Request(_, operation, _) -> operation.isGroup
            | _ -> false

        let next =
            { state with
                conversations = filter state.conversations
                sessions = state.sessions.remove ids
                turnTimings = state.turnTimings |> Map.filter (fun id _ -> keepSession id)
                records = state.records |> Map.filter (fun id _ -> keepSession id)
                groupReturn =
                    state.groupReturn
                    |> Option.filter (fun returning -> keepSession returning.session)
                director =
                    if
                        (state.director.session |> Option.exists ids.Contains)
                        || (state.director.session.IsNone && selectedDeleted)
                    then
                        DirectorSignals.empty
                    else
                        state.director
                presentationUpdates = Set.difference state.presentationUpdates targets
                pending = pending
                messageOrder = state.messageOrder |> List.filter (retired.ContainsKey >> not)
                drafts = drafts
                pendingCopy = state.pendingCopy |> Option.filter (fun copy -> keep copy.target)
                metadataRefresh = List.filter keep state.metadataRefresh
                recordProgress = state.recordProgress |> Map.filter (fun (target, _, _) _ -> keep target)
                panelStack =
                    PanelStack.create
                        state.panel
                        (state.coveredPanels |> List.filter (fun (panel, _) -> keep panel.owner))
                interaction =
                    { interaction with
                        editors = Map.filter keepEditor interaction.editors
                        readers =
                            interaction.readers
                            |> Map.filter (fun key _ ->
                                match key with
                                | ReaderKey.Group _ -> true
                                | ReaderKey.Conversation target
                                | ReaderKey.Panel(_, target, _, _) -> keep target)
                        historyPositions = Map.filter keepEditor interaction.historyPositions
                    }
                feedback =
                    { feedback with
                        conditions =
                            feedback.conditions
                            |> Map.filter (fun owner condition ->
                                groupFeedback owner || Option.forall keep condition.target)
                        actionOwner =
                            feedback.actionOwner
                            |> Option.filter (fun owner -> not selectedDeleted || groupFeedback owner)
                    }
            }
            |> PanelRouter.map panelUpdate
            |> PanelRouter.mapStatus (fun local ->
                { local with
                    snapshot =
                        local.snapshot
                        |> Option.map (fun status ->
                            { status with
                                sessions = List.filter (fun row -> keepSession row.session) status.sessions
                            })
                })
            |> PanelRouter.evictClosed

        let next =
            if selectedDeleted then
                let id, next = requestId next
                let workdir = state.workdir

                { next with
                    active =
                        match next.active with
                        | ActiveSurface.Session _ -> ActiveSurface.Session id
                        | ActiveSurface.Group _ -> next.active
                    lastSession = id
                    groupReturn = None
                    conversations = next.conversations.Add(id, draft next workdir)
                    interaction =
                        { next.interaction with
                            focusIntent = FocusIntent.Composer
                        }
                    presentationUpdates = next.presentationUpdates.Add id
                }
                |> PanelRouter.showConversation
            else
                next

        next,
        [
            for KeyValue(target, view) in state.conversations do
                if not (keep target) then
                    for shell in Option.toList view.shellRunning do
                        yield ClientEffect.InterruptShell shell

            if not released.IsEmpty then
                yield ClientEffect.ReleaseAttachments released
        ]

    let deleted id session count (state: ClientSnapshot) =
        let next =
            match state.pending.TryFind id with
            | Some pending ->
                PanelRouter.complete
                    pending
                    id
                    { state with
                        pending = state.pending.Remove id
                    }
            | None -> state

        let next, interrupted = removeSessions session next

        let next =
            { next with
                feedback = ClientFeedback.confirm ($"Deleted {count} session(s).") next.feedback
            }

        match next.panel with
        | Some {
                   state = PanelPage.Hub browser
                   request = None
               } when next.connected ->
            let query = HubModel.query browser
            let id, next = requestId next

            let next, refreshed =
                sendRequest RequestContext.Default (Request.Sessions(id, query)) next

            next, interrupted @ refreshed
        | _ -> next, interrupted
