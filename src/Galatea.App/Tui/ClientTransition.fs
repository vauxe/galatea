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
    open ClientSettingsActions
    open ClientState

    let private referenceOpen (state: ClientSnapshot) =
        state.panel |> Option.exists (fun panel -> panel.name = PanelKind.Reference)

    let private choice target (completion: CommandCompletion<ClientAction>) =
        match target with
        | None -> CommandCompletion.selected completion
        | Some action ->
            CommandCompletion.matches completion
            |> List.tryFind (fun item -> item.action = action)

    let private finalize event (state: ClientSnapshot) changed effects =
        let gitTarget snapshot =
            let view = ClientState.conversation snapshot
            snapshot.selected, view.session, view.workdir

        let changed, effects = ClientActions.finish state changed effects

        let changed =
            if
                changed.panel.IsSome
                || changed.interaction.omniPalette.IsSome
                || composerKey changed <> composerKey state
            then
                cancelPromptSearch changed
            else
                changed

        let changed, effects =
            match changed.panel with
            | Some panel when
                changed.connected
                && panel.name = PanelKind.Tools
                && panel.owner = changed.selected
                && (conversation changed).capabilities.IsNone
                ->
                let query = (ClientEditors.pageText panel PanelField.CapabilityQuery "").Trim()
                let next, refresh = requestCapabilities query None changed
                next, effects @ refresh
            | _ -> changed, effects

        let changed =
            let sessionId = selectedSession >> Option.map _.session

            if
                changed.interaction.todoExpanded
                && (changed.active <> state.active
                    || sessionId changed <> sessionId state
                    || (ClientComposer.todos changed).IsEmpty)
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

        ClientPresentation.present next.presentationUpdates (Some state) next
        |> AvatarDirectorBridge.advance next.nowMs (Some state),
        effects @ reads @ discovery

    let rec private dispatch routed event (state: ClientSnapshot) =
        let state =
            match event with
            | ClientEvent.Act(ClientAction.TypeComposerText _ | ClientAction.InsertComposerText _ | ClientAction.InsertComposerBatch _ | ClientAction.PasteComposerText _ | ClientAction.ComposerEnter) when
                state.interaction.omniPalette.IsNone
                && (state.panel.IsNone || referenceOpen state)
                && not (state.interaction.avatar |> Option.exists _.uiHidden)
                ->
                { state with
                    feedback = ClientFeedback.clearConfirmation state.feedback }
            | _ -> state

        let act action snapshot =
            dispatch routed (ClientEvent.Act action) snapshot

        let thenAct action (next, effects) =
            let finished, added = act action next
            finished, effects @ added

        let setComposer editor =
            act (ClientAction.SetEditor(ClientState.composerKey state, editor)) state

        let runChoice suggestion start =
            match suggestion.disabledReason with
            | Some reason -> thenAct (ClientAction.Notice reason) start
            | None -> thenAct suggestion.action start

        let acceptSlash suggestion =
            match suggestion.disabledReason with
            | Some reason -> act (ClientAction.Notice reason) state
            | None when suggestion.action = ClientAction.AskSideQuestion "" ->
                setComposer ((TextEditor "/btw ").MoveDocumentEnd())
            | None -> setComposer (TextEditor()) |> thenAct suggestion.action

        let changeOmni change (state: ClientSnapshot) =
            { state with
                interaction =
                    { state.interaction with
                        omniPalette = state.interaction.omniPalette |> Option.map change } },
            []

        let finish transition =
            routed event
            transition (prepareEvent event state)

        let dismissSlash text (state: ClientSnapshot) =
            { state with
                interaction =
                    { state.interaction with
                        slashIndex = 0
                        slashDismissed = Some text } },
            []

        let (|Unavailable|_|) =
            function
            | ClientEvent.Act action -> CommandAvailability.surfaceReason state action
            | _ -> None

        let hidden = state.interaction.avatar |> Option.exists _.uiHidden

        let (|HiddenInput|_|) =
            function
            | ClientEvent.Act(ClientAction.Avatar _ | ClientAction.PanAvatar _ | ClientAction.EditStagePreferences _ | ClientAction.EnableAvatar _ | ClientAction.DisableAvatar _ | ClientAction.AvatarNotice _ | ClientAction.EnableCompanion _ | ClientAction.ClearStage | ClientAction.RetryFrameCopy | ClientAction.Notice _ | ClientAction.Progress _ | ClientAction.SetExiting _ | ClientAction.RefreshGitBranch | ClientAction.RefreshSelectedSessionMetadata) ->
                None
            | ClientEvent.Act _ when hidden -> Some()
            | _ -> None

        match event with
        | ClientEvent.Act ClientAction.Escape when hidden ->
            act (ClientAction.Avatar(AvatarAction.SetUiHidden false)) state
        | HiddenInput -> state, []
        | Unavailable reason -> finish (actNotice reason)
        | ClientEvent.Act(ClientAction.TypeComposerText _ | ClientAction.InsertComposerBatch _ | ClientAction.PasteComposerText _ | ClientAction.ComposerBackspace | ClientAction.ComposerDelete | ClientAction.ComposerVertical _ as action) when
            state.panel |> Option.exists (fun panel -> panel.name = PanelKind.Help)
            ->
            let dismissed = act ClientAction.ClosePanel state

            if state.coveredPanels.IsEmpty then
                dismissed |> thenAct action
            else
                dismissed
        | ClientEvent.Act(ClientAction.ComposerEnter | ClientAction.ComposerTab) when
            state.panel |> Option.exists (fun panel -> panel.name = PanelKind.Help)
            ->
            act ClientAction.ClosePanel state
        | ClientEvent.Act(ClientAction.PanelGesture(scope, actions)) ->
            if state.panel |> Option.exists (fun panel -> panel.scope = scope) then
                ((state, []), actions)
                ||> List.fold (fun current action -> thenAct action current)
            else
                state, []
        | ClientEvent.Act(ClientAction.OpenBrowserSession id) ->
            match state.panel with
            | Some({ state = PanelState.Workspace browser } as panel) when
                WorkspacePanel.canOpenSession id state panel browser
                ->
                act (ClientAction.SelectSession id) state
            | _ -> state, []
        | ClientEvent.Act(ClientAction.AcceptOmni target) ->
            state.interaction.omniPalette
            |> Option.bind (fun palette -> choice target (CommandSuggestions.omni palette state))
            |> Option.map (fun suggestion -> runChoice suggestion (act ClientAction.CloseOmniPalette state))
            |> Option.defaultValue (state, [])
        | ClientEvent.Act(ClientAction.AcceptSlash action) ->
            CommandSuggestions.slash state
            |> Option.bind (choice (Some action))
            |> Option.map acceptSlash
            |> Option.defaultValue (state, [])
        | ClientEvent.Act(ClientAction.Escape | ClientAction.ComposerDismiss | ClientAction.HandleInterrupt) when
            state.interaction.historySearch.IsSome
            ->
            finish (fun state -> cancelPromptSearch state, [])
        | ClientEvent.Act ClientAction.SearchPromptHistory ->
            match state.interaction.historySearch with
            | Some _ -> act (ClientAction.MovePromptSearch -1) state
            | None when state.panel.IsNone && state.activeChannel.IsNone ->
                finish (fun state ->
                    let key = composerKey state
                    let original = composerEditor state
                    let next = updateEditor key (fun _ -> TextEditor()) state
                    let selected = inputHistory (shellMode state) state |> Array.tryHead

                    { next with
                        interaction =
                            { next.interaction with
                                historySearch =
                                    Some
                                        { key = key
                                          original = original
                                          selected = selected } } },
                    [])
            | None -> state, []
        | ClientEvent.Act(ClientAction.MovePromptSearch delta) ->
            finish (fun state ->
                let prompts = promptHistory state
                let index = max 0 (min (prompts.Length - 1) (selectedPrompt state prompts + delta))

                { state with
                    interaction =
                        { state.interaction with
                            historySearch =
                                state.interaction.historySearch
                                |> Option.map (fun search ->
                                    { search with
                                        selected = Array.tryItem index prompts }) } },
                [])
        | ClientEvent.Act ClientAction.ComposerEnter when state.interaction.historySearch.IsSome ->
            act (ClientAction.UsePromptHistory None) state
        | ClientEvent.Act(ClientAction.UsePromptHistory target) ->
            match state.interaction.historySearch with
            | Some search ->
                let prompts = promptHistory state

                let chosen =
                    match target with
                    | Some prompt -> prompts |> Array.tryFind ((=) prompt)
                    | None -> prompts |> Array.tryItem (selectedPrompt state prompts)

                match chosen with
                | Some prompt ->
                    let restored = cancelPromptSearch state

                    let next, effects =
                        act (ClientAction.SetEditor(search.key, search.original.Replace prompt)) restored

                    dismissSlash prompt next |> fst, effects
                | None -> state, []
            | None -> state, []
        | ClientEvent.Act ClientAction.ComposerEnter when state.panel.IsSome && not (referenceOpen state) -> state, []
        | ClientEvent.Act ClientAction.ComposerEnter when CommandSuggestions.setupEnterEligible state ->
            act (ClientAction.OpenPanel PanelKind.QuickSetup) state
        | ClientEvent.Act ClientAction.ComposerEnter ->
            match CommandSuggestions.slash state with
            | Some completion ->
                match CommandCompletion.selected completion with
                | Some suggestion -> acceptSlash suggestion
                | None -> act (ClientAction.Notice "No matching command. Press Esc to send literal text.") state
            | None ->
                match state.panel with
                | Some panel when panel.name = PanelKind.Reference ->
                    match ClientComposer.acceptReference state with
                    | Some action -> act action state
                    | None -> finish actRefreshReferencePaths
                | panel when TerminalLayout.hasDrawer (panel |> Option.map _.name) -> state, []
                | _ when state.interaction.exiting ->
                    act (ClientAction.Notice "Exit is in progress; the draft has been kept.") state
                | _ -> finish actSubmitComposer
        | ClientEvent.Act ClientAction.ComposerTab ->
            match CommandSuggestions.slash state with
            | Some completion ->
                match CommandCompletion.selected completion with
                | Some suggestion ->
                    let completed = "/" + suggestion.name

                    let input = (ClientState.composerEditor state).Text

                    if
                        input = completed
                        || (CommandCompletion.slashArgument input
                            |> Option.exists (fun (_, arg) -> arg <> ""))
                    then
                        acceptSlash suggestion
                    else
                        setComposer ((TextEditor completed).MoveDocumentEnd())
                | None -> state, []
            | None ->
                match state.panel with
                | Some panel when panel.name = PanelKind.Reference ->
                    match ClientComposer.acceptReference state with
                    | Some action -> act action state
                    | None -> state, []
                | _ -> state, [ ClientEffect.FocusNext ]
        | ClientEvent.Act ClientAction.ComposerDismiss ->
            if (CommandSuggestions.slash state).IsNone then
                act ClientAction.Escape state
            else
                let text = (ClientState.composerEditor state).Text

                if text = "/" then
                    setComposer (TextEditor())
                else
                    finish (dismissSlash text)
        | ClientEvent.Act(ClientAction.SetOmniEditor editor) ->
            finish (
                changeOmni (fun palette ->
                    { editor = editor
                      selectedAction =
                        if editor.Text = palette.editor.Text then
                            palette.selectedAction
                        else
                            None })
            )
        | ClientEvent.Act(ClientAction.MoveOmni delta) ->
            finish (
                changeOmni (fun palette ->
                    { palette with
                        selectedAction =
                            CommandSuggestions.omni palette state
                            |> CommandCompletion.move delta
                            |> CommandCompletion.selected
                            |> Option.map _.action })
            )
        | ClientEvent.Act ClientAction.ToggleOmniPalette ->
            act
                (if omniPaletteVisible state then
                     ClientAction.CloseOmniPalette
                 else
                     ClientAction.OpenOmniPalette)
                state
        | ClientEvent.Act ClientAction.OpenOmniPalette ->
            finish (fun state ->
                { state with
                    interaction =
                        { state.interaction with
                            omniPalette = Some(OmniPaletteState.create ())
                            focusIntent = FocusIntent.OmniOpened
                            focusReturns =
                                if omniPaletteVisible state then
                                    state.interaction.focusReturns
                                else
                                    let focus =
                                        FocusReturns.avatarOverlay state.interaction.focusReturns
                                        |> Option.defaultValue state.focusOrigin

                                    FocusReturns.setOmni (Some focus) state.interaction.focusReturns } },
                [])
        | ClientEvent.Act(ClientAction.OpenConversationLink(session, target)) ->
            state,
            [ if session = state.selected then
                  ClientEffect.OpenLink target ]
        | ClientEvent.Act ClientAction.RetryFrameCopy ->
            state,
            [ match state.interaction.frameCopyRetry with
              | Some(target, text) when target = state.active.target -> ClientEffect.CopyFrameText text
              | _ -> () ]
        | ClientEvent.Act ClientAction.CopyComposerSelection ->
            let editor = composerEditor state

            state,
            [ if editor.HasSelection then
                  ClientEffect.Copy(state.active.target, editor.SelectedText) ]
        | ClientEvent.Act(ClientAction.PasteComposerText text) ->
            if text.Length > 262144 then
                act
                    (ClientAction.Notice
                        "Paste exceeds 262,144 characters. Nothing was inserted; add a file reference or paste a smaller excerpt.")
                    state
            else
                let next, effects =
                    if referenceOpen state then
                        act ClientAction.ClosePanel state
                    else
                        state, []

                let before = composerEditor next
                let editor = before.Insert(text.Replace("\r\n", "\n").Replace("\r", "\n"))

                let commandArgument =
                    next.interaction.slashDismissed <> Some before.Text
                    && (CommandCompletion.slashArgument before.Text
                        |> Option.exists (fun (name, _) ->
                            CommandCompletion.slashArgument editor.Text |> Option.exists (fst >> (=) name)))

                let start =
                    if editor.Text.StartsWith("/", StringComparison.Ordinal) && not commandArgument then
                        dismissSlash editor.Text next |> fst, effects
                    else
                        next, effects

                thenAct (ClientAction.SetEditor(composerKey (fst start), editor)) start
        | ClientEvent.Act ClientAction.ComposerBackspace ->
            let editor = composerEditor state

            if shellMode state && editor.Length = 0 && state.interaction.historySearch.IsNone then
                act (ClientAction.SetShellMode false) state
            elif
                editor.Length = 0
                && state.activeChannel.IsNone
                && state.interaction.historySearch.IsNone
            then
                match (conversation state).attachments |> List.tryLast with
                | Some image -> act (ClientAction.RemoveAttachment image.id) state
                | None -> state, []
            else
                setComposer (editor.DeleteBackward())
        | ClientEvent.Act ClientAction.ComposerDelete ->
            let editor = composerEditor state

            if
                editor.Length = 0
                && state.interaction.historySearch.IsNone
                && state.panel.IsNone
                && (state.activeChannel.IsSome
                    || shellMode state
                    || (conversation state).attachments.IsEmpty)
            then
                finish actExitEmptyComposer
            else
                setComposer (editor.DeleteForward())
        | ClientEvent.Act(ClientAction.ComposerVertical(delta, textColumns)) ->
            match CommandSuggestions.slash state with
            | Some _ -> act (ClientAction.MoveSlash delta) state
            | None when referenceOpen state ->
                let candidates = ClientComposer.referenceCandidates state

                match candidates with
                | _ :: _ ->
                    let selected = ClientComposer.referenceSelected state

                    let index =
                        candidates
                        |> List.tryFindIndex (fun path -> Some path = selected)
                        |> Option.defaultValue 0

                    let next = (index + delta + candidates.Length) % candidates.Length

                    let slot =
                        { panel = PanelKind.Reference
                          slot = PanelListSlot.Completion }

                    act
                        (ClientAction.UpdatePanel(PanelOwner.Active, PanelAction.SelectList(slot, candidates[next])))
                        state
                | _ -> state, []
            | None when state.interaction.historySearch.IsSome -> act (ClientAction.MovePromptSearch delta) state
            | None ->
                let editor = composerEditor state
                let rows = EditorLayout.rows editor.Text textColumns true
                let row = EditorLayout.rowOf rows editor.Cursor
                let atTopRow, atBottomRow = row = 0, row = rows.Length - 1

                if (inputNavigation (-delta) atTopRow atBottomRow state).IsSome then
                    finish (actBrowseInput (-delta) atTopRow atBottomRow)
                else
                    setComposer (EditorLayout.moveVertical textColumns true delta false editor)
        | ClientEvent.Act(ClientAction.TypeComposerText part) ->
            if referenceOpen state then
                setComposer ((composerEditor state).Insert part)
            elif TerminalLayout.hasDrawer (state.panel |> Option.map _.name) then
                state, []
            else
                act (ClientAction.InsertComposerText part) state
        | ClientEvent.Act(ClientAction.InsertComposerText part) -> finish (actInsertComposerText part)
        | ClientEvent.Act(ClientAction.InsertComposerBatch text) ->
            if TerminalLayout.hasDrawer (state.panel |> Option.map _.name) then
                state, []
            else
                setComposer ((composerEditor state).Insert text)
        | ClientEvent.Act(ClientAction.NewSession id) -> finish (actNewSession id)
        | ClientEvent.Act(ClientAction.SelectSession id) -> finish (actSelectSession id)
        | ClientEvent.Act ClientAction.RefreshSelectedSessionMetadata -> finish actRefreshSelectedSessionMetadata
        | ClientEvent.Act ClientAction.RefreshGitBranch -> finish refreshGitBranch
        | ClientEvent.Act(ClientAction.VisitSession(session, destination)) ->
            finish (actVisitSession session destination)
        | ClientEvent.Act(ClientAction.OpenPanel name) -> finish (actOpenPanel name)
        | ClientEvent.Act ClientAction.OpenAttention -> finish actOpenAttention
        | ClientEvent.Act(ClientAction.OpenCall callId) -> finish (actOpenCall callId)
        | ClientEvent.Act(ClientAction.InspectConversationItem id) -> finish (actInspectConversationItem id)
        | ClientEvent.Act ClientAction.ForkConversation -> finish actForkConversation
        | ClientEvent.Act(ClientAction.ForkBeforePrompt input) -> finish (actForkBeforePrompt input)
        | ClientEvent.Act ClientAction.ConfirmCloseSession -> finish (actSessionControl ControlRequest.Close)
        | ClientEvent.Act(ClientAction.RewindPrompt input) -> finish (actRewindPrompt input)
        | ClientEvent.Act(ClientAction.SetEditor(key, editor)) -> finish (actSetEditor key editor)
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
        | ClientEvent.Act ClientAction.Reconnect ->
            finish (fun state ->
                state,
                [ if not state.connected then
                      ClientEffect.Reconnect ])
        | ClientEvent.Act ClientAction.ClearStage when hidden -> state, []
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
                                        uiHidden = hidden } } }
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
                                        uiHidden = hidden } } }
                |> resolveOperation ClientOperation.Avatar,
                [])
        | ClientEvent.Act(ClientAction.DisableAvatar problem) -> finish (actDisableAvatar problem)
        | ClientEvent.Act(ClientAction.AvatarNotice text) ->
            finish (fun state ->
                { state with
                    feedback = localFeedback ClientOperation.Avatar text state },
                [])
        | ClientEvent.Act(ClientAction.EditStagePreferences edit) -> finish (actEditStagePreferences edit)
        | ClientEvent.Act(ClientAction.Avatar action) ->
            finish (fun state ->
                let avatar =
                    state.interaction.avatar |> Option.map (AvatarInteraction.update action)

                let hidden = avatar |> Option.exists _.uiHidden

                let intent =
                    if hidden <> (state.interaction.avatar |> Option.exists _.uiHidden) then
                        FocusIntent.StageVisibility hidden
                    else
                        state.interaction.focusIntent

                { state with
                    interaction =
                        { state.interaction with
                            avatar = avatar
                            focusIntent = intent } },
                [])
        | ClientEvent.Act(ClientAction.PanAvatar(width, height, dx, dy)) ->
            finish (fun state ->
                state,
                [ if state.interaction.avatar.IsSome then
                      ClientEffect.PanAvatar(width, height, dx, dy) ])
        | ClientEvent.Act(ClientAction.Reader(key, ReaderAction.JumpToLatest)) when key = state.readerKey ->
            finish actJumpToLatest
        | ClientEvent.Act(ClientAction.Reader(key, action)) ->
            let previous = state.interaction.reader key

            let reader, signals =
                if key = state.readerKey then
                    let layout width height reader =
                        let viewport = ClientChrome.conversationLayout state width height reader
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
                    && panelFree state
                    && (CommandSuggestions.slash state).IsNone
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
        | ClientEvent.Act(ClientAction.SetReader(key, reader)) ->
            finish (fun state ->
                { state with
                    interaction =
                        { state.interaction with
                            readers = state.interaction.readers.Add(key, reader) } },
                [])
        | ClientEvent.Act ClientAction.CloseOmniPalette ->
            finish (fun state ->
                { state with
                    interaction =
                        { state.interaction with
                            omniPalette = None
                            focusIntent = FocusIntent.OmniClosed } },
                [])
        | ClientEvent.Act(ClientAction.MoveSlash delta) ->
            finish (fun state ->
                { state with
                    interaction =
                        { state.interaction with
                            slashIndex = state.interaction.slashIndex + delta } },
                [])
        | ClientEvent.Act(ClientAction.RevealSearchResult id) -> finish (actRevealSearchResult id)
        | ClientEvent.Act ClientAction.ReturnToSearch -> finish actReturnToSearch
        | ClientEvent.Act(ClientAction.UpdatePanel(owner, action)) ->
            finish (fun state ->
                ClientPanelUpdate.update owner action state
                |> (match owner, action with
                    | PanelOwner.Active,
                      (PanelAction.SetField(PanelField.Detail(DetailFieldId.Model ModelField.Provider), _) | PanelAction.SetFieldText(PanelField.Detail(DetailFieldId.Model ModelField.Provider),
                                                                                                                                      _)) ->
                        ClientPanels.update ConfigForms.reconcileSummary
                    | _ -> id),
                [])
        | ClientEvent.Act ClientAction.ClosePanel -> finish closePanel
        | ClientEvent.Act(ClientAction.RetryPending id) -> finish (retryPending id)
        | ClientEvent.Act(ClientAction.RestoreRecovered id) -> finish (restoreRecovered id)
        | ClientEvent.Act(ClientAction.CopyRecovered id) -> finish (copyRecovered id)
        | ClientEvent.Act(ClientAction.RefreshCapabilities(queryText, Some cursor)) ->
            finish (requestCapabilities queryText (Some cursor))
        | ClientEvent.Act(ClientAction.RefreshCapabilities(queryText, None)) -> finish (refreshCapabilities queryText)
        | ClientEvent.Act ClientAction.OpenWorkspaceRooms -> finish (actOpenWorkspace WorkspaceStart.Rooms)
        | ClientEvent.Act ClientAction.OpenWorkspaceSessions -> finish (actOpenWorkspace WorkspaceStart.Sessions)
        | ClientEvent.Act(ClientAction.SearchSessions cursor) -> finish (actSearchSessions cursor)
        | ClientEvent.Act(ClientAction.SearchHistory cursor) -> finish (actSearchHistory cursor)
        | ClientEvent.Act(ClientAction.AppendQuestionAnswer(session, question, text)) ->
            finish (actAppendQuestionAnswer session question text)
        | ClientEvent.Act(ClientAction.SubmitQuestionAnswer(session, question)) ->
            finish (fun state ->
                let text = ClientEditors.text (answerEditorKey session question state) "" state

                actAnswerQuestion session question text state)
        | ClientEvent.Act ClientAction.SubmitSessionTitle -> finish actSubmitSessionTitle
        | ClientEvent.Act(ClientAction.OpenLink target) -> finish (fun state -> state, [ ClientEffect.OpenLink target ])
        | ClientEvent.Act ClientAction.OpenModelSettings -> finish actOpenModelSettings
        | ClientEvent.Act ClientAction.ReloadSettings ->
            finish (querySettings RequestContext.Default SettingsRequest.Reload)
        | ClientEvent.Act(ClientAction.OpenAvatarSettings field) -> finish (actOpenAvatarSettings field)
        | ClientEvent.Act(ClientAction.Detail action) -> finish (ClientDetails.act action)
        | ClientEvent.Act(ClientAction.Channel action) -> finish (ClientChannelDetails.act action)
        | ClientEvent.Act(ClientAction.OpenChannelSession sid) -> finish (ClientChannels.openSession sid)
        | ClientEvent.Act ClientAction.ReturnToRoomOrParent -> finish ClientNavigation.back
        | ClientEvent.Act(ClientAction.Navigate direction) -> finish (ClientNavigation.spatial direction)
        | ClientEvent.Act ClientAction.PostRoomNote when panelFree state && state.interaction.historySearch.IsNone ->
            finish (ClientChannels.post DeliveryIntent.NoteOnly)
        | ClientEvent.Act ClientAction.PostRoomNote -> state, []
        | ClientEvent.Act ClientAction.ChannelContinue -> finish ClientChannels.continueRoom
        | ClientEvent.Act(ClientAction.OpenRoomQuestion sid) -> finish (ClientChannels.openQuestion sid)
        | ClientEvent.Act(ClientAction.SelectRoomAnswer(sid, question, value)) ->
            finish (ClientChannels.selectAnswer sid question value)
        | ClientEvent.Act(ClientAction.ChannelQuestion delta) -> finish (ClientChannels.stepQuestion delta)
        | ClientEvent.Act(ClientAction.StepSetupDialect delta) -> finish (QuickSetup.step delta)
        | ClientEvent.Act ClientAction.SaveQuickSetup -> finish QuickSetup.save
        | ClientEvent.Act ClientAction.RefreshAvailableModels ->
            finish (fun state -> ClientPanels.update (fun panel -> { panel with availableModels = None }) state, [])
        | ClientEvent.Act(ClientAction.SelectSetupModel slug) -> finish (QuickSetup.selectModel slug)
        | ClientEvent.Act(ClientAction.FocusPanelFilter _)
        | ClientEvent.Act(ClientAction.FocusPanelList _) -> finish (fun state -> state, [])
        | ClientEvent.Act(ClientAction.ModelPicker action) -> finish (actModelPicker action)
        | ClientEvent.Act ClientAction.BrowseTools -> finish actBrowseTools
        | ClientEvent.Act(ClientAction.BrowseSetting field) -> finish (ClientPathPicker.openSetting field)
        | ClientEvent.Act(ClientAction.PathPicker action) -> finish (ClientPathPicker.act action)
        | ClientEvent.Act(ClientAction.OpenSettingChoice field) -> finish (openSettingChoice field)
        | ClientEvent.Act(ClientAction.ChoicePicker action) -> finish (actChoicePicker action)
        | ClientEvent.Act ClientAction.SubmitBackdropDim -> finish submitBackdropDim
        | ClientEvent.Act(ClientAction.StepSetting(field, delta)) -> finish (actStepSetting field delta)
        | ClientEvent.Act ClientAction.SearchCapabilities ->
            finish (fun state -> refreshCapabilities ((pageText PanelField.CapabilityQuery "" state).Trim()) state)
        | ClientEvent.Act(ClientAction.ToggleTodo session) ->
            if
                (selectedSession state
                 |> Option.exists (fun selected -> selected.session = session))
                && not (ClientComposer.todos state).IsEmpty
                && ClientComposer.todoVisible state
            then
                finish actToggleTodo
            else
                state, []
        | ClientEvent.Act(ClientAction.ToggleTool tool) -> finish (actToggleTool tool)
        | ClientEvent.Act ClientAction.StartEmptyDraftTools -> finish actStartEmptyDraftTools
        | ClientEvent.Act(ClientAction.AnswerQuestion(session, question, text)) ->
            finish (actAnswerQuestion session question text)
        | ClientEvent.Act(ClientAction.LoadHistory(cursor, around)) -> finish (actLoadHistory cursor around)
        | ClientEvent.Act(ClientAction.LoadRecordText(displayId, field)) ->
            finish (ClientReads.loadText displayId field)
        | ClientEvent.Act(ClientAction.ToggleDetails id) -> finish (actToggleDetails id)
        | ClientEvent.Act(ClientAction.SetBinding(workdir, model, effort)) ->
            finish (actSetBinding workdir model effort)
        | ClientEvent.Act(ClientAction.SetShellMode enabled) -> finish (actSetShellMode enabled)
        | ClientEvent.Act(ClientAction.SetShellSharing enabled) ->
            finish (fun state -> change state.selected (fun v -> { v with shareShell = enabled }) state, [])
        | ClientEvent.Act(ClientAction.CompactContext focus) ->
            finish (actSessionControl (fun id -> ControlRequest.Compact(id, focus)))
        | ClientEvent.Act(ClientAction.AskSideQuestion "") -> setComposer ((TextEditor "/btw ").MoveDocumentEnd())
        | ClientEvent.Act(ClientAction.AskSideQuestion question) -> finish (actSideQuestion question)
        | ClientEvent.Act ClientAction.CyclePermissionMode -> finish actCyclePermissionMode
        | ClientEvent.Act ClientAction.TogglePlanMode -> finish actTogglePlanMode
        | ClientEvent.Act ClientAction.StopAgent -> finish actStopAgent
        | ClientEvent.Act(ClientAction.CompleteReference path) -> finish (actCompleteReference path)
        | ClientEvent.Act(ClientAction.CopySelection key) ->
            finish (fun state ->
                match state.interaction.readers.TryFind key with
                | Some reader when reader.SelectedText <> "" ->
                    { state with pendingCopy = None }, [ ClientEffect.CopySelection(key, reader) ]
                | _ -> state, [])
        | ClientEvent.Act ClientAction.CopyLatest -> finish actCopyLatest
        | ClientEvent.Act(ClientAction.CopyItem(displayId, field)) -> finish (ClientReads.copyItem displayId field)
        | ClientEvent.Act(ClientAction.Copy text) ->
            finish (fun state -> { state with pendingCopy = None }, [ ClientEffect.Copy(state.active.target, text) ])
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
                ClientPanels.showConversation next, effects)
        | ClientEvent.Act(ClientAction.FocusRegion _) -> finish (fun state -> state, [])
        | ClientEvent.Act ClientAction.Quit -> finish actQuit
        | ClientEvent.Act(ClientAction.Leave stop) -> finish (actLeave stop)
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
        | ClientEvent.PathsFound(id, paths) -> finish (pathsFound id paths)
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
        | ClientEvent.PathPickerRead(id, result) -> finish (ClientPathPicker.received id result)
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
                dispatch (fun action -> navigationEvent <- action) event state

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
