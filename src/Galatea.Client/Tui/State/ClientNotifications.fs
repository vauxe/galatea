namespace Galatea.Tui

open Galatea.App.Common
open System
open Galatea.Protocol
open Galatea.Terminal

module internal ClientNotifications =
    open ClientConversations
    open ClientRequests
    open ClientReads
    open ClientState
    open ClientDrafts

    let private applySessionFacts live key (snapshot: SessionDetail) (state: ClientSnapshot) =
        let next =
            { state with
                sessions = state.sessions.observe (if live then DetailSource.Live else DetailSource.Read) snapshot
                metadataRefresh = state.metadataRefresh |> List.filter ((<>) key)
                feedback = ClientFeedback.resolve (operationOwner key ClientOperation.SessionMetadata) state.feedback
            }

        let next =
            change
                key
                (fun v ->
                    ({ v with
                        historyThrough =
                            if v.session = Some snapshot.session then
                                v.historyThrough
                            else
                                None
                        historyRepair =
                            if v.session = Some snapshot.session then
                                v.historyRepair
                            else
                                None
                        historyRequest =
                            if v.session = Some snapshot.session then
                                v.historyRequest
                            else
                                None
                        desiredHistoryTarget =
                            if v.session = Some snapshot.session then
                                v.desiredHistoryTarget
                            else
                                None
                        reveal = if v.session = Some snapshot.session then v.reveal else None
                     }
                     |> ConversationState.bind snapshot.session))
                next

        PanelRouter.map
            (fun panel ->
                match panel.state with
                | PanelPage.Rename local when panel.owner = key ->
                    { panel with
                        state = PanelPage.Rename(Dialogs.Rename.syncTitle (defaultArg snapshot.title "") local)
                    }
                | _ -> panel)
            next

    let private resetSessionHistory key (state: ClientSnapshot) =
        let next =
            change
                key
                (fun view ->
                    let retained =
                        view.items
                        |> Map.toSeq
                        |> Seq.choose (fun (id, item) ->
                            if item.recordPosition.IsSome || item.call.IsSome || item.turn.IsSome then
                                Some id
                            else
                                None)
                        |> Set.ofSeq

                    { ConversationState.updateTimeline (ConversationTimeline.remove retained) view with
                        cursor = None
                        historyLoaded = false
                        historyThrough = None
                        historyRepair = None
                        historyRequest = None
                        desiredHistoryTarget = None
                        reveal = None
                        expanded = Set.empty
                    })
                state

        let pending =
            next.pending
            |> Map.map (fun _ pending ->
                match pending.request with
                | Request.ReadHistory _ when pending.target = key -> { pending with current = false }
                | _ -> pending)

        { next with pending = pending }

    let private showNewQuestion key (snapshot: SessionDetail) (state: ClientSnapshot) (next: ClientSnapshot) =
        let previousQuestion =
            state.sessions.detail snapshot.session
            |> Option.bind _.question
            |> Option.map _.id

        let question = snapshot.question

        let editor =
            next.interaction.editors.TryFind(EditorKey.composer next.selected false)

        let view = conversation next
        let reader = next.interaction.reader next.readerKey

        if
            next.active = ActiveSurface.Session key
            && question.IsSome
            && previousQuestion <> (question |> Option.map _.id)
            && canAutoOpenQuestion next
            && next.focusOrigin.region <> FocusRegion.Conversation
            && reader.Follow
            && reader.Selection.IsNone
            && not view.shellMode
            && view.attachments.IsEmpty
            && (editor |> Option.forall (fun value -> value.Length = 0))
        then
            PanelRouter.openPanel (PanelPage.Question(QuestionModel.Private(question, None))) next
        else
            next

    let private applySession live (snapshot: SessionDetail) (state: ClientSnapshot) =
        let previousOpt = state.sessions.detail snapshot.session

        let pathChanged = headRewound snapshot state

        let directoryChanged =
            previousOpt
            |> Option.exists (fun previous ->
                WorkspaceSnapshot.directory previous.workspace
                <> WorkspaceSnapshot.directory snapshot.workspace)

        let key =
            state.conversations
            |> Map.tryFindKey (fun _ view -> view.session = Some snapshot.session)
            |> Option.defaultWith (fun () ->
                if
                    state.conversations.TryFind snapshot.selector
                    |> Option.exists (fun view -> view.session.IsNone)
                then
                    snapshot.selector
                else
                    snapshot.session)

        let stateChangeFeedback =
            match previousOpt with
            | Some previous when state.active = ActiveSurface.Session key ->
                if previous.binding.provider <> snapshot.binding.provider then
                    Some(
                        ClientFeedback.confirm (
                            System.String.Format(
                                System.Globalization.CultureInfo.InvariantCulture,
                                "Session model: {0} / {1}.",
                                ((defaultArg snapshot.binding.provider "Current provider")),
                                (snapshot.binding.model)
                            )
                        )
                    )
                elif previous.binding.model <> snapshot.binding.model then
                    Some(ClientFeedback.confirm ($"Session model: {snapshot.binding.model}."))
                elif previous.binding.reasoning_effort <> snapshot.binding.reasoning_effort then
                    Some(
                        ClientFeedback.confirm (
                            snapshot.binding.reasoning_effort
                            |> Option.map ((fun value1 -> $"Reasoning effort: {value1}."))
                            |> Option.defaultValue "Reasoning effort cleared."
                        )
                    )
                elif
                    WorkspaceSnapshot.directory previous.workspace
                    <> WorkspaceSnapshot.directory snapshot.workspace
                then
                    Some(
                        ClientFeedback.confirm (
                            System.String.Format(
                                System.Globalization.CultureInfo.InvariantCulture,
                                "Working directory: {0}.",
                                ((defaultArg (WorkspaceSnapshot.directory snapshot.workspace) "(none)"))
                            )
                        )
                    )
                elif previous.binding.permission_mode <> snapshot.binding.permission_mode then
                    Some(ClientFeedback.permissionMode snapshot.binding.permission_mode)
                elif previous.binding.tools <> snapshot.binding.tools then
                    Some(
                        ClientFeedback.confirm (
                            if snapshot.binding.tools.IsEmpty then
                                "Allowed tools cleared."
                            else
                                System.String.Format(
                                    System.Globalization.CultureInfo.InvariantCulture,
                                    "Allowed tools: {0}.",
                                    ((String.concat ", " snapshot.binding.tools))
                                )
                        )
                    )
                elif previous.budget_limit <> snapshot.budget_limit then
                    Some(
                        ClientFeedback.confirm (
                            match snapshot.budget_limit with
                            | Some lim -> $"Token budget: {lim}."
                            | None -> "Token budget cleared."
                        )
                    )
                elif previous.state <> snapshot.state && snapshot.state = SessionRunState.Closed then
                    Some(ClientFeedback.confirm ("Session closed."))
                else
                    None
            | _ -> None

        let next = applySessionFacts live key snapshot state

        let next =
            if
                snapshot.state = SessionRunState.Running
                && (not (state.turnTimings.ContainsKey snapshot.session)
                    || previousOpt
                       |> Option.exists (fun previous ->
                           previous.state = SessionRunState.Idle || previous.state = SessionRunState.Closed))
            then
                { next with
                    turnTimings =
                        next.turnTimings.Add(
                            snapshot.session,
                            {
                                startedMs = state.nowMs
                                stepStartedMs = state.nowMs
                            }
                        )
                }
            else
                next

        let next =
            if
                snapshot.stepping
                && (previousOpt |> Option.exists (fun previous -> not previous.stepping))
            then
                { next with
                    turnTimings =
                        next.turnTimings
                        |> Map.change
                            snapshot.session
                            (Option.map (fun timing ->
                                { timing with
                                    stepStartedMs = state.nowMs
                                }))
                }
            else
                next

        let next =
            match stateChangeFeedback with
            | Some feedback ->
                { next with
                    feedback = feedback next.feedback
                }
            | None -> next

        let next =
            if pathChanged then
                { resetSessionHistory key next with
                    records = next.records.Remove snapshot.session
                }
            else
                next

        let next =
            if directoryChanged then
                change
                    key
                    (fun view ->
                        { view with
                            gitBranchCache = None
                            gitBranchRequest = None
                            capabilities =
                                view.capabilities
                                |> Option.map (fun capabilities ->
                                    { capabilities with
                                        status = CapabilityStatus.Unavailable
                                        cursor = None
                                        notice = Some "Working directory changed."
                                    })
                        })
                    next
            else
                next

        let next, effects =
            { next with
                pending =
                    if directoryChanged then
                        next.pending
                        |> Map.map (fun _ pending ->
                            if
                                pending.target = key
                                && (match pending.request with
                                    | Request.Settings(_, SettingsRequest.Capabilities _) -> true
                                    | _ -> false)
                            then
                                { pending with current = false }
                            else
                                pending)
                    else
                        next.pending
            }
            |> fun current ->
                // A head this client has not read means it has not loaded the conversation or missed records, as
                // after reconnecting.
                let view = current.conversations[key]

                let wasLoaded =
                    state.conversations.TryFind key
                    |> Option.exists (fun previous -> previous.historyLoaded)

                if
                    (pathChanged || view.historyRepair.IsSome || missingHead snapshot current)
                    && (key = current.selected || view.historyLoaded || wasLoaded)
                    && view.historyRequest.IsNone
                then
                    history false key None None current
                else
                    current, []

        let notice =
            if
                live
                && state.connected
                && state.sessions.live snapshot.session
                && state.preferences.notifications <> NotificationMode.Off
                && not state.windowFocused
            then
                previousOpt
                |> Option.bind (fun previous ->
                    let title = defaultArg snapshot.title snapshot.selector
                    let question = snapshot.question |> Option.map _.id
                    let before = previous.question |> Option.map _.id

                    if question.IsSome && question <> before then
                        Some(ClientEffect.NotifyAttention $"Galatea: waiting for input (%s{title})")
                    elif
                        (previous.state = SessionRunState.Running
                         || previous.state = SessionRunState.Waiting)
                        && snapshot.state = SessionRunState.Idle
                        && question.IsNone
                        && (state.turnTimings.TryFind snapshot.session
                            |> Option.exists (fun timing -> state.nowMs - timing.startedMs >= 5000L))
                    then
                        Some(ClientEffect.NotifyAttention $"Galatea: finished (%s{title})")
                    else
                        None)
            else
                None

        let next = showNewQuestion key snapshot state next

        next, effects @ Option.toList notice

    let private staleSession (snapshot: SessionDetail) (state: ClientSnapshot) =
        (state.hostInstance |> Option.exists ((<>) snapshot.instance))
        || (state.sessions.detail snapshot.session
            |> Option.exists (fun prior -> prior.instance = snapshot.instance && prior.revision > snapshot.revision))

    let private receivedSession live (snapshot: SessionDetail) (state: ClientSnapshot) =
        if staleSession snapshot state then
            state, []
        else
            applySession live snapshot state

    let private acceptedMessage
        id
        session
        input
        sequence
        (pending: PendingRequest)
        (message: Message)
        (next: ClientSnapshot)
        =
        let inputId = "input:" + input

        let confirmedId =
            pending.messageOrigin.shellDisplayId |> Option.defaultValue inputId

        let next =
            match pending.messageOrigin.shellDisplayId with
            | Some displayId ->
                change
                    pending.target
                    (fun view ->
                        { view with
                            shellInputs = view.shellInputs.Add(inputId, displayId)
                        })
                    next
            | None -> next

        let wasDraft =
            next.conversations.TryFind pending.target
            |> Option.exists (fun view -> view.session.IsNone)

        let next =
            change
                pending.target
                (fun v ->
                    let v =
                        if confirmedId <> inputId then
                            ConversationState.updateTimeline (ConversationTimeline.remove (Set.singleton inputId)) v
                        else
                            v

                    v
                    |> ConversationState.updateTimeline (ConversationTimeline.rename ("pending:" + id) confirmedId)
                    |> ConversationState.bind session)
                next

        let next =
            if wasDraft then
                { next with
                    feedback = ClientFeedback.resolve (localOwner pending.target ClientOperation.Rename) next.feedback
                }
            else
                next

        let label =
            if message.context_only then
                "User shell · shared"
            else
                "You"

        let kind =
            if message.context_only then
                ItemKind.Shell
            else
                ItemKind.User

        let next =
            let retained =
                next.conversations[pending.target].items.TryFind confirmedId
                |> Option.bind _.recordPosition
                |> Option.exists (fun position -> position >= sequence)

            if retained then
                shellDelivery pending.target pending.messageOrigin ItemState.Shared next
            else
                add
                    pending.target
                    { item inputId kind label message.text (ClientItemSource.Record sequence) ItemState.Complete with
                        record = Some(RecordId.create input)
                    }
                    next

        let waiting = next.conversations[pending.target].queued

        let next = change pending.target (fun view -> { view with queued = [] }) next

        let next, historyEffects = history false pending.target None None next

        if not next.connected then
            next, historyEffects
        else
            waiting
            |> List.fold
                (fun (current, effects) queued ->
                    let request =
                        { queued.message with
                            target = MessageTarget.Session session
                        }

                    let updated, emitted =
                        sendBackground
                            pending.target
                            None
                            (RequestContext.Message queued.origin)
                            (Request.Message request)
                            current

                    updated, effects @ emitted)
                (next, historyEffects)

    let private acceptedRewind active session (pending: PendingRequest) (next: ClientSnapshot) =
        let next =
            match pending.context with
            | RequestContext.RestorePrompt draft ->
                let key = EditorKey.composer pending.target false

                let next =
                    updateEditor
                        key
                        (fun editor ->
                            editor.Replace(
                                if editor.Length = 0 then
                                    draft.text
                                else
                                    draft.text + "\n\n" + editor.Text
                            ))
                        next

                let matches (panel: ClientPanel) =
                    pending.panelScope = Some panel.scope
                    && panel.owner = pending.target
                    && panel.name = PanelKind.Rewind

                let next =
                    { next with
                        panelStack =
                            PanelStack.create next.panel (next.coveredPanels |> List.filter (fst >> matches >> not))
                    }
                    |> PanelRouter.evictClosed

                if next.selected = pending.target && active then
                    { next with
                        interaction =
                            { next.interaction with
                                focusIntent = FocusIntent.Composer
                            }
                    }
                    |> PanelRouter.update (fun panel ->
                        match panel.state with
                        | PanelPage.Rewind local ->
                            { panel with
                                state = PanelPage.Rewind { local with originScroll = None }
                            }
                        | _ -> panel)
                    |> PanelRouter.showConversation
                else
                    next
            | _ -> next

        let next, effects = requestSessionMetadata false pending.target session next

        { next with
            feedback = ClientFeedback.confirm "Conversation rewound." next.feedback
        },
        effects

    let private acceptedAnswer session question (pending: PendingRequest) (next: ClientSnapshot) =
        let next, returnEffects =
            match next.panel with
            | Some panel when
                next.activeGroup.IsNone
                && panel.owner = pending.target
                && (match panel.state with
                    | PanelPage.Question(QuestionModel.Private(Some value, _)) -> value.id = question
                    | _ -> false)
                ->
                closePanel next
            | _ -> next, []

        let next =
            match pending.context with
            | RequestContext.GroupAnswer cid when desiredGroupSubscription next <> Some cid -> next
            | _ ->
                { next with
                    feedback = ClientFeedback.confirm "Answer recorded." next.feedback
                }

        match pending.context with
        | RequestContext.GroupAnswer cid -> ClientGroups.settleAnswer cid session question next, returnEffects
        | _ ->
            let next, metadataEffects = requestSessionMetadata false pending.target session next
            let next, historyEffects = history false pending.target None None next
            next, returnEffects @ metadataEffects @ historyEffects

    let private receivedAccepted id session input sequence (state: ClientSnapshot) =
        match state.pending.TryFind id with
        | None -> state, []
        | Some pending ->
            let active = state.panel |> Option.exists (PanelRouter.matchesRequest pending id)

            let state =
                match pending.request with
                | Request.Control(_, ControlRequest.Close _) when pending.current ->
                    PanelRouter.replyWithFocus
                        pending
                        id
                        (HubActions.completed "Session closed. History is kept.")
                        state
                | _ -> state

            let next = confirmAdmission id pending state

            match pending.request with
            | Request.Message message ->
                let next, cleanup = acceptedAttachments message.attachments pending.target next
                let next, effects = acceptedMessage id session input sequence pending message next
                next, cleanup @ effects
            | Request.Control(_, ControlRequest.Fork _) when
                next.active = ActiveSurface.Session pending.target && pending.current
                ->
                selectSession false session next
            | Request.Control(_, ControlRequest.Rewind _) -> acceptedRewind active session pending next
            | Request.Control(_, ControlRequest.Bind(_, binding)) ->
                match pending.context with
                | RequestContext.SaveDefaultAfterBind(version, section) ->
                    saveChatDefault pending.target true version section next
                | RequestContext.Default when
                    pending.current
                    && next.active = ActiveSurface.Session pending.target
                    && next.feedback.actionOwner = Some(requestOwner pending)
                    ->
                    match binding, next.feedback.progress with
                    | { model = Some model }, Some { severity = NoticeSeverity.InProgress } ->
                        { next with
                            feedback = ClientFeedback.confirm ("Session model: " + model + ".") next.feedback
                        },
                        []
                    | _ -> next, []
                | _ -> next, []
            | Request.Control(_, ControlRequest.Close _)
            | Request.Control(_, ControlRequest.Budget _) -> next, []
            | Request.AnswerPayload(_, question, _) -> acceptedAnswer session question pending next
            | Request.Control(_, ControlRequest.Compact _)
            | Request.Control(_, ControlRequest.Cancel _) -> next, []
            | _ ->
                { next with
                    feedback = ClientFeedback.progress "Sent · waiting for reply" next.feedback
                },
                []

    let private interveningLiveDetail (pending: PendingRequest) state =
        match pending.request, pending.context with
        | Request.GetSession(_, session), RequestContext.SessionMetadata baseline ->
            let canonical =
                state.conversations.TryFind pending.target
                |> Option.bind _.session
                |> Option.defaultValue session

            let current = liveRevision canonical state
            if current <> baseline then current else None
        | _ -> None

    let private receivedProblem (problem: ProtocolProblem) (state: ClientSnapshot) =
        let initialState = state
        let pending = problem.id |> Option.bind state.pending.TryFind

        let owned =
            match pending, problem.id with
            | Some {
                       request = Request.Settings(_, SettingsRequest.Capabilities query)
                   } as request,
              Some id ->
                request
                |> Option.filter (fun pending -> (capabilityRequestView pending id query state).IsSome)
            | _ -> pending

        let state =
            match owned, problem.id with
            | Some pending, Some id ->
                let accept panel =
                    let updated, outcome = HubActions.refuse problem pending panel

                    { ClientPanel.withRequest None updated with
                        notice = Some(PanelNotice.Attention problem.text)
                    },
                    outcome

                PanelRouter.replyWithFocus pending id accept state
            | None, Some id when pending.IsSome -> PanelRouter.complete pending.Value id state
            | _ -> state

        let pending = owned
        let state = ClientReads.failed pending state

        let next =
            { state with
                pending =
                    problem.id
                    |> Option.map state.pending.Remove
                    |> Option.defaultValue state.pending
                messageOrder =
                    problem.id
                    |> Option.map (fun id -> state.messageOrder |> List.filter ((<>) id))
                    |> Option.defaultValue state.messageOrder
            }

        match pending, problem.id with
        | Some {
                   request = Request.Group(_, GroupRequest.Subscribe(Some group))
               },
          Some _ -> ClientGroups.subscriptionFailed group problem next
        | Some request, Some _ when ClientReads.silentFailure request initialState -> next, []
        | Some { request = Request.Btw _ }, Some _ -> next, []
        | Some { context = RequestContext.SetupBind }, Some _ ->
            let notice = "Model saved · couldn't bind this Session. " + problem.text

            { next with
                feedback = ClientFeedback.attention notice next.feedback
                setup =
                    next.setup
                    |> Option.map (fun wizard ->
                        { wizard with
                            feedback = Some(SetupWizard.Problem notice)
                        })
            },
            []
        | Some {
                   context = RequestContext.ChatDefaultSave section
                   target = target
               },
          Some _ -> chatDefaultFailure section target problem.text next, []
        | Some request, Some problemId ->
            let applies =
                match request.context with
                | RequestContext.Configuration -> currentDefaults request initialState
                | _ -> true

            let next =
                if request.current && applies then
                    { next with
                        feedback =
                            ClientFeedback.report
                                (requestOwner request)
                                problemId
                                (Some request.target)
                                problem.text
                                next.feedback
                    }
                else
                    next

            let next =
                if request.context = RequestContext.Configuration && applies then
                    change
                        request.target
                        (fun v ->
                            (v
                             |> ConversationState.providerChoice (v.providerChoice.withDefault None)
                             |> ConversationState.modelChoice (v.modelChoice.withDefault None)
                             |> ConversationState.effortChoice (v.effortChoice.withDefault None)))
                        next
                else
                    next

            match request.request with
            | Request.GetSession(_, session) when
                request.current
                && problem.code = ProblemCode.NotFound
                && (next.conversations.TryFind request.target |> Option.bind _.session) = Some session
                ->
                ClientManagementReplies.removeSessions session next
            | Request.Group(_, operation) -> ClientGroups.fail problemId operation problem.text next, []
            | Request.Message message ->
                let waiting =
                    if message.target.IsSelector then
                        next.conversations[request.target].queued
                    else
                        []

                let affectedIds = message.id :: (waiting |> List.map _.message.id)

                let next =
                    change
                        request.target
                        (ConversationState.updateTimeline (
                            ConversationTimeline.remove (
                                affectedIds |> List.map (fun id -> "pending:" + id) |> Set.ofList
                            )
                        ))
                        next

                let next = change request.target (fun view -> { view with queued = [] }) next

                let next =
                    (next,
                     {
                         message = message
                         origin = request.messageOrigin
                     }
                     :: waiting
                     |> List.rev)
                    ||> List.fold (fun current queued ->
                        match queued.origin with
                        | MessageOrigin.Composer -> recover queued.message.id AdmissionState.Refused current
                        | MessageOrigin.Shell _ ->
                            shellDelivery request.target queued.origin ItemState.NotShared current)

                next, []
            | Request.Settings(_, SettingsRequest.Capabilities query) ->
                match capabilityRequestView request problemId query initialState with
                | Some view ->
                    change
                        request.target
                        (fun conversation ->
                            { conversation with
                                capabilities =
                                    Some
                                        { view with
                                            status = CapabilityStatus.Failed
                                            notice = Some problem.text
                                        }
                            })
                        next,
                    []
                | None -> next, []
            | Request.ReadHistory(_,
                                  {
                                      session = session
                                      view = HistoryReadView.Conversation query
                                  }) when
                request.operation = ClientOperation.History
                && problem.code = ProblemCode.Refused
                && (query.cursor.IsSome || query.after.IsSome)
                && currentHistory request.target problemId request.request initialState
                ->
                { resetSessionHistory request.target next with
                    records = next.records.Remove session
                }
                |> requestHistory
                    false
                    request.target
                    None
                    { ConversationQuery.empty with
                        pageSize = 32
                    }
            | _ when
                request.operation = ClientOperation.History
                && (match request.request with
                    | Request.ReadHistory(_,
                                          {
                                              view = HistoryReadView.Conversation _
                                          }) -> true
                    | _ -> false)
                ->
                let next =
                    change
                        request.target
                        (fun view ->
                            match view.historyRequest with
                            | Some(current, around) when current = problemId && view.reveal = around ->
                                { view with reveal = None }
                            | _ -> view)
                        next

                finishHistory request.target problemId next
            | _ -> next, []
        | None, None ->
            let target = problem.session |> Option.map (fun session -> keyFor session next)
            let owner = FeedbackOwner.Server problem.session

            { next with
                feedback =
                    ClientFeedback.report
                        owner
                        (string<int64>(next.feedback.sequence + 1L))
                        target
                        problem.text
                        next.feedback
            },
            []
        | _ -> next, []

    let private receivedSettings id (settings: SettingsSnapshot) (state: ClientSnapshot) =
        match state.pending.TryFind id with
        | None -> state, []
        | Some pending ->
            let next =
                { state with
                    pending = state.pending.Remove id
                }

            let settings =
                match pending.context, pending.request, settings.project with
                | RequestContext.Configuration, _, _ -> settings
                | _,
                  Request.Settings(_, (SettingsRequest.Get None | SettingsRequest.Update _ | SettingsRequest.Reload)),
                  None ->
                    { settings with
                        project = state.conversationDefaults |> Option.bind _.project
                    }
                | _ -> settings

            let configured state =
                { state with
                    conversationDefaults = Some settings
                }

            let inheritDefaults state (view: ConversationState) =
                if view.session.IsSome then
                    view
                else
                    let provider, model, effort = draftDefaults state (view.Workdir(state.sessions))

                    view
                    |> ConversationState.providerChoice (view.providerChoice.withDefault provider)
                    |> ConversationState.modelChoice (view.modelChoice.withDefault model)
                    |> ConversationState.effortChoice (view.effortChoice.withDefault effort)

            let refreshCredentials next =
                let next = next |> invalidateModelCapabilities settings

                if
                    pending.target = next.selected
                    && pending.request = Request.Settings(id, credentialSettingsRequest next)
                then
                    let next = configured next
                    change pending.target (inheritDefaults next) next
                else
                    next

            if not pending.current then
                next, []
            elif pending.context = RequestContext.Configuration then
                let projectMatches =
                    settings.project
                    |> Option.forall (fun project ->
                        state.conversations.TryFind pending.target
                        |> Option.exists (fun view -> (view.Workdir(state.sessions)) = project.workdir))

                if not (currentDefaults pending state) || not projectMatches then
                    next, []
                else
                    let next = invalidateModelCapabilities settings next

                    let configured = configured next
                    let next = change pending.target (inheritDefaults configured) configured

                    { next with
                        feedback =
                            if
                                modelUnconfigured next
                                && pending.target = next.selected
                                && next.feedback.transient.IsNone
                            then
                                ClientFeedback.attention ClientFeedback.unconfiguredModelHint next.feedback
                            else
                                next.feedback
                    },
                    []
            elif
                (match pending.request with
                 | Request.Settings(_, (SettingsRequest.Update _ | SettingsRequest.Reload)) -> true
                 | _ -> false)
            then
                let reload = pending.request = Request.Settings(id, SettingsRequest.Reload)

                let notice =
                    match settings.notices with
                    | Some notices when not notices.IsEmpty -> PanelNotice.Attention(String.concat " " notices)
                    | _ when reload -> PanelNotice.Info "Reloaded MCP servers and Skills."
                    | _ -> PanelNotice.Info ClientFeedback.defaultsSavedNotice

                let retired, remaining =
                    next.pending
                    |> Map.partition (fun _ pending ->
                        match pending.context with
                        | RequestContext.SettingsRead _
                        | RequestContext.CredentialSettingsRead
                        | RequestContext.VerifyChatGptProvider _ -> true
                        | _ -> false)

                let feedback =
                    (ClientFeedback.resolve (requestOwner pending) next.feedback, next.conversations)
                    ||> Map.fold (fun feedback target _ ->
                        (feedback, [ PanelKind.Settings; PanelKind.ModelPicker ])
                        ||> List.fold (fun feedback panel ->
                            ClientFeedback.resolve (ClientRequests.settingsReadOwner target panel) feedback))

                let feedback =
                    match pending.request with
                    | Request.Settings(_, SettingsRequest.Update(_, sections)) ->
                        (feedback, List.choose DefaultSaveSection.ofConfiguration sections)
                        ||> List.fold (fun feedback section ->
                            ClientFeedback.resolve (FeedbackOwner.ChatDefaultSave section) feedback)
                    | _ -> feedback

                let next = invalidateModelCapabilities settings next

                let next =
                    PanelRouter.mapConfiguration
                        (fun panel ->
                            { panel with
                                request =
                                    panel.request
                                    |> Option.filter (fun request ->
                                        request <> id && not (retired.ContainsKey request))
                                notice = Some notice
                            })
                        next

                let configured = configured next

                let conversations =
                    configured.conversations |> Map.map (fun _ -> inheritDefaults configured)

                let saved =
                    { configured with
                        conversations = conversations
                        pending = remaining
                        feedback =
                            match notice with
                            | PanelNotice.Attention warning -> ClientFeedback.attention warning feedback
                            | PanelNotice.Info message when reload -> ClientFeedback.progress message feedback
                            | PanelNotice.Info _ when
                                configured.panel
                                |> Option.exists (fun panel ->
                                    panel.name = PanelKind.Settings || panel.name = PanelKind.SettingsDetail)
                                ->
                                feedback
                            | PanelNotice.Info message -> ClientFeedback.confirm message feedback
                    }

                match pending.context with
                | RequestContext.DetailSettingsSave(DetailSaveDestination.ChatGptSignIn name) when
                    state.connected
                    && state.panel |> Option.exists (PanelRouter.matchesRequest pending id)
                    ->
                    openChatGptCredentials name settings saved
                | RequestContext.DetailSettingsSave(DetailSaveDestination.Collection selection) ->
                    let matches = PanelRouter.matchesRequest pending id

                    let selectRow (panel: ClientPanel) =
                        match selection, panel.state with
                        | Some row, PanelPage.SettingsDetail { detail = SettingsDetail.Collection _ } when
                            panel.owner = pending.target
                            ->
                            PanelRouter.selectRow PanelMsg.ConfigDetail row panel
                        | _ -> panel

                    if state.panel |> Option.exists matches then
                        let closed, effects = closePanel saved
                        PanelRouter.update selectRow closed, effects
                    else
                        match state.coveredPanels |> List.tryFind (fst >> matches) with
                        | Some(panel, _) -> PanelRouter.dismissCovered panel.scope selectRow saved, []
                        | None -> saved, []
                | _ -> saved, []
            elif pending.context = RequestContext.CredentialSettingsRead then
                refreshCredentials next |> PanelRouter.complete pending id, []
            elif not (PanelRouter.exists (PanelRouter.matchesRequest pending id) state) then
                next, []
            else
                match pending.context with
                | RequestContext.VerifyChatGptProvider name ->
                    let detail = SettingsDetail.Provider(Some name)

                    let registrationChanged (panel: ClientPanel) =
                        let versionChanged =
                            match panel.state with
                            | PanelPage.SettingsDetail form -> form.baseVersion <> Some settings.version
                            | _ -> true

                        versionChanged
                        || providerDefinition state.conversationDefaults name
                           <> providerDefinition (Some settings) name
                        || ConfigForms.savedChatGpt detail settings (DetailForms.read panel) <> Some name

                    let refreshForm panel =
                        if registrationChanged panel then
                            let fields =
                                ConfigForms.seedValues detail (Some settings) next.conversations[pending.target].setup

                            { panel with
                                state =
                                    PanelPage.SettingsDetail(ConfigDetailModel.Create(detail, Some settings.version))
                                request = None
                                notice =
                                    Some(
                                        PanelNotice.Attention
                                            "Provider settings changed. Review the current registration before signing in."
                                    )
                            }
                            |> DetailForms.seedValues fields
                        else
                            ClientPanel.withRequest None panel

                    let refreshed = PanelRouter.reply pending id refreshForm (refreshCredentials next)

                    match state.panel with
                    | Some panel when
                        state.connected
                        && PanelRouter.matchesRequest pending id panel
                        && not (registrationChanged panel)
                        ->
                        openChatGptCredentials name settings refreshed
                    | _ -> refreshed, []
                | _ ->
                    let next =
                        match pending.context with
                        | RequestContext.SettingsRead _ when next.settingsPanelRead <> Some id -> next
                        | _ -> invalidateModelCapabilities settings next |> configured

                    PanelRouter.reply
                        pending
                        id
                        (fun panel ->
                            { panel with
                                request = None
                                notice = None
                            })
                        next,
                    []

    let private updateRecords session update (state: ClientSnapshot) =
        { state with
            records =
                state.records
                |> Map.change session (fun current -> Some(update (defaultArg current SessionRecords.empty)))
        }

    /// Removes the rows of messages that left the path, such as a branch a rewind abandoned while this client
    /// was away. A row belongs to the message its record names; a call key names its assistant message.
    let private hideAbandoned target (gone: Set<string>) (state: ClientSnapshot) =
        if gone.IsEmpty then
            state
        else
            let ids =
                state.conversations.TryFind target
                |> Option.map (fun view ->
                    view.items
                    |> Map.filter (fun _ item ->
                        item.record
                        |> Option.exists (fun record -> gone.Contains(record.value.Split('/', 2)[0])))
                    |> Map.keys
                    |> Set.ofSeq)
                |> Option.defaultValue Set.empty

            if ids.IsEmpty then
                state
            else
                change target (ConversationState.updateTimeline (ConversationTimeline.remove ids)) state

    /// A live update can settle older call rows. Other rows only change when their own record changes
    /// or becomes visible again after the timeline has been reconciled.
    let private presentRecords session updatedMessage (previous: SessionRecords option) (state: ClientSnapshot) =
        let records = state.records[session]
        let target = keyFor session state
        let abandoned = SessionRecords.abandoned records

        let restored =
            match previous with
            | Some prior when not (obj.ReferenceEquals(prior.timeline, records.timeline)) ->
                Set.difference (SessionRecords.abandoned prior) abandoned
            | _ -> Set.empty

        let includeRecord (message: MessageSnapshot) =
            updatedMessage = Some message.id || restored.Contains message.id

        let next =
            state |> addEntries target (SessionRecords.itemsMatching includeRecord records)

        match previous with
        | Some prior when obj.ReferenceEquals(prior.timeline, records.timeline) -> next
        | _ -> hideAbandoned target abandoned next

    let private mergeConversationHistory target session catchingUp (pages: ConversationPage list) state =
        let before =
            state.records.TryFind session |> Option.defaultValue SessionRecords.empty

        let arrival = List.rev pages
        let tasks = List.collect (fun (page: ConversationPage) -> page.tasks) arrival

        let messages pages =
            List.collect (fun (page: ConversationPage) -> page.messages) pages

        let appended =
            if catchingUp then
                SessionRecords.tryAppendHistory (messages pages) tasks before
            else
                None

        match appended with
        | Some(after, entries) -> state |> updateRecords session (fun _ -> after) |> mergeHistory target entries
        | None ->
            let records =
                before
                |> SessionRecords.addMessages (messages arrival)
                |> SessionRecords.addTasks tasks

            state
            |> updateRecords session (fun _ -> records)
            |> mergeHistory target (SessionRecords.items records)
            |> hideAbandoned target (SessionRecords.abandoned records)

    let private receivedHistory id (reply: HistoryReply) (state: ClientSnapshot) =
        match state.pending.TryFind id with
        | None -> state, []
        | Some pending ->
            let next =
                { state with
                    pending = state.pending.Remove id
                }

            match reply with
            | HistoryReply.RequestPreview _ -> next, []
            | HistoryReply.Context breakdown ->
                PanelRouter.reply
                    pending
                    id
                    (fun panel ->
                        { panel with
                            request = None
                            notice = None
                            state = PanelPage.Context(Some breakdown)
                        })
                    next,
                []
            | HistoryReply.InputDraft draft ->
                let version =
                    next.interaction.editors.TryFind(EditorKey.composer pending.target false)
                    |> Option.map (fun editor -> editor.Version, editor.Text)
                    |> Option.defaultValue (0L, "")

                match pending.context, pending.request with
                | RequestContext.PrepareRewind(editorVersion, text),
                  Request.ReadHistory(_,
                                      {
                                          session = session
                                          view = HistoryReadView.InputDraft input
                                      }) when
                    (editorVersion, text) = version
                    && pending.current
                    && next.active = ActiveSurface.Session pending.target
                    && (conversation next).session = Some session
                    && (next.panel
                        |> Option.exists (fun panel ->
                            PanelRouter.matchesRequest pending id panel
                            && (match panel.state with
                                | PanelPage.Rewind local -> rewindSelection local next = Some draft.input
                                | PanelPage.Item local ->
                                    ClientConversations.tryItem local.inspection.itemId (conversation next)
                                    |> Option.bind _.record
                                    |> Option.exists (fun record -> record.value = draft.input)
                                | _ -> false)))
                    && input.value = draft.input
                    ->
                    let controlId, next = requestId next

                    sendBackground
                        pending.target
                        pending.panelScope
                        (RequestContext.RestorePrompt draft)
                        (Request.Control(controlId, ControlRequest.Rewind(session, draft.input)))
                        next
                | _ -> PanelRouter.complete pending id next, []
            | HistoryReply.RecordText slice ->
                match pending.recordRead with
                | Some read -> ClientReads.textReceived pending id read slice next
                | None ->
                    { next with
                        feedback = requestFeedback pending id "Record response has no matching reader." next
                    },
                    []
            | HistoryReply.Conversation _ when
                pending.operation = ClientOperation.History
                && not (currentHistory pending.target id pending.request next)
                ->
                next, []
            | HistoryReply.Conversation records ->
                match pending.operation, pending.request with
                | ClientOperation.History,
                  Request.ReadHistory(_,
                                      {
                                          session = session
                                          view = HistoryReadView.Conversation query
                                      }) ->
                    let freshCursor = records.cursor
                    let catchingUp = query.after.IsSome
                    let completeWindow = not catchingUp || freshCursor.IsNone
                    let target = pending.target

                    let pages =
                        match pending.context with
                        | RequestContext.ConversationCatchUp previous -> records :: previous
                        | _ -> [ records ]

                    // The host sends newer pages first. Keep at most 32 frames before publishing a batch.
                    let publish =
                        completeWindow
                        || pages.Length >= 32
                        || next.conversations[target].desiredHistoryTarget.IsSome

                    let next =
                        if publish then
                            mergeConversationHistory target session catchingUp pages next
                        else
                            next

                    let next =
                        change
                            target
                            (fun view ->
                                { view with
                                    cursor =
                                        if catchingUp then
                                            view.cursor
                                        elif query.cursor.IsSome || not view.historyLoaded then
                                            freshCursor
                                        else
                                            view.cursor |> Option.orElse freshCursor
                                    historyLoaded = true
                                    historyThrough =
                                        if
                                            completeWindow
                                            && query.around.IsNone
                                            && (query.cursor.IsNone || catchingUp)
                                        then
                                            records.snapshot |> Option.orElse view.historyThrough
                                        else
                                            view.historyThrough
                                    historyRepair =
                                        match query.after with
                                        | Some after when publish ->
                                            freshCursor
                                            |> Option.map (fun cursor -> { after = after; cursor = Some cursor })
                                        | _ -> view.historyRepair
                                })
                            next

                    let next, effects = finishHistory target id next

                    if not effects.IsEmpty then
                        next, effects
                    elif catchingUp && freshCursor.IsSome then
                        let updated, effects =
                            requestHistory
                                false
                                target
                                next.conversations[target].reveal
                                { query with cursor = freshCursor }
                                next

                        let updated =
                            match updated.conversations[target].historyRequest with
                            | Some(id, _) when not publish ->
                                { updated with
                                    pending =
                                        updated.pending
                                        |> Map.change
                                            id
                                            (Option.map (fun pending ->
                                                { pending with
                                                    context = RequestContext.ConversationCatchUp pages
                                                }))
                                }
                            | _ -> updated

                        updated, effects
                    else
                        loadRewindHistory target next
                | ClientOperation.History, _ ->
                    { next with
                        feedback = requestFeedback pending id "History response has no conversation request." next
                    }
                    |> finishHistory pending.target id
                | _ ->
                    let data: HistoryPage =
                        {
                            snapshot = records.snapshot
                            entries = RecordProjection.items records.messages records.tasks
                            cursor = records.cursor
                        }

                    PanelRouter.reply
                        pending
                        id
                        (fun panel ->
                            match panel.state with
                            | PanelPage.Search local ->
                                { panel with
                                    state = PanelPage.Search { local with page = Some data }
                                    request = None
                                    notice = None
                                }
                            | _ ->
                                { panel with
                                    request = None
                                    notice = None
                                })
                        next,
                    []

    let private receivedSessions id (data: SessionPage) (state: ClientSnapshot) =
        match state.pending.TryFind id with
        | None -> state, []
        | Some pending ->
            let next =
                { state with
                    pending = state.pending.Remove id
                }

            match pending.request, pending.current with
            | Request.Sessions _, true when
                (match pending.context with
                 | RequestContext.GroupCandidates _ -> true
                 | _ -> false)
                ->
                let apply (panel: ClientPanel) =
                    match pending.context, panel.state with
                    | RequestContext.GroupCandidates append, PanelPage.GroupEditor(GroupDetail.Edit editor) ->
                        let previous = if append then editor.candidates.Entries else []

                        let candidates =
                            previous
                            @ (data.entries
                               |> List.filter (fun row ->
                                   row.snapshot.parent.IsNone
                                   && row.snapshot.group_id.IsNone
                                   && row.snapshot.state <> SessionRunState.Closed))
                            |> List.distinctBy (fun entry -> entry.snapshot.session)

                        { panel with
                            state =
                                PanelPage.GroupEditor(
                                    GroupDetail.Edit
                                        { editor with
                                            candidates = GroupCandidates.Loaded(candidates, data.cursor)
                                        }
                                )

                            request = None
                            notice = None
                        }
                    | _ -> panel

                PanelRouter.reply pending id apply next, []
            | Request.Sessions(_, query), true ->
                let owner =
                    Seq.append (Option.toList next.panel) (Seq.map fst next.coveredPanels)
                    |> Seq.tryFind (PanelRouter.matchesRequest pending id)
                    |> Option.bind _.sessions

                match owner with
                | None -> next, []
                | Some browser ->
                    let index =
                        (next.sessions, data.entries)
                        ||> List.fold (fun index row ->
                            if browser.changed.Contains row.snapshot.session then
                                index
                            else
                                index.list row)

                    PanelRouter.reply
                        pending
                        id
                        (fun panel ->
                            { ClientPanel.updateSessions (HubModel.accept query data index) panel with
                                request = None
                                notice = None
                            })
                        { next with sessions = index },
                    []
            | _ -> next, []

    let private receivedCapabilities id (data: CapabilityPage) (state: ClientSnapshot) =
        match state.pending.TryFind id with
        | Some({
                   request = Request.Settings(_, SettingsRequest.Capabilities query)
               } as pending) ->
            let next =
                PanelRouter.complete
                    pending
                    id
                    { state with
                        pending = state.pending.Remove id
                    }

            match capabilityRequestView pending id query state with
            | Some view ->
                let firstDraftPage =
                    query.session_id.IsNone && query.query = "" && query.cursor.IsNone

                let updated, feedback =
                    if
                        data.session_id <> query.session_id
                        || (not firstDraftPage && data.inherited_tools.IsSome)
                    then
                        let reason = "Tool list changed. Refresh to update."

                        { view with
                            status = CapabilityStatus.Failed
                            cursor = None
                            notice = Some reason
                        },
                        requestFeedback pending id reason next
                    else
                        let baseline =
                            if firstDraftPage then
                                data.inherited_tools
                                |> Option.map DraftToolBaseline.Inherited
                                |> Option.defaultValue DraftToolBaseline.TooLarge
                            else
                                view.baseline

                        { view with
                            entries =
                                if query.cursor.IsSome then
                                    (view.entries @ data.entries) |> List.distinctBy _.name
                                else
                                    data.entries
                            cursor = data.cursor
                            baseline = baseline
                            status = CapabilityStatus.Ready
                            notice = None
                        },
                        ClientFeedback.confirm "Tools refreshed." next.feedback

                let next =
                    change
                        pending.target
                        (fun conversation ->
                            { conversation with
                                capabilities = Some updated
                            })
                        { next with feedback = feedback }

                match pending.context with
                | RequestContext.CapabilitySearch(Some search) when
                    updated.status = CapabilityStatus.Ready
                    && (state.panel |> Option.exists (PanelRouter.matchesRequest pending id))
                    ->
                    requestCapabilities search None next
                | _ -> next, []
            | None -> next, []
        | _ -> state, []

    let private receivedRenamed id (state: ClientSnapshot) =
        match state.pending.TryFind id with
        | None -> state, []
        | Some _ ->
            let next =
                { state with
                    pending = state.pending.Remove id
                }

            { next with
                feedback = ClientFeedback.confirm "Session renamed." next.feedback
            },
            []

    let private receivedDelta session turn reasoning text (state: ClientSnapshot) =
        let target = keyFor session state
        let id = "stream:" + turn + (if reasoning then ":reasoning" else "")

        let view =
            state.conversations.TryFind target |> Option.defaultValue (fresh state.workdir)

        let textContent =
            view.items.TryFind id
            |> Option.map _.textContent
            |> Option.defaultValue (ClientText.ofString "")
            |> ClientText.append text

        let entry =
            { item
                  id
                  (if reasoning then ItemKind.Reasoning else ItemKind.Assistant)
                  (if reasoning then "Reasoning" else "Agent")
                  ""
                  ClientItemSource.Local
                  ItemState.Streaming with
                textContent = textContent
                turn = Some turn
            }

        if
            view.items.TryFind id
            |> Option.exists (fun item -> item.source <> ClientItemSource.Local || item.state <> ItemState.Streaming)
        then
            state, []
        else
            add target entry state, []

    /// Ends the provisional step, marking unfinished text interrupted if the host supplied a problem.
    let private settleStep session problem (state: ClientSnapshot) =
        match state.records.TryFind session |> Option.map _.step with
        | None
        | Some ModelStep.Inactive -> state
        | Some(ModelStep.Streaming after) ->
            let next =
                updateRecords
                    session
                    (fun records ->
                        { records with
                            step = ModelStep.Inactive
                        })
                    state

            match problem with
            | None -> next
            | Some reason ->
                let turn = RecordProjection.turnAfter session after

                change
                    (keyFor session state)
                    (fun view ->
                        { view with
                            timeline =
                                view.timeline
                                |> ConversationTimeline.map (fun item ->
                                    if item.turn = Some turn && item.state = ItemState.Streaming then
                                        { item with
                                            state = ItemState.Interrupted
                                            label =
                                                match state.turnTimings.TryFind session with
                                                | Some timing ->
                                                    $"✕ interrupted after {((state.nowMs - timing.startedMs) / 1000L)}s"
                                                | None -> "✕ interrupted · " + reason
                                        }
                                    else
                                        item)
                        })
                    next

    let private receivedMessage (message: MessageSnapshot) (state: ClientSnapshot) =
        let state =
            match message.body with
            | MessageContent.Assistant _
            | MessageContent.Result _ ->
                { state with
                    turnTimings =
                        state.turnTimings
                        |> Map.change
                            message.session
                            (Option.map (fun timing ->
                                { timing with
                                    stepStartedMs = state.nowMs
                                }))
                }
            | _ -> state

        let previous = state.records.TryFind message.session

        let records, appended =
            SessionRecords.addLiveMessage message (defaultArg previous SessionRecords.empty)

        let next = updateRecords message.session (fun _ -> records) state

        let next =
            match message.body with
            | MessageContent.Assistant _ -> settleStep message.session None next
            | MessageContent.Summary _ ->
                let settled =
                    settleStep message.session None next |> settleCompaction message.session

                if settled.active = ActiveSurface.Session(keyFor message.session settled) then
                    { settled with
                        feedback = ClientFeedback.confirm "Context compacted." settled.feedback
                    }
                else
                    settled
            | MessageContent.Notice preview ->
                let settled = settleStep message.session (Some preview.text) next

                if preview.text.StartsWith("Compaction ", System.StringComparison.OrdinalIgnoreCase) then
                    settleCompaction message.session settled
                else
                    settled
            | MessageContent.Input _
            | MessageContent.Result _ -> next

        let next =
            if appended then
                let target = keyFor message.session next

                let entries =
                    SessionRecords.liveMessageItems message (defaultArg previous SessionRecords.empty) records

                addEntries target entries next
            else
                presentRecords message.session (Some message.id) previous next

        let target = keyFor message.session next

        // The selected conversation reads its history once, so later synchronization knows where it stands.
        if
            next.active = ActiveSurface.Session target
            && next.connected
            && next.conversations.TryFind target
               |> Option.exists (fun view -> not view.historyLoaded && view.historyRequest.IsNone)
        then
            history false target None None next
        else
            next, []

    let private receivedTask (task: TaskSnapshot) (state: ClientSnapshot) =
        let previous =
            state.records.TryFind task.session |> Option.defaultValue SessionRecords.empty

        let records = SessionRecords.addTasks [ task ] previous

        if obj.ReferenceEquals(records, previous) then
            state, []
        else
            let next = updateRecords task.session (fun _ -> records) state
            let target = keyFor task.session next
            addEntries target (SessionRecords.liveTaskItems task previous records) next, []

    let private receivedStepDelta session (after: string option) reasoning text (state: ClientSnapshot) =
        let records = defaultArg (state.records.TryFind session) SessionRecords.empty

        let turn = RecordProjection.turnAfter session after
        let next, effects = receivedDelta session turn reasoning text state

        if records.step <> ModelStep.Inactive || obj.ReferenceEquals(next, state) then
            next, effects
        else
            updateRecords
                session
                (fun records ->
                    { records with
                        step = ModelStep.Streaming after
                    })
                next,
            effects

    let updateNotification notification (state: ClientSnapshot) =
        match notification with
        | ServerFrame.Reply(HostReply.Btw(id, session, answer)) ->
            match state.pending.TryFind id with
            | Some({ request = Request.Btw(_, target, _) } as pending) when target = session ->
                PanelRouter.acceptBtw
                    pending
                    id
                    answer
                    { state with
                        pending = state.pending.Remove id
                    },
                []
            | _ -> state, []
        | ServerFrame.Reply(HostReply.GroupPreset(id, reply)) -> ClientManagementReplies.groupPresetReply id reply state
        | ServerFrame.Reply(HostReply.Profile(id, reply)) -> ClientManagementReplies.profileReply id reply state
        | ServerFrame.Reply(HostReply.HostStatus(id, status)) -> ClientManagementReplies.hostStatus id status state
        | ServerFrame.Reply(HostReply.Worktree(id, reply)) -> ClientManagementReplies.worktreeReply id reply state
        | ServerFrame.Reply(HostReply.Deleted(id, session, count)) ->
            ClientManagementReplies.deleted id session count state
        | ServerFrame.Reply(HostReply.Group _)
        | ServerFrame.Event(HostEvent.GroupUpdated _)
        | ServerFrame.Event(HostEvent.GroupDeleted _)
        | ServerFrame.Event(HostEvent.GroupMessage _)
        | ServerFrame.Event(HostEvent.GroupDelta _) -> ClientGroups.receive notification state
        | ServerFrame.Reply(HostReply.Subscribed(id, _)) ->
            { state with
                pending = state.pending.Remove id
            },
            []
        | ServerFrame.Event HostEvent.Stopping
        | ServerFrame.Reply(HostReply.Quitting _) ->
            { state with
                feedback = ClientFeedback.progress "Shutting down…" state.feedback
            },
            []
        | ServerFrame.Event(HostEvent.Host host) when state.hostInstance |> Option.exists ((<>) host.instance) ->
            state, []
        | ServerFrame.Event(HostEvent.Host host) -> { state with host = Some host }, []
        | ServerFrame.Reply(HostReply.SessionDetail(id, detail)) ->
            match state.pending.TryFind id with
            | None -> state, []
            | Some pending ->
                let next =
                    { state with
                        pending = state.pending.Remove id
                    }

                let selected =
                    next.conversations.TryFind pending.target
                    |> Option.bind _.session
                    |> Option.defaultValue pending.target

                match pending.request with
                | Request.GetSession(_, requested) when pending.current && selected = requested ->
                    match interveningLiveDetail pending next with
                    | Some(instance, revision) when instance = detail.instance && revision >= detail.revision ->
                        next, []
                    | _ -> receivedSession false detail next
                | _ -> next, []
        | ServerFrame.Event(HostEvent.SummaryUpdated entry) ->
            let id = entry.snapshot.session

            let referenced = state.sessions.entries.ContainsKey id

            let next =
                if referenced then
                    { state with
                        sessions = state.sessions.list entry
                    }
                else
                    state

            PanelRouter.map
                (fun panel ->
                    ClientPanel.updateSessions
                        (HubModel.updateSummary (referenced && panel.request.IsSome) entry)
                        panel)
                next,
            []
        | ServerFrame.Event(HostEvent.SessionRemoved session) -> ClientManagementReplies.removeSessions session state
        | ServerFrame.Event(HostEvent.Session snapshot) when staleSession snapshot state ->
            match state.sessions.detail snapshot.session with
            | Some newer when state.hostInstance = Some snapshot.instance ->
                { state with
                    sessions = state.sessions.observe DetailSource.Live newer
                },
                []
            | _ -> state, []
        | ServerFrame.Event(HostEvent.Session snapshot) ->
            let next, effects = applySession true snapshot state

            let next =
                match snapshot.state with
                | SessionRunState.Idle
                | SessionRunState.Closed when next.hostInstance = Some snapshot.instance ->
                    settleCompaction snapshot.session next
                | _ -> next

            // An idle or closed Session can retire live work even when a settling notification was missed.
            let next =
                match snapshot.state, next.records.TryFind snapshot.session with
                | (SessionRunState.Idle | SessionRunState.Closed), Some records when not records.liveTasks.IsEmpty ->
                    updateRecords snapshot.session (fun records -> { records with liveTasks = Set.empty }) next
                | _ -> next

            let next, refresh =
                if
                    (conversation next).session = Some snapshot.session
                    && (state.sessions.detail snapshot.session
                        |> Option.forall (fun prior ->
                            prior.head <> snapshot.head
                            || prior.context <> snapshot.context
                            || prior.tokens_charged <> snapshot.tokens_charged
                            || prior.binding <> snapshot.binding))
                then
                    requestContext next
                else
                    next, []

            // A step that stops without a stored turn, such as an interrupted request, ends here.
            let next =
                if snapshot.stepping then
                    next
                else
                    settleStep snapshot.session (Some "Stopped.") next

            Tools.afterSessionChanged state (next, effects @ refresh)
        | ServerFrame.Reply(HostReply.Accepted(_, id, session, input, sequence)) ->
            receivedAccepted id session input sequence state
            |> Tools.afterSessionChanged state
        | ServerFrame.Problem problem ->
            match problem.id |> Option.bind state.pending.TryFind with
            | Some pending when
                problem.code = ProblemCode.NotFound
                && (interveningLiveDetail pending state).IsSome
                ->
                { state with
                    pending = state.pending.Remove(Request.id pending.request)
                },
                []
            | Some {
                       request = Request.Settings(id, SettingsRequest.AvailableModels provider)
                   } ->
                receiveAvailableModels
                    id
                    (Option.map (fun (name: ProviderName) -> name.value) provider)
                    (Error problem.text)
                    state
            | Some {
                       request = Request.Control(_, ControlRequest.Compact(session, _))
                   } -> receivedProblem problem (settleCompaction session state)
            | _ ->
                let next =
                    match problem.session with
                    | Some session when problem.id.IsNone -> settleCompaction session state
                    | _ -> state

                receivedProblem problem next
        | ServerFrame.Event(HostEvent.StartupNotice(_, _, text)) when text = SettingsSnapshot.noModelNotice -> state, []
        | ServerFrame.Event(HostEvent.StartupNotice(instance, index, text)) ->
            { state with
                feedback =
                    ClientFeedback.report (FeedbackOwner.StartupNotice(instance, index)) text None text state.feedback
            },
            []
        | ServerFrame.Reply(HostReply.Settings(id, settings)) -> receivedSettings id settings state
        | ServerFrame.Reply(HostReply.AvailableModels(id, reply)) ->
            receiveAvailableModels id reply.provider (Ok reply.models) state
        | ServerFrame.Reply(HostReply.History(id, _, reply)) -> receivedHistory id reply state
        | ServerFrame.Reply(HostReply.Sessions(id, data)) ->
            receivedSessions id data state |> Tools.afterSessionChanged state
        | ServerFrame.Reply(HostReply.Capabilities(id, data)) -> receivedCapabilities id data state
        | ServerFrame.Event(HostEvent.ToolCatalogChanged) -> invalidateCapabilities state |> Tools.initialize false
        | ServerFrame.Reply(HostReply.Renamed(id, _)) -> receivedRenamed id state
        | ServerFrame.Event(HostEvent.Message message) -> receivedMessage message state
        | ServerFrame.Event(HostEvent.Task task) -> receivedTask task state
        | ServerFrame.Event(HostEvent.Delta(session, after, reasoning, text)) ->
            receivedStepDelta session after reasoning text state
        | ServerFrame.Event(HostEvent.TurnFinished _) -> state, []

    let invalidReply id reason (state: ClientSnapshot) =
        let owner = state.pending[id]

        let next, effects =
            match owner.request with
            | Request.Message _
            | Request.Group(_, GroupRequest.Post _) ->
                { state with
                    pending = state.pending.Add(id, { owner with unconfirmed = true })
                    feedback = requestFeedback owner id reason state
                },
                []
            | _ ->
                let problem =
                    {
                        owner = ProblemOwner.Request id
                        code = ProblemCode.InvalidRequest
                        text = reason
                    }

                updateNotification (ServerFrame.Problem problem) state

        { next with
            feedback = ClientFeedback.attention reason next.feedback
        },
        effects
