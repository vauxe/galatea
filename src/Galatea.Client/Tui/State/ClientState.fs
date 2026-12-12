namespace Galatea.Tui

open Galatea.Core
open System
open System.IO
open Galatea.App.Common
open Galatea.Protocol
open Galatea.Terminal

module internal ClientState =
    open ClientConversations
    open ClientRequests
    open ClientSnapshot

    let withFeedback change (state: ClientSnapshot) =
        { state with
            feedback = change state.feedback
        }

    let confirm text =
        withFeedback (ClientFeedback.confirm text)

    let progress text =
        withFeedback (ClientFeedback.progress text)

    let attention text =
        withFeedback (ClientFeedback.attention text)

    let validationFailed action text (state: ClientSnapshot) : ClientSnapshot * ClientEffect list =
        { state with
            feedback = localFeedback action text state
        },
        []

    /// Count both deferred creation messages and sent messages awaiting admission.
    /// Accepted messages waiting for a model reply do not consume this capacity.
    let messageAdmissionLimit = 128

    let hasPendingMetadata target (state: ClientSnapshot) =
        state.pending
        |> Map.exists (fun _ pending ->
            pending.current
            && pending.operation = ClientOperation.SessionMetadata
            && Option.forall ((=) pending.target) target)

    let hasPendingCancel target (state: ClientSnapshot) =
        state.pending
        |> Map.exists (fun _ pending ->
            pending.target = target
            && match pending.request with
               | Request.Control(_, ControlRequest.Cancel _) -> true
               | _ -> false)

    let admissionUnknown id (state: ClientSnapshot) =
        state.pending.TryFind id
        |> Option.exists (fun pending ->
            match pending.request with
            | Request.Message _
            | Request.Group(_, GroupRequest.Post _) -> pending.unconfirmed
            | _ -> false)

    let unconfirmedText (state: ClientSnapshot) id (pending: PendingRequest) =
        match state.active, pending.request with
        | ActiveSurface.Session target, Request.Message message when
            pending.target = target && admissionUnknown id state
            ->
            Some message.text
        | ActiveSurface.Group active, Request.Group(_, GroupRequest.Post(group, text, _)) when
            active = group && admissionUnknown id state
            ->
            Some text
        | _ -> None

    let metadataFailure target (state: ClientSnapshot) =
        state.feedback.conditions.TryFind(operationOwner target ClientOperation.SessionMetadata)
        |> Option.map _.text

    let private localAction =
        function
        | ClientAction.Group _
        | ClientAction.GroupContinue -> Some ClientOperation.GroupManagement
        | ClientAction.PostGroupNote -> Some ClientOperation.GroupPost
        | ClientAction.AnswerQuestion _
        | ClientAction.SubmitQuestionAnswer _ -> Some ClientOperation.Answer
        | ClientAction.RenameSession -> Some ClientOperation.Rename
        | ClientAction.CopyLatest
        | ClientAction.CopyItem _
        | ClientAction.CopySelection _
        | ClientAction.Copy _ -> Some ClientOperation.Copy
        | ClientAction.AddDirectory _ -> Some ClientOperation.ExtraDirectories
        | ClientAction.CyclePermissionMode
        | ClientAction.TogglePlanMode -> Some ClientOperation.Binding
        | ClientAction.StopAgent
        | ClientAction.CompactContext _
        | ClientAction.ForkConversation
        | ClientAction.ForkBeforePrompt _
        | ClientAction.CloseSession
        | ClientAction.RewindPrompt _ -> Some ClientOperation.Control
        | ClientAction.RetryPending _ -> Some ClientOperation.Retry
        | ClientAction.RestoreRecovered _
        | ClientAction.CopyRecovered _ -> Some ClientOperation.Recovery
        | _ -> None

    let resolveLocal operation (state: ClientSnapshot) =
        withFeedback (ClientFeedback.resolve (localOwner state.active.target operation)) state

    let resolveOperation operation (state: ClientSnapshot) =
        let feedback =
            (state.feedback, state.feedback.conditions)
            ||> Map.fold (fun current owner _ ->
                match owner with
                | FeedbackOwner.Local(_, op) when op = operation -> ClientFeedback.resolve owner current
                | _ -> current)

        { state with feedback = feedback }

    let noticeDetails (state: ClientSnapshot) = ClientFeedback.details state.feedback

    let pageText field fallback (state: ClientSnapshot) =
        state.panel
        |> Option.map (fun panel -> ClientEditors.pageText panel field fallback)
        |> Option.defaultValue fallback

    let create workdir selector =
        {
            active = ActiveSurface.Session selector
            windowFocused = true
            nowMs = 0L
            turnTimings = Map.empty
            director = DirectorSignals.empty
            lastSession = selector
            groupReturn = None
            groupDirectory = Map.empty
            groupList = GroupListState.Idle None
            sessionSubscription = None
            groupSubscription = GroupSubscription.Inactive
            requestPrefix = Guid.NewGuid().ToString("N")
            requestSequence = 0L
            panelSequence = 0L
            customThemes = Map.empty
            themeDiagnostics = []
            workdir = workdir
            conversations = Map.ofList [ selector, fresh workdir ]
            presentationUpdates = Set.singleton selector
            host = None
            sessions = SessionIndex.Empty
            records = Map.empty
            pending = Map.empty
            drafts = Map.empty
            metadataRefresh = []
            compactingSessions = Set.empty
            pendingCopy = None
            externalEditorAvailable = false
            defaultChatGptAuthPath = ""
            availableModels = Map.empty
            conversationDefaults = None
            projectDefaults = None
            companionPacks = []
            terminalGraphics = None
            preferences = ClientPreferences.defaults
            preferencesPending = None
            setupLaunch = SetupLaunch.Manual
            starterDismissed = false
            panelStack = PanelStack.empty
            interaction = TerminalInteractionState.empty
            connection = ConnectionState.Connected
            feedback = ClientFeedback.empty
        }

    let projectResolution (state: ClientSnapshot) workdir =
        match state.projectDefaults with
        | Some(directory, result) when directory = workdir -> Some result
        | _ -> None

    let projectDefaults state workdir =
        match projectResolution state workdir with
        | Some(Ok project) -> project
        | _ -> None

    let currentDefaults (pending: PendingRequest) state =
        pending.current
        && match pending.request with
           | Request.Settings(_, SettingsRequest.Get workdir) ->
               workdir
               |> Option.forall (fun directory ->
                   state.conversations.TryFind pending.target
                   |> Option.exists (fun view -> view.session.IsNone && (view.Workdir(state.sessions)) = directory))
           | _ -> false

    let projectDefaultsRead (pending: PendingRequest) state =
        match pending.context, pending.request with
        | (RequestContext.Configuration | RequestContext.CredentialSettingsRead | RequestContext.VerifyChatGptProvider _),
          Request.Settings(_, SettingsRequest.Get(Some workdir)) when currentDefaults pending state -> Some workdir
        | _ -> None

    let readingProjectDefaults (state: ClientSnapshot) workdir =
        state.pending
        |> Map.exists (fun _ pending -> projectDefaultsRead pending state = Some workdir)

    let draftDefaults state workdir =
        match projectResolution state workdir with
        | Some(Ok(Some project)) -> Some project.provider, Some project.model, project.reasoning_effort
        | Some(Error()) -> None, None, None
        | None when readingProjectDefaults state workdir -> None, None, None
        | _ ->
            match state.conversationDefaults |> Option.bind _.saved with
            | Some provider -> Some provider.provider, Some provider.model, provider.reasoning_effort
            | None -> None, None, None

    let conversationBinding (state: ClientSnapshot) (view: ConversationState) =
        match view.binding with
        | Conversation.Draft draft ->
            let provider, model, effort = draftDefaults state draft.workdir

            Option.orElse provider draft.setup.provider,
            Option.orElse model draft.setup.model,
            Change.apply effort draft.setup.reasoning_effort
        | Conversation.Bound session ->
            match state.sessions.detail session with
            | Some snapshot -> snapshot.binding.provider, Some snapshot.binding.model, snapshot.binding.reasoning_effort
            | None -> None, None, None

    let conversation (state: ClientSnapshot) =
        ClientConversations.current state.selected state

    let switchSurface active groupReturn focusIntent (state: ClientSnapshot) =
        let lastSession =
            match active with
            | ActiveSurface.Session key -> key
            | ActiveSurface.Group _ -> state.lastSession

        { state with
            active = active
            lastSession = lastSession
            groupReturn = groupReturn
            interaction =
                { state.interaction with
                    focusIntent = focusIntent
                }
        }
        |> PanelRouter.showConversation

    let awaitingProjectDefaults state =
        let view = conversation state

        view.session.IsNone
        && readingProjectDefaults state (view.Workdir(state.sessions))

    let configurationReadyForSetup (state: ClientSnapshot) =
        state.connected
        && state.conversationDefaults.IsSome
        && match state.active, (conversation state).binding with
           | ActiveSurface.Group _, _
           | _, Conversation.Bound _ -> true
           | _, Conversation.Draft draft ->
               not (readingProjectDefaults state draft.workdir)
               && (match projectResolution state draft.workdir with
                   | Some(Ok _) -> true
                   | _ -> false)

    let modelUnconfigured (state: ClientSnapshot) =
        let view = conversation state
        let provider, model, _ = conversationBinding state view

        state.connected
        && not (awaitingProjectDefaults state)
        && (state.conversationDefaults
            |> Option.exists (fun settings ->
                view.session.IsNone
                && (model.IsNone || provider.IsNone)
                && settings.saved.IsNone
                && (match projectResolution state (view.Workdir(state.sessions)) with
                    | None
                    | Some(Ok None) -> true
                    | _ -> false)))

    let savingPreferences (state: ClientSnapshot) =
        progress "Saving preferences…" state, []

    let choiceTarget (state: ClientSnapshot) =
        match state.panel, state.coveredPanels with
        | Some {
                   state = PanelPage.ChoicePicker {
                                                      destination = ChoiceDestination.ThemeShortcut
                                                  }
               },
          _ -> Some FormField.Theme
        | Some {
                   state = PanelPage.ChoicePicker {
                                                      destination = ChoiceDestination.Settings(scope, field)
                                                  }
                   owner = owner
               },
          ({
               state = PanelPage.Settings _
               scope = parentScope
               owner = parent
           },
           _) :: _ when scope = parentScope && owner = parent && owner = state.selected -> Some field
        | _ -> None

    let displayedTheme (state: ClientSnapshot) =
        match state.panel, choiceTarget state with
        | Some {
                   state = PanelPage.ChoicePicker picker
               },
          Some FormField.Theme -> picker.selected |> Option.bind (ClientTheme.parse >> Result.toOption)
        | _ -> None
        |> Option.orElseWith (fun () -> state.preferencesPending |> Option.map _.preferences.theme)
        |> Option.defaultValue state.preferences.theme

    let backdropDim (state: ClientSnapshot) =
        state.preferencesPending
        |> Option.map _.backdropDim
        |> Option.defaultValue state.preferences.backdropDim

    let permissionMode settings (state: ClientSnapshot) =
        let defaults = settings |> Option.orElse state.conversationDefaults
        let view = conversation state

        let current =
            view.session
            |> Option.bind state.sessions.detail
            |> Option.map _.binding.permission_mode
            |> Option.orElse view.setup.permission_mode
            |> Option.orElse view.profileDefaults.permissionMode

        current
        |> Option.orElseWith (fun () -> defaults |> Option.bind _.config.permissions |> Option.bind _.mode)
        |> Option.defaultValue PermissionMode.Default

    let escalation settings (state: ClientSnapshot) =
        let defaults = settings |> Option.orElse state.conversationDefaults
        let view = conversation state

        view.session
        |> Option.bind state.sessions.detail
        |> Option.map _.binding.escalation
        |> Option.orElse view.setup.escalation
        |> Option.orElse view.profileDefaults.escalation
        |> Option.orElseWith (fun () -> defaults |> Option.bind _.config.permissions |> Option.bind _.escalation)
        |> Option.defaultValue EscalationPolicy.Auto

    let desiredSubscription state =
        match state.active with
        | ActiveSurface.Session key ->
            match (conversation state).session with
            | Some id ->
                match (state.sessions.entry id).observation with
                | SessionObservation.Cached _ -> None
                | _ -> Some id
            | None -> Some key |> Option.filter (String.IsNullOrWhiteSpace >> not)
        | ActiveSurface.Group _ -> None

    let desiredGroupSubscription (state: ClientSnapshot) =
        match state.panel with
        | Some {
                   state = PanelPage.GroupEditor(GroupDetail.Loading group)
               } -> Some group
        | _ ->
            match state.active with
            | ActiveSurface.Session _ -> state.groupReturn |> Option.map _.groupId
            | ActiveSurface.Group cid -> Some cid

    let prepareSubscriptions (state: ClientSnapshot) =
        if not state.connected then
            state, []
        else
            let session =
                desiredSubscription state
                |> Option.map (fun target ->
                    if (conversation state).session.IsSome then
                        SessionSubscription.Session target
                    else
                        SessionSubscription.Selector target)

            let group = desiredGroupSubscription state

            let state, sessionRequest =
                if session = state.sessionSubscription then
                    state, []
                else
                    let id, next = requestId state

                    let request =
                        match session with
                        | Some(SessionSubscription.Session session) -> Request.SubscribeSession(id, session)
                        | Some(SessionSubscription.Selector selector) -> Request.Subscribe(id, Some selector)
                        | None -> Request.Subscribe(id, None)

                    registerSubscription
                        request
                        { next with
                            sessionSubscription = session
                        },
                    [ request ]

            if group = state.groupSubscription.target then
                state, sessionRequest
            else
                let id, next = requestId state
                let request = Request.Group(id, GroupRequest.Subscribe group)

                let next =
                    { next with
                        groupSubscription =
                            group
                            |> Option.map GroupSubscription.Requested
                            |> Option.defaultValue GroupSubscription.Inactive
                    }

                registerSubscription request next, sessionRequest @ [ request ]

    let groupQuestions (state: ClientSnapshot) =
        state.activeGroup
        |> Option.map (fun view ->
            view.snapshot.members
            |> List.choose (fun member_ ->
                match member_.state, member_.question with
                | Some SessionRunState.Waiting, Some question when member_.turn_active = Some true ->
                    Some(member_.session_id, member_.handle, question)
                | _ -> None))
        |> Option.defaultValue []

    let runningGroupMembers (view: GroupView) =
        view.snapshot.members
        |> List.filter (fun m -> m.turn_active = Some true && m.state = Some SessionRunState.Running)
        |> List.length

    let shellMode state =
        match state.active with
        | ActiveSurface.Session _ -> (conversation state).shellMode
        | ActiveSurface.Group _ -> false

    let canSubmitInput (state: ClientSnapshot) =
        state.panel.IsNone
        && state.interaction.omniPalette.IsNone
        && not (state.interaction.shortcutsOpen)

    let composerClear state =
        canSubmitInput state && state.interaction.reference.IsNone

    let gitBranch state =
        let view = conversation state

        match view.gitBranchCache with
        | Some cache when cache.directory = (view.Workdir(state.sessions)) && cache.session = view.session ->
            cache.branch
        | _ -> None

    let selectedSession state =
        match (conversation state).session with
        | Some id -> state.sessions.detail id
        | None -> state.sessions.details |> Seq.tryFind (fun s -> s.selector = state.selected)

    let allowedTools (session: SessionDetail) (state: ClientSnapshot) =
        state.pending
        |> Map.toSeq
        |> Seq.choose (fun (id, pending) ->
            match pending.request with
            | Request.Control(_, ControlRequest.Bind(target, { tools = Some tools })) when target = session.session ->
                // The request ID ends with the client's increasing decimal sequence.
                Some((id.Length, id), tools)
            | _ -> None)
        |> Seq.sortByDescending fst
        |> Seq.tryHead
        |> Option.map snd
        |> Option.defaultValue session.binding.tools

    let activeModelBinding state =
        conversationBinding state (conversation state)

    let modelPickerBinding (state: ClientSnapshot) =
        let view = conversation state
        let provider, model, effort = conversationBinding state view

        let provider =
            if view.session.IsSome && model.IsSome then
                provider
                |> Option.orElseWith (fun () ->
                    state.conversationDefaults |> Option.bind _.saved |> Option.map _.provider)
            else
                provider

        provider, model, effort

    let modelNavigationHint (state: ClientSnapshot) =
        let saved = state.conversationDefaults |> Option.bind _.saved
        let provider, model, _ = activeModelBinding state

        provider |> Option.orElseWith (fun () -> saved |> Option.map _.provider),
        model |> Option.orElseWith (fun () -> saved |> Option.map _.model)

    let providerDefinition settings name =
        settings
        |> Option.bind (fun (snapshot: SettingsSnapshot) -> snapshot.config.providers)
        |> Option.bind (Map.tryFind name)

    let cacheModels settings name models (state: ClientSnapshot) =
        match providerDefinition settings name with
        | Some dto ->
            { state with
                availableModels =
                    state.availableModels.Add(
                        Some name,
                        {
                            definition = Some dto
                            state = AvailableModelState.Ready models
                        }
                    )
            }
        | None -> state

    let invalidateModelCapabilities (settings: SettingsSnapshot) (state: ClientSnapshot) =
        let sameRevision =
            state.conversationDefaults
            |> Option.exists (fun prior -> prior.version = settings.version)

        let retired, available =
            state.availableModels
            |> Map.partition (fun provider entry ->
                (provider
                 |> Option.exists (fun name -> entry.definition <> providerDefinition (Some settings) name))
                || (match entry.state with
                    | AvailableModelState.Loading _ -> not sameRevision
                    | _ -> false))

        let pending =
            (state.pending, retired)
            ||> Map.fold (fun pending _ entry ->
                match entry.state with
                | AvailableModelState.Loading(id, _) -> pending.Remove id
                | _ -> pending)

        { state with
            availableModels = available
            pending = pending
        }
        |> PanelRouter.map (ClientPanel.reconcileModelPicker settings)

    let private settingsBindingChanged (settings: SettingsSnapshot) (state: ClientSnapshot) =
        state.conversationDefaults
        |> Option.forall (fun previous ->
            previous.config.providers <> settings.config.providers
            || previous.config.model <> settings.config.model)

    let applySettings (settings: SettingsSnapshot) (state: ClientSnapshot) =
        { invalidateModelCapabilities settings state with
            conversationDefaults = Some { settings with project = None }
            projectDefaults =
                match state.projectDefaults with
                | Some(_, (Ok(Some _) | Error())) when settingsBindingChanged settings state -> None
                | _ -> state.projectDefaults
        }

    let availableModel name dto slug (state: ClientSnapshot) =
        state.availableModels.TryFind(Some name)
        |> Option.filter (fun entry -> entry.definition = Some dto)
        |> Option.bind (fun entry -> entry.state.models)
        |> Option.bind (List.tryFind (fun model -> model.slug = slug))

    let reasoningSupport settings provider model state =
        match provider, model with
        | Some name, Some slug ->
            match providerDefinition settings name with
            | Some dto -> ModelReasoning.forModel (availableModel name dto slug state) dto.kind dto.base_url slug
            | None -> ReasoningSupport.Unknown
        | _ -> ReasoningSupport.Unknown

    let pickerEffort (local: ModelPickerModel) provider model (state: ClientSnapshot) =
        let activeProvider, activeModel, activeEffort = modelPickerBinding state
        let activeEffort = Option.filter ModelReasoning.isEffort activeEffort
        let support = reasoningSupport state.conversationDefaults provider model state
        let chosen = local.effort |> Option.orElse activeEffort

        let retained =
            activeEffort
            |> Option.filter (fun _ -> provider = activeProvider && model = activeModel)

        support, AvailableModels.reconcileEffort support chosen retained

    let pickerHighlight local (state: ClientSnapshot) =
        let provider, model, _ = modelPickerBinding state
        ModelPickerModel.highlighted state.conversationDefaults provider model local

    let activeCalls session (state: ClientSnapshot) =
        match state.records.TryFind session with
        | None -> []
        | Some records ->
            [
                match records.step with
                | ModelStep.Streaming after ->
                    yield
                        RecordProjection.modelCall
                            session
                            (RecordProjection.turnAfter session after)
                            (records.position + 1L)
                            CallRunState.Running
                | ModelStep.Inactive -> ()

                for id in records.liveTasks do
                    yield SessionRecords.call records records.tasks[id]
            ]

    let call session reference state =
        activeCalls session state
        |> List.tryFind (fun call -> call.reference = reference)
        |> Option.orElseWith (fun () ->
            state.records.TryFind session
            |> Option.bind (fun records ->
                let task =
                    match reference with
                    | CallRef.Task id -> records.tasks.TryFind id |> Option.map (SessionRecords.call records)
                    | CallRef.Call _ ->
                        records.tasks
                        |> Map.values
                        |> Seq.filter (fun task -> task.state.settled)
                        |> Seq.map (SessionRecords.call records)
                        |> Seq.tryFind (fun call -> call.reference = reference)

                task
                |> Option.orElseWith (fun () ->
                    reference.callId
                    |> Option.bind (fun id ->
                        SessionRecords.chain records
                        |> List.tryPick (fun message ->
                            if
                                (match message.body with
                                 | MessageContent.Assistant _
                                 | MessageContent.Summary _ -> true
                                 | _ -> false)
                                && RecordProjection.turnAfter session message.parent = id
                            then
                                Some(RecordProjection.modelCall session id message.sequence CallRunState.Settled)
                            else
                                None)))))

    let runningCalls (snapshot: SessionDetail) (state: ClientSnapshot) =
        match state.records.TryFind snapshot.session with
        | Some records ->
            records.liveTasks
            |> Seq.sumBy (fun id ->
                if records.tasks[id].state = TaskRunState.Running then
                    1
                else
                    0)
        | None -> 0

    let blockedCalls session state =
        activeCalls session state |> List.filter _.awaitingApproval

    let budgetOwner (snapshot: SessionDetail) (state: ClientSnapshot) =
        if snapshot.root = snapshot.session then
            Some snapshot
        else
            state.sessions.detail snapshot.root

    /// Whether the host's head for a Session is a message this client has not read.
    let missingHead (snapshot: SessionDetail) (state: ClientSnapshot) =
        snapshot.head
        |> Option.exists (fun head ->
            state.records.TryFind snapshot.session
            |> Option.forall (fun records -> not (records.messages.ContainsKey head)))

    /// Whether the head moved back to a message this client holds, abandoning the messages that followed it: a
    /// rewind. A head that a held message follows is behind the path; sequences cannot tell, because queued input
    /// joins the path with its earlier arrival sequence.
    let headRewound (snapshot: SessionDetail) (state: ClientSnapshot) =
        match snapshot.head, state.records.TryFind snapshot.session with
        | Some head, Some records ->
            records.messages.ContainsKey head
            && records.messages
               |> Map.exists (fun _ message -> not message.queued && message.parent = Some head)
        | None, Some records -> records.messages |> Map.exists (fun _ message -> not message.queued)
        | _ -> false

    let pendingRewind (state: ClientSnapshot) =
        state.pending
        |> Map.toSeq
        |> Seq.tryPick (fun (_, pending) ->
            match pending.request, pending.context with
            | Request.Control(_, ControlRequest.Rewind _), RequestContext.RestorePrompt draft when
                pending.target = state.selected
                ->
                Some(pending, draft)
            | _ -> None)

    let pendingFork session (state: ClientSnapshot) =
        state.pending
        |> Map.toSeq
        |> Seq.tryPick (fun (_, pending) ->
            match pending.request with
            | Request.Control(_, ControlRequest.Fork(source, _, _)) when source = session -> Some pending
            | _ -> None)

    let rewindBusy (state: ClientSnapshot) =
        (pendingRewind state).IsSome
        || state.pending
           |> Map.exists (fun _ pending ->
               pending.current
               && pending.target = state.selected
               && match pending.request, pending.context with
                  | Request.ReadHistory(_, { view = HistoryReadView.InputDraft _ }), RequestContext.PrepareRewind _ ->
                      true
                  | _ -> false)

    let filteredProfiles panel (names: string list) =
        let query = (ClientEditors.pageText panel FormField.ProfileFilter "").Trim()

        names
        |> List.filter (fun name -> name.Contains(query, StringComparison.OrdinalIgnoreCase))

    let rewindCandidates (state: ClientSnapshot) =
        let view = conversation state

        view.timeline.Ordered
        |> List.filter (fun item -> item.kind = ItemKind.User && item.record.IsSome && item.startsTurn = Some true)

    let rewindPrompts (state: ClientSnapshot) =
        rewindCandidates state
        |> List.choose (fun item -> item.record |> Option.map (fun record -> record.value, item))

    let rewindSelection (local: RewindState) state =
        match rewindPrompts state with
        | [] -> local.selectedPrompt
        | prompts -> RewindState.resolve prompts local |> Option.map fst

    let rewindTarget (state: ClientSnapshot) =
        state.panel
        |> Option.bind (fun panel ->
            match panel.state.meta.transcriptOverlay with
            | TranscriptOverlay.GhostAfter id -> Some id
            | _ -> None)

    let syncRewindPreview (state: ClientSnapshot) =
        PanelRouter.update
            (fun panel ->
                match panel.state with
                | PanelPage.Rewind local when panel.owner = state.selected ->
                    let selected = rewindSelection local state

                    let input =
                        match pendingRewind state with
                        | Some(_, draft) -> Some draft.input
                        | None -> selected

                    let target =
                        rewindPrompts state
                        |> List.tryPick (fun (prompt, item) -> if Some prompt = input then Some item.id else None)

                    if target = local.targetItemId && selected = local.selectedPrompt then
                        panel
                    else
                        { panel with
                            state =
                                PanelPage.Rewind
                                    { local with
                                        selectedPrompt = selected
                                        targetItemId = target
                                    }
                        }
                | _ -> panel)
            state

    let canBacktrack (state: ClientSnapshot) =
        let view = conversation state

        let editor =
            state.interaction.editors.TryFind(EditorKey.composer state.selected false)

        state.activeGroup.IsNone
        && state.connected
        && view.session.IsSome
        && not view.shellMode
        && view.attachments.IsEmpty
        && editor |> Option.forall (fun editor -> editor.Length = 0)
        && not (hasPendingCancel state.selected state)
        && selectedSession state
           |> Option.exists (fun session -> not session.stepping && session.state <> SessionRunState.Closed)

    let composerKey (state: ClientSnapshot) =
        match state.active with
        | ActiveSurface.Session key -> EditorKey.composer key (conversation state).shellMode
        | ActiveSurface.Group cid -> EditorKey.GroupMessage cid

    let composerEditor (state: ClientSnapshot) =
        state.interaction.editor (composerKey state)

    let messageDraftRevision target (state: ClientSnapshot) =
        state.interaction.editors.TryFind(EditorKey.composer target false)
        |> Option.map (fun editor -> editor.Version, editor.Text)
        |> Option.defaultValue (0L, "")

    let composerFocused (state: ClientSnapshot) =
        let origin = state.focusOrigin

        origin.region = FocusRegion.Composer
        && (origin.key.IsNone || origin.composerControl = Some ComposerControl.Editor)

    let executionActive (state: ClientSnapshot) =
        let view = conversation state

        match state.activeGroup with
        | Some group -> runningGroupMembers group > 0
        | None when view.shellMode -> view.shellRunning.IsSome || view.shellPending
        | None ->
            hasPendingCancel state.selected state
            || selectedSession state |> Option.exists (fun session -> session.stepping)

    let omniPaletteVisible (state: ClientSnapshot) = state.interaction.omniPalette.IsSome

    let userApprovalCall questionId (state: ClientSnapshot) =
        (conversation state).session
        |> Option.bind (fun session -> blockedCalls session state |> List.tryFind (fun call -> call.call = questionId))

    let answerEditorKey session question (state: ClientSnapshot) =
        match state.active with
        | ActiveSurface.Group group -> EditorKey.GroupAnswer(group, session, question)
        | ActiveSurface.Session key -> EditorKey.PrivateAnswer(key, session, question)

    let pendingAnswers (state: ClientSnapshot) =
        state.pending
        |> Map.toList
        |> List.choose (fun (id, pending) ->
            match pending.request with
            | Request.AnswerPayload(session, question, text) ->
                match pending.context, state.active with
                | RequestContext.GroupAnswer cid, ActiveSurface.Group current when cid = current ->
                    Some(id, session, question, text)
                | RequestContext.GroupAnswer _, _ -> None
                | _, ActiveSurface.Session key when key = pending.target -> Some(id, session, question, text)
                | _ -> None
            | _ -> None)

    let hasQuestions state =
        match state.active with
        | ActiveSurface.Group _ -> not (groupQuestions state).IsEmpty || not (pendingAnswers state).IsEmpty
        | ActiveSurface.Session _ ->
            (selectedSession state |> Option.bind _.question |> Option.isSome)
            || not (pendingAnswers state).IsEmpty

    let controlRequest create state =
        let target =
            (conversation state).session
            |> Option.defaultWith (fun () -> SessionTarget.ofSelector state.selected)

        create target

    let refreshGitBranch state =
        match state.conversations.TryFind state.selected with
        | None -> state, []
        | Some view ->
            if
                String.IsNullOrWhiteSpace(view.Workdir(state.sessions))
                || not (Path.IsPathFullyQualified(view.Workdir(state.sessions)))
            then
                state, []
            elif
                view.gitBranchRequest
                |> Option.exists (fun request ->
                    request.directory = (view.Workdir(state.sessions))
                    && request.session = view.session)
            then
                state, []
            else
                let id, next = requestId state

                change
                    state.selected
                    (fun view ->
                        { view with
                            gitBranchRequest =
                                Some
                                    {
                                        id = id
                                        directory = (view.Workdir(state.sessions))
                                        session = view.session
                                    }
                        })
                    next,
                [
                    ClientEffect.ReadGitBranch(state.selected, id, (view.Workdir(state.sessions)))
                ]

    let liveRevision session (state: ClientSnapshot) =
        if state.sessions.live session then
            state.sessions.detail session
            |> Option.map (fun detail -> detail.instance, detail.revision)
        else
            None

    let requestSessionMetadata initiatedByUser target session state =
        let id, next = requestId state

        let request = Request.GetSession(id, session)
        let context = RequestContext.SessionMetadata(liveRevision session state)

        if initiatedByUser then
            sendAs target None context request next
        else
            sendBackground target None context request next

    let sendRequest panelScope context request (state: ClientSnapshot) =
        let next, effects = sendAs state.selected panelScope context request state

        if effects.IsEmpty then
            next, effects
        else
            let next =
                match request with
                | Request.Sessions _ when panelScope.IsSome ->
                    PanelRouter.update (ClientPanel.updateSessions HubModel.beginQuery) next
                | Request.Settings(_, SettingsRequest.Update _) ->
                    PanelRouter.mapConfiguration (fun panel -> { panel with notice = None }) next
                | _ -> next

            next, effects

    let sendPanelRequest context request (state: ClientSnapshot) =
        sendRequest (state.panel |> Option.map _.scope) context request state

    let submitPanelRequest create (state: ClientSnapshot) =
        if state.connected then
            let id, next = requestId state
            sendPanelRequest RequestContext.Default (create id) next
        else
            PanelRouter.attention "Reconnect to send." state

    let requestGroupCandidates cursor state =
        let id, next = requestId state

        let query =
            { SessionsQuery.empty with
                cursor = cursor
            }

        sendPanelRequest (RequestContext.GroupCandidates cursor.IsSome) (Request.Sessions(id, query)) next

    let initializePanel (panel: ClientPanel) (state: ClientSnapshot) =
        match panel.state with
        | PanelPage.ProfileDetail { mode = ProfileDetail.Loading name } when
            (PanelRouter.activeRequest state panel).IsNone && state.connected
            ->
            let id, next = requestId state

            sendPanelRequest
                RequestContext.Default
                (Request.Profile(id, ProfileRequest.Get(ProfileName.create name)))
                next
        | PanelPage.GroupEditor(GroupDetail.Edit {
                                                     selection = Some GroupEditorSelection.ExistingSessions
                                                     candidates = GroupCandidates.Unloaded
                                                 }) when
            (PanelRouter.activeRequest state panel).IsNone && state.connected
            ->
            requestGroupCandidates None state
        | PanelPage.Status _ when state.connected ->
            let id, next = requestId state
            sendPanelRequest RequestContext.Default (Request.HostStatus(id, None, None)) next
        | _ -> state, []

    let listProfiles (state: ClientSnapshot) =
        if state.connected then
            let id, next = requestId state
            sendPanelRequest RequestContext.Default (Request.Profile(id, ProfileRequest.List)) next
        else
            PanelRouter.attention "Reconnect to load profiles." state

    let requestContext (state: ClientSnapshot) =
        match state.panel, (conversation state).session with
        | Some { state = PanelPage.Context _ }, Some session when state.connected && state.activeGroup.IsNone ->
            let id, next = requestId state

            sendPanelRequest
                RequestContext.Default
                (Request.ReadHistory(
                    id,
                    {
                        session = session
                        view = HistoryReadView.Context
                    }
                ))
                next
        | _ -> state, []

    let panelMultilineFields settings (panel: ClientPanel) =
        let fields =
            match panel.state with
            | PanelPage.SettingsDetail { detail = detail } ->
                ConfigForms.fieldsFor settings (DetailForms.read panel) detail
                |> List.filter (fun field -> ConfigForms.visible detail (DetailForms.read panel) field.id)
            | PanelPage.ProfileDetail { mode = ProfileDetail.New } -> DetailForms.profileFields true
            | PanelPage.ProfileDetail { mode = ProfileDetail.Edit _ } -> DetailForms.profileFields false
            | _ -> []

        match panel.state with
        | PanelPage.GroupEditor(GroupDetail.Edit {
                                                     selection = Some(GroupEditorSelection.Inline index)
                                                 }) ->
            [ FormField.Group(GroupField.Member(index, GroupMemberField.RolePrompt)) ]
        | _ ->
            fields
            |> List.choose (fun field ->
                if field.input = DetailInput.Multiline then
                    Some(FormField.Detail field.id)
                else
                    None)

    let externalEditorReason (state: ClientSnapshot) =
        if state.interaction.exiting then
            Some "Exiting; cannot open external editor."
        elif state.interaction.reference.IsSome then
            Some "Close the reference tray first."
        elif
            state.panel
            |> Option.exists (panelMultilineFields state.conversationDefaults >> List.isEmpty)
        then
            Some "Close the current panel first."
        else
            None

    let projectMemoryWorkspace (state: ClientSnapshot) =
        let workspace =
            match state.active, (conversation state).binding with
            | ActiveSurface.Group _, _ -> Error "Open a root Session to edit project memory."
            | ActiveSurface.Session _, Conversation.Draft draft when draft.setup.worktree = Some true ->
                Error "Send the first message before editing project memory for this worktree."
            | ActiveSurface.Session _, Conversation.Draft draft ->
                Ok(draft.workdir, ProjectMemoryWorkspace.Draft draft.workdir)
            | ActiveSurface.Session _, Conversation.Bound id ->
                match state.sessions.detail id with
                | Some session when session.parent.IsSome || session.root <> session.session ->
                    Error "Open a root Session to edit project memory."
                | Some {
                           workspace = WorkspaceSnapshot.Dir(path, _)
                       }
                | Some {
                           workspace = WorkspaceSnapshot.Worktree(path, _, _, _, _, _, WorkspaceAccess.ReadOnly)
                       } -> Ok(path, ProjectMemoryWorkspace.Bound path)
                | Some {
                           workspace = WorkspaceSnapshot.Worktree(_, _, root, _, _, _, WorkspaceAccess.ReadWrite)
                       } ->
                    let projectDirectory = Galatea.HostPaths.projectDirectoryFromGitCommon root
                    Ok(projectDirectory, ProjectMemoryWorkspace.Bound projectDirectory)
                | _ -> Error "Choose an existing working directory first."

        workspace
        |> Result.bind (fun (directory, key) ->
            if String.IsNullOrWhiteSpace directory || not (Path.IsPathFullyQualified directory) then
                Error "Choose an existing working directory first."
            elif not state.externalEditorAvailable then
                Error "Set $VISUAL or $EDITOR to an available editor."
            elif state.panel.IsSome then
                Error "Close the current panel first."
            else
                match externalEditorReason state with
                | Some reason -> Error reason
                | None -> Ok key)

    let rename title state =
        match (conversation state).session with
        | None -> validationFailed ClientOperation.Rename "Send a message before naming this Session." state
        | Some _ when String.IsNullOrWhiteSpace title ->
            validationFailed ClientOperation.Rename "Enter a Session title." state
        | Some _ when
            state.pending
            |> Map.exists (fun _ pending ->
                pending.target = state.selected
                && (match pending.request with
                    | Request.Rename _ -> true
                    | _ -> false))
            ->
            validationFailed ClientOperation.Rename "A rename request is already pending." state
        | Some session ->
            let id, state = requestId state

            let payload: RenameRequest = { session_id = session; title = title }

            sendAs state.selected None RequestContext.Default (Request.Rename(id, payload)) state

    let requestHistory initiatedByUser target reveal pages (query: ConversationQuery) state =
        let view = state.conversations[target]

        match view.session with
        | None -> state, []
        | Some _ when not state.connected || (historyRead target state).IsSome -> state, []
        | Some session ->
            let id, state = requestId state

            let request =
                Request.ReadHistory(
                    id,
                    {
                        session = session
                        view = HistoryReadView.Conversation query
                    }
                )

            let next =
                change
                    target
                    (fun value ->
                        { value with
                            historyRepair =
                                value.historyRepair
                                |> Option.orElseWith (fun () ->
                                    query.after
                                    |> Option.map (fun after -> { after = after; cursor = query.cursor }))
                            reveal = reveal |> Option.orElse value.reveal
                        })
                    state

            let context = RequestContext.ConversationHistory(reveal, pages)

            if initiatedByUser then
                sendAs target None context request next
            else
                sendBackground target None context request next

    /// The latest position this conversation has read, from history or from live records.
    let private knownThrough target (state: ClientSnapshot) =
        let view = state.conversations[target]

        (view.historyRepair |> Option.map _.after)
        |> Option.orElse view.historyThrough
        |> Option.orElse (
            view.session
            |> Option.bind state.records.TryFind
            |> Option.map _.position
            |> Option.filter (fun position -> position > 0L)
        )

    /// A repair can hold the host's head while older pages in its gap are still missing.
    let private behind target (state: ClientSnapshot) =
        let view = state.conversations[target]

        view.historyRepair.IsSome
        || (view.session
            |> Option.bind state.sessions.detail
            |> Option.exists (fun snapshot -> missingHead snapshot state))

    let synchronizeHistory initiatedByUser target state =
        let view = state.conversations[target]

        match knownThrough target state with
        | Some known when behind target state && (target = state.selected || view.historyLoaded) ->
            requestHistory
                initiatedByUser
                target
                None
                []
                {
                    query = None
                    around = None
                    cursor = view.historyRepair |> Option.bind _.cursor
                    after = Some known
                    pageSize = 32
                }
                state
        | _ -> state, []

    let history initiatedByUser target (cursor: string option) (around: HistoryTarget option) state =
        let current = cursor.IsNone && around.IsNone

        if current && (knownThrough target state).IsSome && behind target state then
            synchronizeHistory initiatedByUser target state
        elif current && state.conversations[target].historyLoaded && not initiatedByUser then
            // A loaded conversation that holds the host's head is current; live records keep it so. An explicit
            // reload still reads the newest page.
            state, []
        else
            requestHistory
                initiatedByUser
                target
                around
                []
                {
                    query = None
                    around = around |> Option.map _.record
                    cursor = cursor
                    after = None
                    pageSize = 32
                }
                state

    let loadRewindHistory target (state: ClientSnapshot) =
        match state.panel, state.conversations[target].cursor with
        | Some {
                   owner = owner
                   state = PanelPage.Rewind local
               },
          Some cursor when
            owner = target
            && state.active = ActiveSurface.Session target
            && local.pagesRemaining > 0
            ->
            let next, effects = history false target (Some cursor) None state

            if effects.IsEmpty then
                next, effects
            else
                PanelRouter.update
                    (fun panel ->
                        { panel with
                            state =
                                PanelPage.Rewind
                                    { local with
                                        pagesRemaining = local.pagesRemaining - 1
                                    }
                        })
                    next,
                effects
        | _ -> state, []

    let finishHistory target state =
        let wanted = state.conversations[target].desiredHistoryTarget

        let next =
            change
                target
                (fun view ->
                    { view with
                        desiredHistoryTarget = None
                    })
                state

        match wanted with
        | Some targetId -> history false target None (Some targetId) next
        | None -> next, []

    let inputHistory shell state =
        let retained =
            (conversation state).items
            |> Map.toSeq
            |> Seq.map snd
            |> Seq.choose (fun item -> item.recordPosition |> Option.map (fun position -> position, item))
            |> Seq.sortByDescending fst
            |> Seq.map snd
            |> Seq.choose (fun item ->
                if shell then
                    item.shell
                    |> Option.bind (function
                        | ShellMetadata.Running command -> Some command
                        | ShellMetadata.Completed capture -> Some capture.command
                        | ShellMetadata.Retained _ -> None)
                    |> Option.filter (String.IsNullOrWhiteSpace >> not)
                elif item.kind = ItemKind.User then
                    item.fullText.TryFind RecordField.Text
                    |> Option.orElseWith (fun () ->
                        if
                            ClientItem.needsTextRead item
                            || (item.parts
                                |> List.exists (function
                                    | HistoryPart.Text _ -> false
                                    | _ -> true))
                        then
                            None
                        else
                            Some item.text)
                else
                    None)
            |> Seq.toList

        let local = if shell then (conversation state).shellHistory else []

        local @ retained
        |> List.filter (String.IsNullOrEmpty >> not)
        |> List.distinct
        |> List.toArray

    let inputNavigation direction atTopRow atBottomRow state =
        let shell = shellMode state
        let key = composerKey state
        let editor = state.interaction.editor key

        let navigation =
            if editor.HasSelection || state.activeGroup.IsSome then
                None
            elif (direction > 0 && atTopRow) || (direction < 0 && atBottomRow) then
                match state.interaction.historyPositions.TryFind key with
                | Some(entries, index) when index >= 0 && index < entries.Length && editor.Text = entries[index] ->
                    Some(entries, index)
                | _ when direction > 0 -> Some(inputHistory shell state, -1)
                | _ -> None
            else
                None

        navigation
        |> Option.bind (fun (entries, index) ->
            if entries.Length = 0 then
                None
            else
                Some(key, entries, max -1 (min (entries.Length - 1) (index + direction))))

    let updateEditor (key: EditorKey) (change: TextEditor -> TextEditor) (state: ClientSnapshot) =
        let current = state.interaction.editor key

        let updated = change current

        if obj.ReferenceEquals(current, updated) then
            state
        else
            let textChanged = current.Text <> updated.Text

            { state with
                interaction =
                    { state.interaction with
                        editors = state.interaction.editors.Add(key, updated)
                        historyPositions =
                            if textChanged then
                                state.interaction.historyPositions.Remove key
                            else
                                state.interaction.historyPositions
                    }
            }

    let private clearGroupSubscriptionError cid (state: ClientSnapshot) =
        withFeedback (ClientFeedback.resolve (operationOwner cid ClientOperation.GroupSubscription)) state

    let prepareEvent event (state: ClientSnapshot) =
        let state =
            match event with
            | ClientEvent.Received(ServerFrame.Reply(_, HostReply.Group(GroupReply.Subscribed(Some snapshot)))) when
                desiredGroupSubscription state = Some snapshot.group_id
                ->
                clearGroupSubscriptionError snapshot.group_id state
            | ClientEvent.Received(ServerFrame.Event(HostEvent.GroupDeleted cid)) ->
                clearGroupSubscriptionError cid state
            | ClientEvent.Received(ServerFrame.Event(HostEvent.GroupMessage message)) when
                desiredGroupSubscription state = Some message.group_id
                ->
                clearGroupSubscriptionError message.group_id state
            | ClientEvent.Received(ServerFrame.Reply(id, HostReply.Settings(_)))
            | ClientEvent.Received(ServerFrame.Reply(id, HostReply.Accepted(_, _, _, _)))
            | ClientEvent.Received(ServerFrame.Reply(id, HostReply.History(_, _)))
            | ClientEvent.Received(ServerFrame.Reply(id, HostReply.Sessions(_)))
            | ClientEvent.Received(ServerFrame.Reply(id, HostReply.Capabilities(_)))
            | ClientEvent.Received(ServerFrame.Reply(id, HostReply.Group(_)))
            | ClientEvent.Received(ServerFrame.Reply(id, HostReply.GroupPreset(_)))
            | ClientEvent.Received(ServerFrame.Reply(id, HostReply.Profile(_)))
            | ClientEvent.Received(ServerFrame.Reply(id, HostReply.HostStatus(_)))
            | ClientEvent.Received(ServerFrame.Reply(id, HostReply.Worktree(_)))
            | ClientEvent.Received(ServerFrame.Reply(id, HostReply.Deleted(_, _)))
            | ClientEvent.Received(ServerFrame.Reply(id, HostReply.Renamed(_))) ->
                match state.pending.TryFind id with
                | Some pending when pending.current ->
                    withFeedback (ClientFeedback.resolve (requestOwner pending)) state
                | _ -> state
            | ClientEvent.Act action ->
                localAction action
                |> Option.map (fun operation ->
                    let operation =
                        if operation = ClientOperation.Answer && state.activeGroup.IsSome then
                            ClientOperation.GroupAnswer
                        else
                            operation

                    resolveLocal operation state)
                |> Option.defaultValue state
            | _ -> state

        match event with
        | ClientEvent.Act ClientAction.Escape -> state
        | ClientEvent.Act _ when state.interaction.backtrackPrimed ->
            withInteraction
                (fun interaction ->
                    { interaction with
                        backtrackPrimed = false
                    })
                state
        | _ -> state

    let selectFeedback (state: ClientSnapshot) =
        let showGroup =
            state.activeGroup.IsSome
            || state.groupReturn.IsSome
            || PanelRouter.exists (fun panel -> panel.name = PanelKind.Hub || panel.name = PanelKind.GroupEditor) state

        let feedback =
            ClientFeedback.selectWhere
                (function
                | FeedbackOwner.Request(cid, ClientOperation.GroupSubscription, _) ->
                    showGroup || not ((state.groupView cid).IsSome)
                | FeedbackOwner.Local(_, operation)
                | FeedbackOwner.Request(_, operation, _) -> showGroup || not operation.isGroup
                | _ -> true)
                state.active.target
                state.feedback

        { state with feedback = feedback }

    let querySettings panelScope context request (state: ClientSnapshot) =
        let id, next =
            state
            |> resolveLocal (ClientOperation.Settings(SettingsRequest.operation request))
            |> requestId

        sendRequest panelScope context (Request.Settings(id, request)) next

    let readSettings (state: ClientSnapshot) =
        if not state.connected || (PanelRouter.settingsRead state).IsSome then
            state, []
        else
            state
            |> PanelRouter.mapSettingsReaders (fun panel -> { panel with notice = None })
            |> querySettings None RequestContext.SettingsRead (SettingsRequest.Get None)

    let credentialSettingsRequest state =
        SettingsRequest.Get(Some(((conversation state).Workdir(state.sessions))))

    let availableModelsTarget (panel: ClientPanel) (state: ClientSnapshot) =
        match panel.state with
        | PanelPage.ModelPicker picker ->
            let provider, model = modelNavigationHint state
            ModelPickerModel.discoveryProvider state.conversationDefaults provider model picker
        | _ -> None

    let availableModelsState provider (state: ClientSnapshot) =
        state.availableModels.TryFind provider |> Option.map _.state

    let pickerModels (state: ClientSnapshot) (picker: ModelPickerModel) =
        let activeProvider, activeModel, _ = modelPickerBinding state
        let settings = state.conversationDefaults
        let query = picker.filter.Text.Trim()

        [
            for name in SettingFields.providerChoices settings do
                let provider = Some name

                let rows =
                    match availableModelsState provider state |> Option.bind _.models with
                    | Some listed ->
                        [
                            for slug, name in AvailableModels.candidates listed [] |> AvailableModels.matching query do
                                slug, (name, if name = slug then None else Some slug)
                            for slug in Option.toList activeModel do
                                if
                                    provider = activeProvider
                                    && ModelRegistry.matches query slug slug
                                    && not (listed |> List.exists (fun item -> item.slug = slug))
                                then
                                    slug, (slug, Some "bound, outside account list")
                        ]
                    | _ ->
                        AvailableModels.candidates [] (SettingFields.modelChoicesFor provider settings)
                        |> AvailableModels.matching query
                        |> List.map (fun (slug, name) -> slug, (name, None))

                if query = "" || not rows.IsEmpty then
                    yield provider, rows
        ]

    let private loadAvailableModels provider (state: ClientSnapshot) =
        match ProviderName.tryOption provider, state.availableModels.TryFind provider with
        | Error _, _
        | _,
          Some {
                   state = AvailableModelState.Loading _
               } -> state, []
        | Ok configured, known ->
            let id, next = requestId state

            let cache =
                state.availableModels.Add(
                    provider,
                    {
                        definition = provider |> Option.bind (providerDefinition state.conversationDefaults)
                        state = AvailableModelState.Loading(id, known |> Option.bind (fun entry -> entry.state.models))
                    }
                )

            let next = { next with availableModels = cache }

            sendBackground
                next.selected
                None
                RequestContext.Default
                (Request.Settings(id, SettingsRequest.AvailableModels configured))
                next

    let refreshAvailableModels (state: ClientSnapshot) =
        match state.panel |> Option.bind (fun panel -> availableModelsTarget panel state) with
        | Some provider when state.connected -> loadAvailableModels provider state
        | _ -> state, []

    let syncAvailableModels (prior: ClientSnapshot) (state: ClientSnapshot) =
        match state.panel with
        | Some({ state = PanelPage.ModelPicker picker } as panel) ->
            let selected =
                if String.IsNullOrWhiteSpace picker.filter.Text then
                    picker
                else
                    let keys =
                        pickerModels state picker
                        |> List.collect (fun (provider, rows) ->
                            rows |> List.map (fun (slug, _) -> ModelSelection.Model(provider, slug)))

                    match keys with
                    | first :: _ when not (picker.selected |> Option.exists (fun key -> List.contains key keys)) ->
                        { picker with selected = Some first }
                    | _ -> picker

            let reconciled =
                if selected.effort.IsNone then
                    selected
                else
                    let provider, model = pickerHighlight selected state

                    match pickerEffort selected provider model state with
                    | ReasoningSupport.Supported _, effort when effort <> selected.effort ->
                        { selected with effort = effort }
                    | _ -> selected

            let next =
                if obj.ReferenceEquals(picker, reconciled) then
                    state
                else
                    PanelRouter.update
                        (fun panel ->
                            { panel with
                                state = PanelPage.ModelPicker reconciled
                            })
                        state

            match next.panel |> Option.bind (fun panel -> availableModelsTarget panel next) with
            | Some provider when next.connected ->
                match availableModelsState provider next with
                | None -> loadAvailableModels provider next
                | Some(AvailableModelState.Failed _ | AvailableModelState.Ready []) when
                    not (PanelRouter.exists (fun old -> old.scope = panel.scope) prior)
                    ->
                    loadAvailableModels provider next
                | _ -> next, []
            | _ -> next, []
        | _ -> state, []

    let receiveAvailableModels id provider outcome (state: ClientSnapshot) =
        match takePending id state, state.availableModels.TryFind provider with
        | Some({
                   request = Request.Settings(_, SettingsRequest.AvailableModels requested)
               },
               next),
          Some({
                   state = AvailableModelState.Loading(loading, previous)
               } as entry) when
            loading = id
            && Option.map (fun (name: ProviderName) -> name.value) requested = provider
            ->
            let result = AvailableModels.finish previous outcome

            let next =
                { next with
                    availableModels = next.availableModels.Add(provider, { entry with state = result })
                }

            let accept (panel: ClientPanel) =
                match panel.state with
                | PanelPage.ModelPicker model when availableModelsTarget panel state = Some provider ->
                    let activeProvider, activeModel, _ = modelPickerBinding state

                    { panel with
                        state =
                            PanelPage.ModelPicker(
                                ModelPickerModel.accept provider result activeProvider activeModel model
                            )
                    }
                | _ -> panel

            PanelRouter.map accept next, []
        | Some({
                   request = Request.Settings(_, SettingsRequest.AvailableModels _)
               },
               next),
          _ -> next, []
        | _ -> state, []

    let draftToolSelection (view: ConversationState) =
        view.setup.tools
        |> Option.orElseWith (fun () ->
            match view.capabilities |> Option.map _.baseline with
            | Some(DraftToolBaseline.Inherited tools) -> Some tools
            | _ -> None)

    let private requestCapabilityPage
        refreshBaseline
        (queryText: string)
        (cursor: string option)
        (state: ClientSnapshot)
        =
        match state.panel with
        | Some panel when state.connected && panel.name = PanelKind.Tools && panel.owner = state.selected ->
            let conversation = conversation state
            let session = conversation.session

            let previous =
                conversation.capabilities
                |> Option.filter (fun view -> view.sessionId = session)

            let baseline =
                if refreshBaseline && session.IsNone && conversation.setup.tools.IsNone then
                    DraftToolBaseline.Pending
                else
                    previous
                    |> Option.map _.baseline
                    |> Option.defaultValue DraftToolBaseline.Pending

            let query, followUp =
                if session.IsNone && baseline = DraftToolBaseline.Pending && queryText <> "" then
                    "", Some queryText
                else
                    queryText, None

            if
                cursor.IsSome
                && not (
                    previous
                    |> Option.exists (fun view ->
                        view.query = query
                        && view.cursor = cursor
                        && view.status = CapabilityStatus.Ready)
                )
            then
                validationFailed
                    (ClientOperation.Settings SettingsOperation.Capabilities)
                    "Tool list changed. Refresh to update."
                    state
            else
                let view =
                    {
                        query = query
                        entries =
                            previous
                            |> Option.filter (fun view -> view.query = query)
                            |> Option.map _.entries
                            |> Option.defaultValue []
                        cursor = cursor
                        sessionId = session
                        baseline = baseline
                        status = CapabilityStatus.Loading
                        notice = Some "Refreshing tools…"
                    }

                let next =
                    change
                        state.selected
                        (fun conversation ->
                            { conversation with
                                capabilities = Some view
                            })
                        state

                match
                    CapabilityQuery.create
                        {
                            session_id = session
                            profile = conversation.setup.profile
                            query = query
                            page_size = 30
                            cursor = cursor
                        }
                with
                | Ok request ->
                    querySettings
                        (state.panel |> Option.map _.scope)
                        (RequestContext.CapabilitySearch followUp)
                        (SettingsRequest.Capabilities request)
                        next
                | Error reason ->
                    validationFailed (ClientOperation.Settings SettingsOperation.Capabilities) reason state
        | _ -> state, []

    let requestCapabilities query cursor state =
        requestCapabilityPage false query cursor state

    let refreshCapabilities query (state: ClientSnapshot) =
        match state.panel with
        | Some { state = PanelPage.Tools _ } when not state.connected ->
            PanelRouter.attention "Reconnect to refresh tools." state
        | _ -> requestCapabilityPage true query None state

    let capabilityRequestView (pending: PendingRequest) (query: CapabilityQuery) (state: ClientSnapshot) =
        if PanelRouter.exists (PanelRouter.matchesRequest pending) state then
            state.conversations.TryFind pending.target
            |> Option.bind (fun conversation ->
                if
                    conversation.session = query.session_id
                    && conversation.setup.profile = query.profile
                then
                    conversation.capabilities
                    |> Option.filter (fun view ->
                        view.sessionId = query.session_id
                        && view.query = query.query
                        && view.cursor = query.cursor)
                else
                    None)
        else
            None

    let invalidateCapabilities (state: ClientSnapshot) =
        let pending =
            state.pending
            |> Map.filter (fun _ request ->
                match request.request with
                | Request.Settings(_, SettingsRequest.Capabilities _) -> false
                | _ -> true)

        { state with
            pending = pending
            conversations = state.conversations |> Map.map (fun _ view -> { view with capabilities = None })
        }

    let chatDefaultWarning section target text (state: ClientSnapshot) =
        let text =
            if target = state.selected then
                text
            else
                text + " (chat " + target + ")"

        let occurrence = string<int64>(state.feedback.sequence + 1L)
        withFeedback (ClientFeedback.report (FeedbackOwner.ChatDefaultSave section) occurrence None text) state

    let chatDefaultFailure section target reason state =
        chatDefaultWarning section target ("Applied to this chat; saving global default failed: " + reason) state

    let saveChatDefault target chatApplied version section (state: ClientSnapshot) =
        let appliedSection =
            if chatApplied then
                DefaultSaveSection.ofConfiguration section
            else
                None

        let failure reason =
            match appliedSection with
            | Some section -> chatDefaultFailure section target reason state, []
            | None -> validationFailed (ClientOperation.Settings SettingsOperation.Update) reason state

        if not state.connected then
            failure "Reconnect to save configuration."
        elif savingDefaults state then
            failure "A default settings save is already pending."
        else
            let owner = localOwner target (ClientOperation.Settings SettingsOperation.Update)
            let id, next = state |> withFeedback (ClientFeedback.resolve owner) |> requestId

            sendAs
                target
                None
                (appliedSection
                 |> Option.map RequestContext.ChatDefaultSave
                 |> Option.defaultValue RequestContext.Default)
                (Request.Settings(id, SettingsRequest.Update(version, [ section ])))
                next

    let queryHistoryRequest request (state: ClientSnapshot) =
        let operation = ClientOperation.ofHistory request
        let state = resolveLocal operation state

        if String.IsNullOrWhiteSpace request.session then
            validationFailed operation ("History reads require a Session.") state
        else
            let id, next = requestId state
            sendPanelRequest RequestContext.Default (Request.ReadHistory(id, request)) next

    let readHistory query state =
        queryHistoryRequest
            {
                session = (conversation state).session |> Option.defaultValue ""
                view = HistoryReadView.Conversation query
            }
            state

    let queryConfiguration initiatedByUser (state: ClientSnapshot) =
        let state = resolveLocal ClientOperation.Configuration state
        let view = conversation state

        let directory =
            if view.session.IsNone then
                Some(view.Workdir(state.sessions))
            else
                None

        let id, next = requestId state
        let send = if initiatedByUser then sendAs else sendBackground
        send next.selected None RequestContext.Configuration (Request.Settings(id, SettingsRequest.Get directory)) next

    let requestProfile context name (state: ClientSnapshot) =
        if state.connected then
            let id, next = requestId state
            sendPanelRequest context (Request.Profile(id, ProfileRequest.Get(ProfileName.create name))) next
        else
            PanelRouter.attention "Reconnect to load the profile." state

    let startProfileDraft profile mode policy workdir (state: ClientSnapshot) =
        let id, next = requestId state

        let draft =
            fresh workdir |> ConversationState.withProfile (Some profile) mode policy

        { next with
            feedback =
                { next.feedback with
                    progress = None
                    actionOwner = None
                }
            conversations = next.conversations.Add(id, draft)
            presentationUpdates = Set.add id next.presentationUpdates
        }
        |> switchSurface (ActiveSurface.Session id) None FocusIntent.Composer
        |> queryConfiguration true

    let startProfile profile workdir (state: ClientSnapshot) =
        match state.panel with
        | Some {
                   state = PanelPage.ProfileDetail {
                                                       mode = ProfileDetail.Edit(name, mode, policy)
                                                   }
               } when name = profile -> startProfileDraft profile mode policy workdir state
        | _ -> requestProfile (RequestContext.StartProfile workdir) profile state

    let compactingNotice = "Compacting context…"

    let settleCompaction session (state: ClientSnapshot) =
        if not (state.compactingSessions.Contains session) then
            state
        else
            { state with
                compactingSessions = state.compactingSessions.Remove session
                feedback =
                    if
                        (conversation state).session = Some session
                        && state.feedback.transient = Some compactingNotice
                    then
                        { state.feedback with progress = None }
                    else
                        state.feedback
            }

    let sendControlRequest panelScope control (state: ClientSnapshot) =
        let operation =
            match control with
            | ControlRequest.Budget _ -> ClientOperation.Budget
            | ControlRequest.Bind _ -> ClientOperation.Binding
            | _ -> ClientOperation.Control

        let state = resolveLocal operation state

        let existing =
            match control with
            | ControlRequest.Fork(session, _, _) -> pendingFork session state
            | _ -> None

        match existing with
        | Some pending ->
            match pending.request, control with
            | Request.Control(_, ControlRequest.Fork(_, _, original)), ControlRequest.Fork(_, _, before) when
                original = before
                ->
                sendAs pending.target pending.panelScope pending.context pending.request state
            | _ ->
                validationFailed
                    ClientOperation.Control
                    "A fork is awaiting confirmation. Use /fork before choosing another turn."
                    state
        | None ->
            let id, next = requestId state
            let request = Request.Control(id, control)

            match control with
            | ControlRequest.Compact(session, _) ->
                let sent, effects = sendAs state.selected None RequestContext.Default request next

                if effects.IsEmpty then
                    sent, effects
                else
                    { sent with
                        compactingSessions = sent.compactingSessions.Add session
                        feedback = ClientFeedback.progress compactingNotice sent.feedback
                    },
                    effects
            | _ -> sendRequest panelScope RequestContext.Default request next

    let sendControl create state =
        let request = controlRequest create state
        sendControlRequest None request state

    let private sessionCurrent session (state: ClientSnapshot) =
        state.sessions.detail session
        |> Option.exists (fun snapshot ->
            snapshot.state <> SessionRunState.Closed
            && state.hostInstance = Some snapshot.instance
            && state.sessions.confirmed session)

    let refreshSelectedSessionMetadata initiatedByUser (state: ClientSnapshot) =
        let state =
            if initiatedByUser then
                resolveLocal ClientOperation.SessionMetadata state
            else
                state

        match (conversation state).session with
        | None -> state, []
        | Some session when sessionCurrent session state -> state, []
        | Some _ when not state.connected ->
            validationFailed ClientOperation.SessionMetadata "Reconnect to load chat details." state
        | Some _ when hasPendingMetadata (Some state.selected) state -> state, []
        | Some session -> requestSessionMetadata initiatedByUser state.selected session state

    let selectSession initiatedByUser id (state: ClientSnapshot) =
        let key = keyFor id state
        let selectionChanged = key <> state.selected
        let userOwned = initiatedByUser && not selectionChanged

        let next =
            if state.conversations.ContainsKey key then
                state
            else
                let snapshot = state.sessions.detail id

                let view =
                    ((fresh (
                        snapshot
                        |> Option.bind (_.workspace >> WorkspaceSnapshot.directory)
                        |> Option.defaultValue ""
                     ))
                     |> ConversationState.bind (id))

                { state with
                    conversations = state.conversations.Add(key, view)
                    presentationUpdates = state.presentationUpdates.Add key
                }

        let surface = ActiveSurface.Session key
        let groupReturn = if state.active = surface then state.groupReturn else None

        let focusIntent =
            if selectionChanged || state.activeGroup.IsSome then
                FocusIntent.Composer
            else
                next.interaction.focusIntent

        let next =
            next
            |> withFeedback (fun feedback -> { feedback with progress = None })
            |> switchSurface surface groupReturn focusIntent

        let next, historyEffects = history userOwned key None None next

        let result, effects =
            if sessionCurrent id next then
                next, historyEffects
            else
                let loading, metadataEffects = refreshSelectedSessionMetadata userOwned next

                loading, historyEffects @ metadataEffects

        if selectionChanged then
            withFeedback (fun feedback -> { feedback with actionOwner = None }) result, effects
        else
            result, effects

    let closePanel (state: ClientSnapshot) =
        let restored =
            state.panel
            |> Option.fold (fun current panel -> PanelRouter.restoreRewindScroll panel current) state

        let next =
            if state.panel.IsSome then
                PanelRouter.pop restored
            else
                restored

        let next, effects =
            match next.panel with
            | Some panel when panel.owner <> state.selected ->
                let selected, effects = selectSession true panel.owner next

                { selected with
                    panelStack = next.panelStack
                    interaction =
                        { selected.interaction with
                            terminal = next.interaction.terminal
                            focusIntent = next.interaction.focusIntent
                            focusReturns = next.interaction.focusReturns
                        }
                }
                |> PanelRouter.restoreReaders next,
                effects
            | _ -> next, []

        match next.panel with
        | Some { state = PanelPage.Context _ } ->
            let refreshed, read = requestContext next
            refreshed, effects @ read
        | Some panel when
            PanelRouter.usesSettings panel
            && panel.notice.IsNone
            && next.conversationDefaults.IsNone
            ->
            let loaded, read = readSettings next
            loaded, effects @ read
        | Some { state = PanelPage.Tools local } when
            (conversation next).capabilities
            |> Option.forall (fun page -> page.sessionId <> (conversation next).session)
            ->
            let loaded, read = requestCapabilities (local.filter.Text.Trim()) None next
            loaded, effects @ read
        | _ -> next, effects

    let submitSetup (update: ConversationState -> ConversationState) (state: ClientSnapshot) =
        let view = conversation state

        match view.binding with
        | Conversation.Bound _ -> state, []
        | Conversation.Draft _ ->
            let updated = update view
            let setup = updated.setup

            match SessionSetup.validateDetails setup.instructions setup.profile setup.tools with
            | Ok() -> change state.selected (fun _ -> updated) state |> closePanel
            | Error reason -> PanelRouter.attention reason state

    let applyPickerSetting unavailable apply rejected (state: ClientSnapshot) =
        let parent, cleanup = closePanel state
        let next, effects = apply parent

        let refusal =
            next.feedback.actionOwner
            |> Option.bind (fun owner ->
                match next.feedback.conditions.TryFind owner with
                | Some current when parent.feedback.conditions.TryFind owner <> Some current -> Some current.text
                | _ -> None)

        match effects, refusal with
        | [], Some text -> rejected text
        | [], None when obj.ReferenceEquals(next, parent) -> rejected unavailable
        | _ -> next, cleanup @ effects

    let openChatGptCredentials name settings (state: ClientSnapshot) =
        match providerDefinition (Some settings) name with
        | Some dto when dto.kind = ProviderKind.ChatGpt ->
            let wizard, work =
                SetupWizard.manageChatGpt
                    { state.setupData with
                        settings = Some settings
                    }
                    {
                        name = name
                        path = dto.auth_file
                        existing = true
                    }

            let parent = state.coveredPanels |> List.tryHead |> Option.map (fst >> _.scope)

            applySettings
                settings
                { state with
                    setupLaunch = SetupLaunch.Manual
                }
            |> PanelRouter.replaceTop (PanelPage.Setup wizard)
            |> PanelRouter.mapConfiguration (fun panel ->
                match panel.state with
                | PanelPage.SettingsDetail {
                                               detail = SettingsDetail.Collection SettingsCollection.Providers
                                           } when Some panel.scope = parent ->
                    PanelRouter.selectRow ("provider:" + name) panel
                | _ -> panel),
            List.map ClientEffect.Setup work
        | _ -> PanelRouter.attention "The saved ChatGPT provider is unavailable." state

/// Leaving a background host while work runs offers to keep that work or stop it first.
module internal LeaveChoices =
    let hasRunningWork (state: ClientSnapshot) =
        state.host.IsSome
        && (state.sessions.details
            |> Seq.exists (fun session -> session.state = SessionRunState.Running))
