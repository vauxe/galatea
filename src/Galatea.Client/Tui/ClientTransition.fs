namespace Galatea.Tui

open System
open Galatea.Protocol
open Galatea.Terminal

/// The complete client transition, shared by hosts and interaction scenarios.
/// The transition owns no terminal or I/O resources.
module ClientTransition =
    open ClientActions
    open ClientConversations
    open ClientDrafts
    open ClientNotifications
    open ClientRuntimeEvents
    open ClientRequests
    open SettingsActions
    open ClientState

    let private openSetup (state: ClientSnapshot) =
        if state.setup.IsSome then
            state, []
        else
            let wizard, work = SetupWizard.start true state.setupData

            let next =
                match state.active, state.panel, state.coveredPanels with
                | ActiveSurface.Group _, _, _ -> PanelRouter.showConversation state
                | _, Some { state = PanelPage.ModelPicker _ }, ({ state = PanelPage.Settings _ }, _) :: _ ->
                    PanelRouter.pop state
                | _ -> state

            let next = OmniPalette.clear next

            { next with
                active = ActiveSurface.Session next.selected
                groupReturn = None
                setup = Some wizard
                setupAutoOpen = false
            },
            List.map ClientEffect.Setup work

    let private closeSetup completed (state: ClientSnapshot) =
        let state =
            if completed then
                PanelRouter.showConversation state
            else
                state

        let focus =
            match state.panel with
            | Some panel -> FocusIntent.PanelOpened panel.name
            | None -> FocusIntent.Composer

        { state with
            setup = None
            setupModels = None
            setupCompletedAt =
                if completed then
                    Some state.nowMs
                else
                    state.setupCompletedAt
            starterDismissed = if completed then false else state.starterDismissed
            interaction =
                { state.interaction with
                    focusIntent = focus
                }
        }

    let private applyModel provider model effort (state: ClientSnapshot) =
        let view = conversation state

        match view.session with
        | None ->
            change
                state.selected
                (fun view ->
                    view
                    |> ConversationState.providerChoice (BindingChoice.Explicit provider)
                    |> ConversationState.modelChoice (BindingChoice.Explicit model)
                    |> ConversationState.effortChoice (BindingChoice.effort effort))
                state,
            []
        | Some session ->
            let binding =
                { BindingRequest.empty with
                    provider = Some provider
                    model = Some model
                    reasoning_effort = Change.replace effort
                }

            let id, next = ClientRequests.requestId state

            sendAs
                state.selected
                None
                RequestContext.SetupBind
                (Request.Control(id, ControlRequest.Bind(session, binding)))
                next

    let private closeCredentials
        (provider: SetupWizard.ChatGptProvider)
        destination
        (wizard: SetupWizard.Model)
        (state: ClientSnapshot)
        =
        let state = closeSetup false state

        let settings = state.conversationDefaults
        // Registration paths can alias the same file. A host read reports readiness, not file identity.
        let chatGpt =
            settings
            |> Option.bind _.config.providers
            |> Option.defaultValue Map.empty
            |> Map.filter (fun _ dto -> dto.kind = Galatea.App.Common.ProviderKind.ChatGpt)

        let cleared =
            { state with
                availableModels =
                    state.availableModels
                    |> Map.filter (fun provider _ ->
                        provider |> Option.exists (fun name -> not (chatGpt.ContainsKey name)))
            }

        let next =
            match destination with
            | SetupWizard.Providers -> cleared
            | SetupWizard.ChooseModel ->
                let picker =
                    { ModelPickerModel.Empty with
                        selected = Some(ModelSelection.Custom(Some provider.name))
                    }

                PanelRouter.openPanel (PanelPage.ModelPicker picker) cleared

        let next, effects =
            querySettings RequestContext.CredentialSettingsRead (credentialSettingsRequest next) next

        let warnings =
            [
                if wizard.restart then
                    "If the host used the previous ChatGPT account, restart it to use the new account."
                yield! Option.toList wizard.error
            ]

        match warnings with
        | [] -> next, effects
        | warnings ->
            let notice = PanelNotice.Attention(String.concat " " warnings)
            PanelRouter.mapConfiguration (fun panel -> { panel with notice = Some notice }) next, effects

    let private updateSetup message (state: ClientSnapshot) =
        let reload =
            match message with
            | SetupWizard.Msg.DownloadFinished(_, Ok _) -> [ ClientEffect.ReloadCompanionPacks ]
            | _ -> []

        match message, state.setup with
        | SetupWizard.Msg.CompanionSaved(_, result), None ->
            match result with
            | Ok saved -> onPreferencesLoaded (Ok saved) state
            | Error reason ->
                validationFailed ClientOperation.Preferences ("Couldn't save companion preferences. " + reason) state
        | _, None -> state, reload
        | _, Some prior ->
            let wizard, data, work, outcome = SetupWizard.update state.setupData message prior

            let next =
                match data.settings with
                | Some settings when not (obj.ReferenceEquals(state.conversationDefaults, data.settings)) ->
                    let settings =
                        { settings with
                            project =
                                settings.project
                                |> Option.orElseWith (fun () -> state.conversationDefaults |> Option.bind _.project)
                        }

                    { invalidateModelCapabilities settings state with
                        conversationDefaults = Some settings
                    }
                | _ -> state

            let next =
                { next with
                    setup = Some wizard
                    setupModels = data.models
                    companionPacks = data.packs
                }

            let effects = reload @ List.map ClientEffect.Setup work

            match outcome with
            | SetupWizard.Continue -> next, effects
            | SetupWizard.CredentialClosed(provider, destination) ->
                let closed, read = closeCredentials provider destination wizard next
                closed, effects @ read
            | SetupWizard.Outcome.Cancel -> closeSetup false next, effects
            | SetupWizard.PreferencesSaved preferences ->
                let applied, refresh = onPreferencesLoaded (Ok preferences) next
                applied, effects @ refresh
            | SetupWizard.ModelSaved(settings, provider, model, effort, restart) ->
                let notice =
                    if restart then
                        "Model saved · if the host used the previous ChatGPT account, restart it to use the new account."
                    else
                        "Model saved"

                let feedback =
                    if restart then
                        ClientFeedback.attention notice next.feedback
                    else
                        ClientFeedback.confirm notice next.feedback

                let next =
                    data.models
                    |> Option.fold (fun next models -> cacheModels (Some settings) provider models next) next

                let next = { next with feedback = feedback }

                let next, bind = applyModel provider model effort next

                closeSetup true next, effects @ bind

    let private finalize event (state: ClientSnapshot) changed effects =
        let gitTarget snapshot =
            let view = ClientState.conversation snapshot
            snapshot.selected, view.session, (view.Workdir(snapshot.sessions))

        let changed, effects = ClientActions.finish state changed effects

        let changed, setupEffects =
            if changed.setupAutoOpen && changed.conversationDefaults.IsSome then
                let checkedSetup = { changed with setupAutoOpen = false }

                if modelUnconfigured changed then
                    openSetup checkedSetup
                else
                    checkedSetup, []
            else
                changed, []

        let effects = effects @ setupEffects
        let changed = ComposerTray.reconcile state changed |> Stage.reconcile

        let changed =
            let sessionId = selectedSession >> Option.map _.session

            if
                changed.interaction.todoExpanded
                && (changed.active <> state.active
                    || sessionId changed <> sessionId state
                    || (Composer.todos changed).IsEmpty)
            then
                { changed with
                    interaction =
                        { changed.interaction with
                            todoExpanded = false
                        }
                }
            else
                changed

        let changed =
            if
                changed.panel.IsSome
                || changed.interaction.omniPalette.IsSome
                || (changed.interaction.editor (composerKey changed)).Text <> ""
            then
                { changed with starterDismissed = true }
            elif
                changed.selected <> state.selected
                && not (state.conversations.ContainsKey changed.selected)
            then
                { changed with
                    starterDismissed = false
                }
            else
                changed

        let changed = changed.retainSessions state

        let navigated = ClientNavigation.afterPrepared state event changed

        let setupMessage =
            match event with
            | ClientEvent.Setup message -> Some message
            | _ -> None

        let navigated =
            let terminal = navigated.interaction.terminal

            match
                navigated.setup
                |> Option.bind (SetupWizard.focusAfter navigated.setupData setupMessage state.setup)
            with
            | Some key when key <> terminal.FocusedKey || terminal.FocusedRegion <> "setup" ->
                { navigated with
                    interaction =
                        { navigated.interaction with
                            terminal =
                                { terminal with
                                    FocusedKey = key
                                    FocusedRegion = "setup"
                                    View = terminal.View.ClearManualScrolls()
                                    FocusedBounds = { Rect.Empty with X = -1; Y = -1 }
                                }
                        }
                }
            | _ -> navigated

        let next, effects =
            if gitTarget state = gitTarget navigated then
                navigated, effects
            else
                let refreshed, gitEffects = ClientState.refreshGitBranch navigated

                refreshed, effects @ gitEffects

        let next, discovery = syncAvailableModels state next
        let targets = next.presentationUpdates
        let next = ClientPresentation.present targets (Some state) next
        let next, reads = ClientReads.fillConversationBodies state targets next
        let next = ComposerTray.syncSlash next

        let director =
            AvatarDirectorBridge.advance next.nowMs (Some(DirectorInput.project state)) (DirectorInput.project next)

        { next with director = director }, effects @ reads @ discovery

    let rec private dispatch routed event (state: ClientSnapshot) =
        let state =
            match event with
            | ClientEvent.Act(ClientAction.TypeComposerText _ | ClientAction.InsertComposerText _ | ClientAction.InsertComposerBatch _ | ClientAction.PasteComposerText _ | ClientAction.ComposerEnter) when
                state.interaction.omniPalette.IsNone
                && (state.panel.IsNone || state.interaction.reference.IsSome)
                && not (Stage.hidden state)
                ->
                { state with
                    feedback = ClientFeedback.clearConfirmation state.feedback
                }
            | _ -> state

        let act action snapshot =
            dispatch routed (ClientEvent.Act action) snapshot

        let thenAct action (next, effects) =
            let finished, added = act action next
            finished, effects @ added

        let finish transition =
            routed event
            transition (prepareEvent event state)

        let (|Unavailable|_|) =
            function
            | ClientEvent.Act action -> CommandRegistry.surfaceReason state action
            | _ -> None

        let composer event =
            ComposerTray.route act finish Composer.setEditor event state
            |> Option.orElseWith (fun () -> Composer.route act finish actExitEmptyComposer event state)

        let (|ComposerDismissal|_|) =
            function
            | ClientEvent.Act(ClientAction.Escape | ClientAction.HandleInterrupt | ClientAction.DismissOrInterrupt | ClientAction.OpenExternalEditor) as event ->
                composer event
            | _ -> None

        match event with
        | ClientEvent.Act ClientAction.OpenSetup -> finish openSetup
        | ClientEvent.Setup message -> finish (updateSetup message)
        | ClientEvent.Act ClientAction.Escape when state.setup.IsSome -> finish (updateSetup SetupWizard.Msg.Escape)
        | ClientEvent.Act ClientAction.DismissOrInterrupt when state.setup.IsSome ->
            finish (updateSetup SetupWizard.Msg.Cancel)
        | ClientEvent.Act(ClientAction.PanelMessage(scope, _)) when
            ComposerTray.visiblePanel state
            |> Option.forall (fun panel -> panel.scope <> scope)
            ->
            state, []
        | Unavailable reason -> finish (actNotice reason)
        | ComposerDismissal result -> result
        | ClientEvent.Act(ClientAction.AcceptSlash _ | ClientAction.MoveSlash _ | ClientAction.SearchPromptHistory | ClientAction.MovePromptSearch _ | ClientAction.UsePromptHistory _ | ClientAction.OpenShortcuts | ClientAction.CloseComposerTray | ClientAction.SelectReference _ | ClientAction.CompleteReference _ | ClientAction.TypeComposerText _ | ClientAction.InsertComposerText _ | ClientAction.InsertComposerBatch _ | ClientAction.PasteComposerText _ | ClientAction.SetEditor _ | ClientAction.ComposerEnter | ClientAction.ComposerTab | ClientAction.ComposerDismiss | ClientAction.ComposerBackspace | ClientAction.ComposerDelete | ClientAction.ComposerVertical _ | ClientAction.CopyComposerSelection | ClientAction.SetShellMode _ | ClientAction.ToggleTodo _)
        | ClientEvent.PathsFound _ -> composer event |> Option.defaultValue (state, [])
        | ClientEvent.Act(ClientAction.AcceptOmni _ | ClientAction.SetOmniEditor _ | ClientAction.MoveOmni _ | ClientAction.ToggleOmniPalette | ClientAction.OpenOmniPalette | ClientAction.CloseOmniPalette) ->
            OmniPalette.route act finish event state |> Option.defaultValue (state, [])
        | ClientEvent.Act(ClientAction.PanelMessage(scope, message)) ->
            let route actions next =
                List.fold (fun current action -> thenAct action current) (next, []) actions

            finish (actPanelMessage route scope message)
        | ClientEvent.Act(ClientAction.PanelGesture(scope, actions)) ->
            if
                ComposerTray.visiblePanel state
                |> Option.exists (fun panel -> panel.scope = scope)
            then
                ((state, []), actions)
                ||> List.fold (fun current action -> thenAct action current)
            else
                state, []
        | ClientEvent.Act(ClientAction.OpenBrowserSession id) ->
            match state.panel with
            | Some { state = PanelPage.Hub browser } when HubActions.canOpenSession id state.sessions browser ->
                act (ClientAction.SelectSession id) state
            | _ -> state, []
        | ClientEvent.Act(ClientAction.OpenConversationLink(session, target)) ->
            state,
            [
                if session = state.selected then
                    ClientEffect.OpenLink target
            ]
        | ClientEvent.Act ClientAction.RetryFrameCopy ->
            state,
            [
                match state.interaction.frameCopyRetry with
                | Some(target, text) when target = state.active.target -> ClientEffect.CopyFrameText text
                | _ -> ()
            ]
        | ClientEvent.Act(ClientAction.NewSession id) -> finish (actNewSession id)
        | ClientEvent.Act(ClientAction.SelectSession id) -> finish (actSelectSession id)
        | ClientEvent.Act ClientAction.RefreshSelectedSessionMetadata -> finish actRefreshSelectedSessionMetadata
        | ClientEvent.Act ClientAction.RefreshGitBranch -> finish refreshGitBranch
        | ClientEvent.Act(ClientAction.VisitSession(session, destination)) ->
            finish (actVisitSession session destination)
        | ClientEvent.Act(ClientAction.OpenPanel name) -> finish (actOpenPanel name)
        | ClientEvent.Act ClientAction.OpenAttention -> finish actOpenAttention
        | ClientEvent.Act(ClientAction.InspectConversationItem id) -> finish (actInspectConversationItem id)
        | ClientEvent.Act ClientAction.ForkConversation -> finish actForkConversation
        | ClientEvent.Act(ClientAction.ForkBeforePrompt input) -> finish (actForkBeforePrompt input)
        | ClientEvent.Act(ClientAction.RewindPrompt input) -> finish (actRewindPrompt input)
        | ClientEvent.Act(ClientAction.OpenPanelExternalEditor field) -> finish (actOpenPanelExternalEditor field)
        | ClientEvent.Act ClientAction.OpenExternalEditor ->
            match
                state.panel
                |> Option.bind (fun panel ->
                    ClientState.panelMultilineFields state.conversationDefaults panel
                    |> List.tryHead)
            with
            | Some field -> finish (actOpenPanelExternalEditor field)
            | None -> finish actOpenExternalEditor
        | ClientEvent.ExternalEditFinished(key, version, result) -> finish (externalEditFinished key version result)
        | ClientEvent.Act ClientAction.PasteImage -> finish startAttachment
        | ClientEvent.Act(ClientAction.RemoveAttachment id) -> finish (removeAttachments (fun image -> image.id = id))
        | ClientEvent.AttachmentRead(id, result) -> finish (finishAttachment id result)
        | ClientEvent.Act(ClientAction.SetExiting exiting) ->
            finish (fun state ->
                { state with
                    interaction =
                        { state.interaction with
                            exiting = exiting
                        }
                },
                [])
        | ClientEvent.Act ClientAction.Reconnect -> finish actReconnect
        | ClientEvent.Act(ClientAction.AvatarNotice text) ->
            finish (fun state ->
                { state with
                    feedback = localFeedback ClientOperation.Avatar text state
                },
                [])
        | ClientEvent.Act(ClientAction.EditStagePreferences edit) -> finish (actEditStagePreferences edit)
        | ClientEvent.Act((ClientAction.Avatar _ | ClientAction.PanAvatar _) as action) -> finish (Stage.update action)
        | ClientEvent.Act(ClientAction.Reader(key, ReaderAction.JumpToLatest)) when key = state.readerKey ->
            finish actJumpToLatest
        | ClientEvent.Act(ClientAction.Reader(key, action)) ->
            let previous = state.interaction.reader key

            let reader, signals =
                if key = state.readerKey then
                    let layout width height reader =
                        let viewport = TranscriptPane.conversationLayout state width height reader
                        viewport.reader, viewport.topInset

                    ReaderInteraction.updateWithLayout layout action previous
                else
                    ReaderInteraction.update action previous

            let returningToLatest =
                match action with
                | ReaderAction.Scroll delta
                | ReaderAction.Page delta
                | ReaderAction.MoveCursor(delta, false) ->
                    delta > 0
                    && not previous.Follow
                    && reader.Follow
                    && previous.Selection.IsNone
                    && previous.DragPoint.IsNone
                    && not previous.KeyboardSelecting
                    && key = state.readerKey
                    && canReturnFocusToComposer state
                    && (CommandRegistry.slash state).IsNone
                | _ -> false

            let changed =
                { state with
                    interaction =
                        { state.interaction with
                            readers = state.interaction.readers.Add(key, reader)
                        }
                }

            let changed =
                match action, key, reader.FocusedEntryId with
                | ReaderAction.ExpandFocused, ReaderKey.Conversation target, Some id when target = state.selected ->
                    ClientReads.retryBody id changed
                | _ -> changed

            let initial =
                if returningToLatest then
                    act (ClientAction.FocusRegion FocusRegion.Composer) changed
                else
                    changed, []

            (initial, signals)
            ||> List.fold (fun current signal ->
                match signal, key with
                | ReaderSignal.Copy text, _ -> current |> thenAct (ClientAction.Copy text)
                | ReaderSignal.Expand id, ReaderKey.Conversation target when target = state.selected ->
                    current |> thenAct (ClientAction.ToggleDetails id)
                | ReaderSignal.LoadEarlier, ReaderKey.Conversation target when target = state.selected ->
                    let conversation = ClientState.conversation (fst current)

                    if conversation.cursor.IsSome then
                        current |> thenAct (ClientAction.LoadHistory(conversation.cursor, None))
                    else
                        current
                | ReaderSignal.OpenLink target, ReaderKey.Conversation session ->
                    current |> thenAct (ClientAction.OpenConversationLink(session, target))
                | ReaderSignal.OpenLink target, _ -> current |> thenAct (ClientAction.OpenLink target)
                | ReaderSignal.BlankClick, ReaderKey.Conversation _
                | ReaderSignal.BlankClick, ReaderKey.Group _ ->
                    current |> thenAct (ClientAction.FocusRegion FocusRegion.Composer)
                | _ -> current)
        | ClientEvent.Act(ClientAction.RevealSearchResult id) -> finish (actRevealSearchResult id)
        | ClientEvent.Act ClientAction.ReturnToSearch -> finish actReturnToSearch
        | ClientEvent.Act(ClientAction.UpdatePanel action) ->
            finish (fun state ->
                ClientPanelUpdate.update action state
                |> (match action with
                    | (PanelAction.SetField(FormField.Detail(ConfigFieldId.Model ModelField.Provider), _) | PanelAction.SetFieldText(FormField.Detail(ConfigFieldId.Model ModelField.Provider),
                                                                                                                                     _)) ->
                        PanelRouter.update (ConfigForms.reconcileSummary state.conversationDefaults)
                    | _ -> id),
                [])
        | ClientEvent.Act ClientAction.ClosePanel when
            state.interaction.reference.IsSome || state.interaction.shortcutsOpen
            ->
            act ClientAction.CloseComposerTray state
        | ClientEvent.Act ClientAction.ClosePanel -> finish closePanel
        | ClientEvent.Act(ClientAction.RetryPending id) -> finish (retryPending id)
        | ClientEvent.Act(ClientAction.RestoreRecovered id) -> finish (restoreRecovered id)
        | ClientEvent.Act(ClientAction.CopyRecovered id) -> finish (copyRecovered id)
        | ClientEvent.Act(ClientAction.RefreshCapabilities(queryText, Some cursor)) ->
            finish (requestCapabilities queryText (Some cursor))
        | ClientEvent.Act(ClientAction.RefreshCapabilities(queryText, None)) -> finish (refreshCapabilities queryText)
        | ClientEvent.Act ClientAction.OpenHubGroups -> finish (actOpenHub HubStart.Groups)
        | ClientEvent.Act ClientAction.OpenHubSessions -> finish (actOpenHub HubStart.Sessions)
        | ClientEvent.Act(ClientAction.SearchSessions cursor) -> finish (HubActions.search cursor)
        | ClientEvent.Act(ClientAction.SearchHistory cursor) -> finish (actSearchHistory cursor)
        | ClientEvent.Act(ClientAction.AppendQuestionAnswer(session, question, text)) ->
            finish (actAppendQuestionAnswer session question text)
        | ClientEvent.Act(ClientAction.SubmitQuestionAnswer(session, question)) ->
            finish (fun state ->
                let text = ClientEditors.text (answerEditorKey session question state) "" state

                actAnswerQuestion session question text state)
        | ClientEvent.Act(ClientAction.OpenLink target) -> finish (fun state -> state, [ ClientEffect.OpenLink target ])
        | ClientEvent.Act(ClientAction.OpenThemePicker arg) -> finish (SettingsActions.openThemePicker arg)
        | ClientEvent.Act ClientAction.OpenModelSettings -> finish actOpenModelSettings
        | ClientEvent.Act ClientAction.ReloadSettings ->
            finish (fun state ->
                let next, effects =
                    querySettings RequestContext.Default SettingsRequest.Reload state

                next, ClientEffect.ReloadThemes :: effects)
        | ClientEvent.Act(ClientAction.OpenAvatarSettings field) -> finish (actOpenAvatarSettings field)
        | ClientEvent.Act(ClientAction.Detail action) ->
            let apply (state: ClientSnapshot) =
                match state.panel with
                | Some({
                           state = PanelPage.Profiles _ | PanelPage.ProfileDetail _
                       } as panel) -> ProfileActions.update action panel state
                | Some({
                           state = PanelPage.Settings _ | PanelPage.SettingsDetail _ | PanelPage.ModelPicker _
                       } as panel) -> ConfigDetailActions.update action panel state
                | _ -> HubActions.act action state

            finish apply
        | ClientEvent.Act(ClientAction.Group action) -> finish (GroupEditorActions.act action)
        | ClientEvent.Act(ClientAction.OpenGroupSession sid) -> finish (ClientGroups.openSession sid)
        | ClientEvent.Act ClientAction.ReturnToGroupOrParent -> finish TranscriptPane.back
        | ClientEvent.Act(ClientAction.Navigate direction) -> finish (TranscriptPane.spatial direction)
        | ClientEvent.Act ClientAction.PostGroupNote when
            canSubmitInput state
            && not (state.interaction.reference.IsSome)
            && state.interaction.historySearch.IsNone
            ->
            finish (ClientGroups.post true)
        | ClientEvent.Act ClientAction.PostGroupNote -> state, []
        | ClientEvent.Act(ClientAction.RetryGroupHistory cid) -> finish (ClientGroups.catchUp cid)
        | ClientEvent.Act ClientAction.ToggleGroupOrder -> finish ClientGroups.toggleOrder
        | ClientEvent.Act ClientAction.ToggleGroupNote -> finish ClientGroups.toggleNote
        | ClientEvent.Act ClientAction.GroupContinue -> finish ClientGroups.continueGroup
        | ClientEvent.Act(ClientAction.OpenGroupQuestion sid) -> finish (QuestionActions.openQuestion sid)
        | ClientEvent.Act(ClientAction.SelectGroupAnswer(sid, question, value)) ->
            finish (QuestionActions.selectAnswer sid question value)
        | ClientEvent.Act(ClientAction.SetQuestionDraft(key, editor)) ->
            finish (fun state -> ClientEditors.set key editor state, [])
        | ClientEvent.Act(ClientAction.GroupQuestion delta) -> finish (QuestionActions.stepQuestion delta)
        | ClientEvent.Act ClientAction.RefreshAvailableModels -> finish refreshAvailableModels
        | ClientEvent.Act(ClientAction.FocusPanelFilter field) ->
            finish (fun state -> PanelRouter.requestFocus (fun panel -> PanelKeys.entry panel.name field) state, [])
        | ClientEvent.Act(ClientAction.FocusPanelList slot) ->
            finish (fun state -> PanelRouter.requestFocus (fun _ -> slot.terminalKey) state, [])
        | ClientEvent.Act(ClientAction.ModelPicker action) -> finish (ModelPicker.update action)
        | ClientEvent.Act ClientAction.BrowseTools -> finish actBrowseTools
        | ClientEvent.Act(ClientAction.BrowseSetting field) -> finish (PanelPickers.openSetting field)
        | ClientEvent.Act(ClientAction.OpenSettingChoice field) -> finish (openSettingChoice field)
        | ClientEvent.Act ClientAction.SubmitBackdropDim -> finish submitBackdropDim
        | ClientEvent.Act(ClientAction.StepSetting(field, delta)) -> finish (actStepSetting field delta)
        | ClientEvent.Act ClientAction.SearchCapabilities ->
            finish (fun state -> refreshCapabilities ((pageText FormField.CapabilityQuery "" state).Trim()) state)
        | ClientEvent.Act(ClientAction.ToggleTool name) -> finish (Tools.toggleTool name)
        | ClientEvent.Act ClientAction.StartEmptyDraftTools -> finish Tools.startEmpty
        | ClientEvent.Act(ClientAction.AnswerQuestion(session, question, text)) ->
            finish (actAnswerQuestion session question text)
        | ClientEvent.Act(ClientAction.LoadHistory(cursor, around)) -> finish (actLoadHistory cursor around)
        | ClientEvent.Act(ClientAction.LoadRecordText(displayId, field)) ->
            finish (ClientReads.loadText displayId field)
        | ClientEvent.Act(ClientAction.ToggleDetails id) -> finish (actToggleDetails id)
        | ClientEvent.Act(ClientAction.SwitchModel model) -> finish (switchModel model)
        | ClientEvent.Act(ClientAction.SetBinding(workdir, model, effort)) ->
            finish (actSetBinding workdir model effort)
        | ClientEvent.Act(ClientAction.SetShellSharing enabled) ->
            finish (fun state -> change state.selected (fun v -> { v with shareShell = enabled }) state, [])
        | ClientEvent.Act(ClientAction.CompactContext focus) ->
            finish (actSessionControl (fun id -> ControlRequest.Compact(id, focus)))
        | ClientEvent.Act(ClientAction.AskSideQuestion "") ->
            act (ClientAction.SetEditor(composerKey state, (TextEditor "/btw ").MoveDocumentEnd())) state
        | ClientEvent.Act(ClientAction.AskSideQuestion question) -> finish (actSideQuestion question)
        | ClientEvent.Act ClientAction.CyclePermissionMode -> finish actCyclePermissionMode
        | ClientEvent.Act ClientAction.TogglePlanMode -> finish actTogglePlanMode
        | ClientEvent.Act ClientAction.StopAgent -> finish actStopAgent
        | ClientEvent.Act(ClientAction.CopySelection key) ->
            finish (fun state ->
                match state.interaction.readers.TryFind key with
                | Some reader when reader.SelectedText <> "" ->
                    { state with pendingCopy = None }, [ ClientEffect.CopySelection(key, reader) ]
                | _ -> state, [])
        | ClientEvent.Act ClientAction.CopyLatest -> finish actCopyLatest
        | ClientEvent.Act(ClientAction.CopyItem(displayId, field)) -> finish (ClientReads.copyItem displayId field)
        | ClientEvent.Act(ClientAction.Copy text) -> finish (actCopy text)
        | ClientEvent.Act(ClientAction.Notice text) -> finish (actNotice text)
        | ClientEvent.Act(ClientAction.Progress text) ->
            finish (fun state ->
                { state with
                    feedback = ClientFeedback.progress text state.feedback
                },
                [])
        | ClientEvent.Act ClientAction.DismissNotice ->
            finish (fun state ->
                { state with
                    feedback = ClientFeedback.dismiss state.feedback
                },
                [])
        | ClientEvent.Act ClientAction.Escape -> finish actEscape
        | ClientEvent.Act ClientAction.HandleInterrupt -> finish actHandleInterrupt
        | ClientEvent.Act ClientAction.DismissOrInterrupt -> finish actDismissOrInterrupt
        | ClientEvent.Act(ClientAction.AppendToComposer(target, text)) -> finish (actAppendToComposer target text)
        | ClientEvent.Act ClientAction.JumpToLatest ->
            finish (fun state ->
                let next, effects = actJumpToLatest state
                PanelRouter.showConversation next, effects)
        | ClientEvent.Act(ClientAction.FocusRegion _) -> finish (fun state -> state, [])
        | ClientEvent.Act ClientAction.Quit -> finish actQuit
        | ClientEvent.Act ClientAction.QuitAgent -> finish (fun state -> state, [ ClientEffect.QuitAgent false ])
        | ClientEvent.LoadConfiguration -> finish queryConfiguration
        | ClientEvent.LoadInitialSession ->
            finish (fun state -> requestSessionMetadata false state.selected state.selected state)
        | ClientEvent.TerminalFocusChanged focused ->
            finish (fun current -> { current with windowFocused = focused }, [])
        | ClientEvent.ConfirmationExpired id ->
            finish (fun state ->
                { state with
                    feedback = ClientFeedback.expire id state.feedback
                },
                [])
        | ClientEvent.ReadersPrepared _
        | ClientEvent.StageFeedbackChanged _
        | ClientEvent.SubscriptionRegistered _ -> invalidOp "Owner feedback is handled before navigation."
        | ClientEvent.Tick -> invalidOp "Ticks only advance the clock."
        | ClientEvent.InvalidReply(id, reason) -> finish (ClientNotifications.invalidReply id reason)
        | ClientEvent.Received notification -> finish (updateNotification notification)
        | ClientEvent.FrameCopyRequested text -> state, [ ClientEffect.CopyFrameText text ]
        | ClientEvent.ClipboardFinished(operation, target, result) ->
            finish (onClipboardFinished operation target result)
        | ClientEvent.GitBranchRead(target, id, directory, branch) ->
            finish (onGitBranchRead target id directory branch)
        | ClientEvent.Disconnected reason -> finish (onDisconnected reason)
        | ClientEvent.ReconnectFailed reason ->
            finish (fun state ->
                { state with
                    connection = ConnectionState.Disconnected
                    feedback =
                        ClientFeedback.report
                            FeedbackOwner.Connection
                            (string<int64>(state.feedback.sequence + 1L))
                            None
                            ("Reconnect failed: " + reason)
                            state.feedback
                },
                [])
        | ClientEvent.Reconnected -> finish onReconnected
        | ClientEvent.ShellOutput(target, id, text) ->
            finish (fun state ->
                match
                    state.conversations.TryFind target
                    |> Option.bind (fun view -> view.items.TryFind("shell:" + id))
                with
                | Some previous -> add target (ClientShell.append text previous) state, []
                | None -> state, [])
        | ClientEvent.ShellFinished(target, id, share, result) ->
            finish (fun state ->
                if state.conversations.ContainsKey target then
                    onShellFinished target id share result state
                else
                    state, [])
        | ClientEvent.PathPickerRead(id, result) -> finish (PanelPickers.received id result)
        | ClientEvent.ThemesDiscovered(themes, diagnostics) ->
            finish (SettingsActions.themesDiscovered themes diagnostics)
        | ClientEvent.CompanionPacksDiscovered packs ->
            finish (fun state ->
                if state.setup.IsNone then
                    { state with companionPacks = packs }, []
                else
                    state, [])
        | ClientEvent.TerminalGraphicsChanged graphics ->
            finish (fun state ->
                if state.terminalGraphics = graphics then
                    state, []
                else
                    { state with
                        terminalGraphics = graphics
                        interaction =
                            { state.interaction with
                                avatar =
                                    state.interaction.avatar
                                    |> Option.map (fun avatar -> { avatar with graphicsShortcut = None })
                            }
                    },
                    [])
        | ClientEvent.PreferencesLoaded result -> finish (onPreferencesLoaded result)
        | ClientEvent.PreferencesSaved(operation, result) -> finish (onPreferencesSaved operation result)

    let commitTerminal value (state: ClientSnapshot) =
        { state with
            interaction =
                { state.interaction with
                    terminal = value
                }
        }

    let commitReaders readers (state: ClientSnapshot) =
        { state with
            interaction =
                { state.interaction with
                    readers = readers
                }
        }

    let commitPreparedReaders prepared (state: ClientSnapshot) =
        let readers =
            (state.interaction.readers, prepared)
            ||> Map.fold (fun readers key reader ->
                match readers.TryFind key with
                | Some current when obj.ReferenceEquals(current, reader) -> readers
                | _ -> readers.Add(key, reader))

        commitReaders readers state


    let private admitClipboard (state: ClientSnapshot) (effects: ClientEffect list) =
        let admit target selection frameText effect (state: ClientSnapshot, kept) =
            let interaction = state.interaction

            match interaction.clipboardPending with
            | Some _ ->
                { state with
                    feedback =
                        localFeedbackFor
                            target
                            ClientOperation.Copy
                            "Clipboard busy; try again after the current copy finishes."
                            state
                    interaction =
                        { interaction with
                            frameCopyRetry =
                                frameText
                                |> Option.map (fun text -> target, text)
                                |> Option.orElse interaction.frameCopyRetry
                        }
                },
                kept
            | None ->
                let pending =
                    {
                        operation = Guid.NewGuid().ToString("N")
                        target = target
                        selection = selection
                        frameText = frameText
                    }

                let feedback =
                    ClientFeedback.resolve (localOwner target ClientOperation.Copy) state.feedback

                { state with
                    interaction =
                        { interaction with
                            clipboardPending = Some pending
                            frameCopyRetry =
                                if frameText.IsSome then
                                    None
                                else
                                    interaction.frameCopyRetry
                        }
                    feedback =
                        if target = state.active.target then
                            ClientFeedback.progress "Copying..." feedback
                        else
                            feedback
                },
                effect :: kept

        let next, kept =
            ((state, []), effects)
            ||> List.fold (fun ((current, kept) as result) effect ->
                match effect with
                | ClientEffect.Copy(target, _) -> admit target None None effect result
                | ClientEffect.CopyFrameText text -> admit current.active.target None (Some text) effect result
                | ClientEffect.CopySelection(key, reader) ->
                    let target =
                        match key with
                        | ReaderKey.Group target
                        | ReaderKey.Conversation target
                        | ReaderKey.Panel(_, target, _, _) -> target

                    admit target (Some(key, reader)) None effect result
                | _ -> current, effect :: kept)

        next, List.rev kept

    let update nowMs event (state: ClientSnapshot) =
        // Layout and stage feedback have no navigation effects or independent animation clock.
        match event with
        | ClientEvent.ReadersPrepared(readers, bounds) ->
            let targets = readers |> Map.keys |> Set.ofSeq |> Set.add state.readerKey

            let layoutConversation (viewport: Rect) reader =
                (TranscriptPane.conversationLayout state viewport.Width viewport.Height reader).reader

            state
            |> commitPreparedReaders readers
            |> ClientPresentation.prepareReaderLayouts layoutConversation targets bounds,
            []
        | ClientEvent.Tick ->
            { state with
                nowMs = max state.nowMs nowMs
            },
            []
        | ClientEvent.StageFeedbackChanged feedback -> { state with feedback = feedback }, []
        | ClientEvent.SubscriptionRegistered request -> ClientRequests.registerSubscription request state, []
        | _ ->
            let state =
                { state with
                    nowMs = max state.nowMs nowMs
                }

            let apply event =
                let mutable navigationEvent = event

                let changed, effects =
                    match Stage.route event state with
                    | Some event -> dispatch (fun action -> navigationEvent <- action) event state
                    | None -> state, []

                let next, effects = finalize navigationEvent state changed effects
                admitClipboard next effects

            match ClientRequests.correlate event state with
            | None -> state, []
            | Some event -> apply event
