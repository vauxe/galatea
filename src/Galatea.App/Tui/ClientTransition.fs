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

    let private finalize event (state: ClientSnapshot) changed effects =
        let gitTarget snapshot =
            let view = ClientState.conversation snapshot
            snapshot.selected, view.session, view.workdir

        let changed, effects = ClientActions.finish state changed effects

        let changed = ComposerTray.reconcile state changed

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
                            todoExpanded = false } }
            else
                changed

        let navigated = ClientNavigation.afterPrepared state event changed

        let next, effects =
            if gitTarget state = gitTarget navigated then
                navigated, effects
            else
                let refreshed, gitEffects = ClientState.refreshGitBranch navigated

                refreshed, effects @ gitEffects

        let next, discovery = syncAvailableModels state next
        let next, reads = ClientReads.fillConversationBodies state next

        let next =
            ClientPresentation.present next.presentationUpdates (Some state) next
            |> ComposerTray.syncSlash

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
                    feedback = ClientFeedback.clearConfirmation state.feedback }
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
        | ClientEvent.Act(ClientAction.PanelMessage(scope, _)) when
            ComposerTray.visiblePanel state
            |> Option.forall (fun panel -> panel.scope <> scope)
            ->
            state, []
        | Unavailable reason -> finish (actNotice reason)
        | ComposerDismissal result -> result
        | ClientEvent.Act(ClientAction.AcceptSlash _ | ClientAction.MoveSlash _ | ClientAction.SearchPromptHistory | ClientAction.MovePromptSearch _ | ClientAction.UsePromptHistory _ | ClientAction.OpenShortcuts | ClientAction.CloseComposerTray | ClientAction.SelectShortcut _ | ClientAction.SelectReference _ | ClientAction.CompleteReference _ | ClientAction.TypeComposerText _ | ClientAction.InsertComposerText _ | ClientAction.InsertComposerBatch _ | ClientAction.PasteComposerText _ | ClientAction.SetEditor _ | ClientAction.ComposerEnter | ClientAction.ComposerTab | ClientAction.ComposerDismiss | ClientAction.ComposerBackspace | ClientAction.ComposerDelete | ClientAction.ComposerVertical _ | ClientAction.CopyComposerSelection | ClientAction.SetShellMode _ | ClientAction.ToggleTodo _)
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
            | Some { state = PanelPage.Workspace browser } when WorkspaceActions.canOpenSession id state browser ->
                act (ClientAction.SelectSession id) state
            | _ -> state, []
        | ClientEvent.Act(ClientAction.OpenConversationLink(session, target)) ->
            state,
            [ if session = state.selected then
                  ClientEffect.OpenLink target ]
        | ClientEvent.Act ClientAction.RetryFrameCopy ->
            state,
            [ match state.interaction.frameCopyRetry with
              | Some(target, text) when target = state.active.target -> ClientEffect.CopyFrameText text
              | _ -> () ]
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
                |> Option.bind (fun panel -> ClientState.panelMultilineFields panel |> List.tryHead)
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
                            exiting = exiting } },
                [])
        | ClientEvent.Act ClientAction.Reconnect -> finish actReconnect
        | ClientEvent.Act ClientAction.ClearStage ->
            finish (fun state ->
                { state with
                    interaction = { state.interaction with avatar = None } },
                [])
        | ClientEvent.Act(ClientAction.EnableCompanion options) ->
            finish (fun state ->
                { state with
                    interaction =
                        { state.interaction with
                            avatar =
                                Some
                                    { AvatarInteraction.createCompanion options with
                                        uiHidden = Stage.hidden state } } }
                |> resolveOperation ClientOperation.Avatar,
                [])
        | ClientEvent.Act(ClientAction.EnableAvatar options) ->
            finish (fun state ->
                { state with
                    interaction =
                        { state.interaction with
                            avatar =
                                Some
                                    { AvatarInteraction.create options with
                                        uiHidden = Stage.hidden state } } }
                |> resolveOperation ClientOperation.Avatar,
                [])
        | ClientEvent.Act(ClientAction.DisableAvatar problem) -> finish (actDisableAvatar problem)
        | ClientEvent.Act(ClientAction.AvatarNotice text) ->
            finish (fun state ->
                { state with
                    feedback = localFeedback ClientOperation.Avatar text state },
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
                            readers = state.interaction.readers.Add(key, reader) } }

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
                | ReaderSignal.BlankClick, ReaderKey.Channel _ ->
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
                        PanelRouter.update ConfigForms.reconcileSummary
                    | _ -> id),
                [])
        | ClientEvent.Act ClientAction.ClosePanel when
            state.interaction.reference.IsSome || state.interaction.shortcuts.IsSome
            ->
            act ClientAction.CloseComposerTray state
        | ClientEvent.Act ClientAction.ClosePanel -> finish closePanel
        | ClientEvent.Act(ClientAction.RetryPending id) -> finish (retryPending id)
        | ClientEvent.Act(ClientAction.RestoreRecovered id) -> finish (restoreRecovered id)
        | ClientEvent.Act(ClientAction.CopyRecovered id) -> finish (copyRecovered id)
        | ClientEvent.Act(ClientAction.RefreshCapabilities(queryText, Some cursor)) ->
            finish (requestCapabilities queryText (Some cursor))
        | ClientEvent.Act(ClientAction.RefreshCapabilities(queryText, None)) -> finish (refreshCapabilities queryText)
        | ClientEvent.Act ClientAction.OpenWorkspaceRooms -> finish (actOpenWorkspace WorkspaceStart.Rooms)
        | ClientEvent.Act ClientAction.OpenWorkspaceSessions -> finish (actOpenWorkspace WorkspaceStart.Sessions)
        | ClientEvent.Act(ClientAction.SearchSessions cursor) -> finish (WorkspaceActions.search cursor)
        | ClientEvent.Act(ClientAction.SearchHistory cursor) -> finish (actSearchHistory cursor)
        | ClientEvent.Act(ClientAction.AppendQuestionAnswer(session, question, text)) ->
            finish (actAppendQuestionAnswer session question text)
        | ClientEvent.Act(ClientAction.SubmitQuestionAnswer(session, question)) ->
            finish (fun state ->
                let text = ClientEditors.text (answerEditorKey session question state) "" state

                actAnswerQuestion session question text state)
        | ClientEvent.Act(ClientAction.OpenLink target) -> finish (fun state -> state, [ ClientEffect.OpenLink target ])
        | ClientEvent.Act ClientAction.OpenModelSettings -> finish actOpenModelSettings
        | ClientEvent.Act ClientAction.ReloadSettings ->
            finish (querySettings RequestContext.Default SettingsRequest.Reload)
        | ClientEvent.Act(ClientAction.OpenAvatarSettings field) -> finish (actOpenAvatarSettings field)
        | ClientEvent.Act(ClientAction.Detail action) ->
            let apply (state: ClientSnapshot) =
                match state.panel with
                | Some({ state = PanelPage.Profiles _ | PanelPage.ProfileDetail _ } as panel) ->
                    ProfileActions.update action panel state
                | Some({ state = PanelPage.Settings _ | PanelPage.SettingsDetail _ | PanelPage.ModelPicker _ } as panel) ->
                    ConfigDetailActions.update action panel state
                | _ -> WorkspaceActions.act action state

            finish apply
        | ClientEvent.Act(ClientAction.Channel action) -> finish (RoomEditorActions.act action)
        | ClientEvent.Act(ClientAction.OpenChannelSession sid) -> finish (ClientChannels.openSession sid)
        | ClientEvent.Act ClientAction.ReturnToRoomOrParent -> finish TranscriptPane.back
        | ClientEvent.Act(ClientAction.Navigate direction) -> finish (TranscriptPane.spatial direction)
        | ClientEvent.Act ClientAction.PostRoomNote when
            canSubmitInput state
            && not (state.interaction.reference.IsSome)
            && state.interaction.historySearch.IsNone
            ->
            finish (ClientChannels.post DeliveryIntent.NoteOnly)
        | ClientEvent.Act ClientAction.PostRoomNote -> state, []
        | ClientEvent.Act ClientAction.ChannelContinue -> finish ClientChannels.continueRoom
        | ClientEvent.Act(ClientAction.OpenRoomQuestion sid) -> finish (QuestionActions.openQuestion sid)
        | ClientEvent.Act(ClientAction.SelectRoomAnswer(sid, question, value)) ->
            finish (QuestionActions.selectAnswer sid question value)
        | ClientEvent.Act(ClientAction.SetQuestionDraft(key, editor)) ->
            finish (fun state -> ClientEditors.set key editor state, [])
        | ClientEvent.Act(ClientAction.ChannelQuestion delta) -> finish (QuestionActions.stepQuestion delta)
        | ClientEvent.Act(ClientAction.StepSetupDialect delta) -> finish (QuickSetup.step delta)
        | ClientEvent.Act ClientAction.SaveQuickSetup -> finish QuickSetup.save
        | ClientEvent.Act ClientAction.RefreshAvailableModels ->
            finish (fun state -> PanelRouter.update (ClientPanel.setAvailableModels None) state, [])
        | ClientEvent.Act(ClientAction.SelectSetupModel slug) -> finish (QuickSetup.selectModel slug)
        | ClientEvent.Act(ClientAction.FocusPanelFilter field) ->
            finish (fun state -> PanelRouter.requestFocus (fun panel -> PanelKeys.entry panel.name field) state, [])
        | ClientEvent.Act(ClientAction.FocusPanelList slot) ->
            finish (fun state -> PanelRouter.requestFocus (fun panel -> PanelKeys.list panel.name slot) state, [])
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
                    feedback = ClientFeedback.progress text state.feedback },
                [])
        | ClientEvent.Act ClientAction.DismissNotice ->
            finish (fun state ->
                { state with
                    feedback = ClientFeedback.dismiss state.feedback },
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
                    feedback = ClientFeedback.expire id state.feedback },
                [])
        | ClientEvent.Tick -> finish (fun current -> current, [])
        | ClientEvent.Received notification -> finish (updateNotification notification)
        | ClientEvent.FrameCopyRetryChanged retry ->
            { state with
                interaction =
                    { state.interaction with
                        frameCopyRetry = retry } },
            []
        | ClientEvent.ClipboardBusy target ->
            finish (fun state ->
                let feedback =
                    localFeedbackFor
                        target
                        ClientOperation.Copy
                        "Clipboard busy; try again after the current copy finishes."
                        state

                { state with feedback = feedback }, [])
        | ClientEvent.ClipboardStarted(operation, target, selection) ->
            finish (onClipboardStarted operation target selection)
        | ClientEvent.ClipboardFinished(operation, target, result) ->
            finish (onClipboardFinished operation target result)
        | ClientEvent.GitBranchRead(target, id, directory, branch) ->
            finish (onGitBranchRead target id directory branch)
        | ClientEvent.ChannelSubscriptionFailed(cid, problem) -> finish (ClientChannels.subscriptionFailed cid problem)
        | ClientEvent.Disconnected reason -> finish (onDisconnected reason)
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
        | ClientEvent.CompanionResolved character ->
            finish (fun state ->
                { state with
                    companionCharacter = character },
                [])
        | ClientEvent.CompanionPacksDiscovered packs -> finish (fun state -> { state with companionPacks = packs }, [])
        | ClientEvent.PreferencesLoaded result -> finish (onPreferencesLoaded result)
        | ClientEvent.PreferencesSaved(operation, result) -> finish (onPreferencesSaved operation result)

    let update nowMs event state =
        let state =
            { state with
                nowMs = max state.nowMs nowMs }

        if not (ClientRequests.accepts event state) then
            state, []
        else
            let mutable navigationEvent = event

            let changed, effects =
                match Stage.route event state with
                | Some event -> dispatch (fun action -> navigationEvent <- action) event state
                | None -> state, []

            finalize navigationEvent state changed effects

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

    let commitPreparedReaders prepared (state: ClientSnapshot) =
        let readers =
            (state.interaction.readers, prepared)
            ||> Map.fold (fun readers key reader ->
                match readers.TryFind key with
                | Some current when obj.ReferenceEquals(current, reader) -> readers
                | _ -> readers.Add(key, reader))

        commitReaders readers state
