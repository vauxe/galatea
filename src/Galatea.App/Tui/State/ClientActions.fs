namespace Galatea.Tui

open System
open System.Text
open Galatea.Protocol
open Galatea.Terminal

module internal ClientActions =
    open ClientConversations
    open ClientRequests
    open ClientState
    open ClientDrafts
    open ClientNotifications

    let actNotice text (state: ClientSnapshot) =
        let operation =
            if state.activeChannel.IsSome then
                ClientOperation.ChannelManagement
            else
                ClientOperation.Notice

        { state with
            feedback = localFeedback operation text state },
        []

    let actDisableAvatar problem (state: ClientSnapshot) =
        let next =
            { state with
                interaction =
                    { state.interaction with
                        avatar = state.interaction.avatar |> Option.filter _.uiHidden } }

        { next with
            feedback = localFeedback ClientOperation.Avatar problem next },
        []

    let actSubmitSessionTitle (state: ClientSnapshot) =
        let fallback =
            selectedSession state |> Option.bind _.title |> Option.defaultValue ""

        rename (panelText PanelField.SessionTitle fallback state) state

    let actSelectSession id (state: ClientSnapshot) = selectSession true id state

    let actRefreshSelectedSessionMetadata (state: ClientSnapshot) =
        refreshSelectedSessionMetadata true state

    let actNewSession id (state: ClientSnapshot) =
        let id, state =
            if String.IsNullOrWhiteSpace id then
                requestId state
            else
                id, state

        let selectionChanged = id <> state.selected

        let next =
            { state with
                active = ActiveSurface.Session id
                interaction =
                    { state.interaction with
                        focusIntent = FocusIntent.Composer }
                lastSession = id
                channelReturn = None
                conversations = state.conversations.Add(id, draft state state.workdir)
                presentationUpdates = state.presentationUpdates.Add id
                feedback = { state.feedback with progress = None } }
            |> ClientPanels.showConversation

        let configured, effects = queryConfiguration next

        if selectionChanged then
            { configured with
                feedback =
                    { configured.feedback with
                        actionOwner = None } },
            effects
        else
            configured, effects

    let actQuerySessions query (state: ClientSnapshot) =
        let id, next = requestId state
        sendRequest RequestContext.Default (Request.Sessions(id, query)) next

    let actSearchSessions cursor (state: ClientSnapshot) =
        match state.panel with
        | Some({ state = PanelState.Sessions browser } as panel) when
            browser.deletion.IsNone
            && (cursor
                |> Option.forall (fun value -> sessionSearchCursor panel browser = Some value))
            ->
            actQuerySessions
                { sessionQuery panel with
                    cursor = cursor }
                state
        | _ -> state, []

    let actRefreshCapabilities queryText (cursor: string option) (state: ClientSnapshot) =
        let state =
            resolveLocal (ClientOperation.Settings SettingsOperation.Capabilities) state

        match (conversation state).session with
        | None ->
            let view =
                { query = queryText
                  entries = []
                  cursor = None
                  sessionId = ""
                  status = CapabilityStatus.Unavailable
                  notice = Some "Send a message to start this chat and see its tools." }

            change
                state.selected
                (fun conversation ->
                    { conversation with
                        capabilities = Some view })
                state,
            []
        | Some session ->
            let previous = (conversation state).capabilities

            if
                cursor.IsSome
                && (previous
                    |> Option.exists (fun view ->
                        view.sessionId <> session
                        || view.query <> queryText
                        || view.cursor <> cursor
                        || view.status <> CapabilityStatus.Ready))
            then
                { state with
                    feedback =
                        localFeedback
                            (ClientOperation.Settings SettingsOperation.Capabilities)
                            "Tool list changed. Refresh to update."
                            state },
                []
            else
                let view =
                    { query = queryText
                      entries =
                        previous
                        |> Option.filter (fun view -> view.sessionId = session && view.query = queryText)
                        |> Option.map _.entries
                        |> Option.defaultValue []
                      cursor = cursor
                      sessionId = session
                      status = CapabilityStatus.Loading
                      notice = Some "Refreshing tools…" }

                let next =
                    change
                        state.selected
                        (fun conversation ->
                            { conversation with
                                capabilities = Some view })
                        state

                let request =
                    SettingsRequest.Capabilities
                        { session_id = session
                          query = queryText
                          page_size = 30
                          cursor = cursor }

                querySettings RequestContext.Default request next

    let private clearOmniPalette (state: ClientSnapshot) =
        if
            state.interaction.omniPalette.IsNone
            && (FocusReturns.omni state.interaction.focusReturns).IsNone
        then
            state
        else
            { state with
                interaction =
                    { state.interaction with
                        omniPalette = None
                        focusReturns = FocusReturns.setOmni None state.interaction.focusReturns } }

    let private referenceQuery start (editor: TextEditor) =
        if editor.Cursor <= start || start >= editor.Length || editor.Text[start] <> '@' then
            None
        else
            let query = editor.Text.Substring(start + 1, editor.Cursor - start - 1)

            if query |> Seq.exists Char.IsWhiteSpace then
                None
            else
                Some query

    let actRefreshReferencePaths (state: ClientSnapshot) =
        match state.panel, state.interaction.referenceOrigin with
        | Some { state = PanelState.Reference _ }, Some(target, start) when target = state.selected ->
            let editor = composerEditor state

            match referenceQuery start editor with
            | Some query -> searchPaths 0 query state
            | None -> state, []
        | _ -> state, []

    let private clearPanelFeedback name (state: ClientSnapshot) =
        let panelChanged = state.panel |> Option.map _.name <> Some name

        if panelChanged && (ClientFeedback.actionTransient state.feedback).IsSome then
            { state with
                feedback = { state.feedback with progress = None } }
        else
            state

    let private openPanel openPage (page: PanelState) (state: ClientSnapshot) =
        let name = page.kind

        let state =
            match name, state.active with
            | (PanelKind.Settings | PanelKind.QuickSetup), ActiveSurface.Channel _ ->
                { state with
                    active = ActiveSurface.Session state.lastSession
                    channelReturn = None
                    interaction =
                        { state.interaction with
                            focusIntent = FocusIntent.Composer } }
                |> ClientPanels.showConversation
            | _ -> state

        let state = clearPanelFeedback name state

        let page =
            if name = PanelKind.Question then
                let question =
                    match state.active with
                    | ActiveSurface.Channel _ ->
                        channelQuestions state
                        |> List.tryHead
                        |> Option.map (fun (_, _, question) -> question)
                    | ActiveSurface.Session _ -> selectedSession state |> Option.bind _.question

                PanelState.Question question
            elif name = PanelKind.Diagnostics then
                let inspection =
                    state.panel
                    |> Option.map _.inspection
                    |> Option.defaultValue ItemInspectionState.empty

                PanelState.Diagnostics inspection
            else
                page

        let next =
            match state.panel with
            | Some panel when panel.name = name && panel.owner = state.selected ->
                match page with
                | PanelState.Question _ -> ClientPanels.update (fun panel -> { panel with state = page }) state
                | _ -> state
            | _ -> openPage page state

        let next = clearOmniPalette next

        match next.panel with
        | None -> next, []
        | Some panel ->
            match name with
            | PanelKind.Sessions ->
                let query = sessionQuery panel
                actQuerySessions query next
            | PanelKind.QuickSetup
            | PanelKind.Settings
            | PanelKind.ModelPicker when next.connected ->
                let request = SettingsRequest.Get None
                querySettings (RequestContext.SettingsRead panel.name) request next
            | PanelKind.Status when next.connected ->
                let id, next = requestId next
                sendRequest RequestContext.Default (Request.HostStatus id) next
            | PanelKind.Context -> requestContext next
            | PanelKind.Channels when next.connected -> ClientChannels.list None next
            | PanelKind.Profiles -> listProfiles next
            | PanelKind.Rewind -> history false next.selected None None next
            | PanelKind.Tools ->
                let query = (ClientEditors.pageText panel PanelField.CapabilityQuery "").Trim()
                actRefreshCapabilities query None next
            | PanelKind.Reference -> actRefreshReferencePaths next
            | _ -> next, []

    let actOpenPanel name (state: ClientSnapshot) =
        match PanelState.tryCreate name with
        | None -> state, []
        | Some page ->
            let state =
                match state.panel with
                | Some { state = PanelState.Sessions browser } when name = PanelKind.Sessions && browser.attentionOnly ->
                    ClientPanels.openPanel page state
                | _ -> state

            openPanel ClientPanels.openPanel page state

    let actOpenModelPicker destination state =
        let settings =
            state.panel
            |> Option.bind _.settings
            |> Option.orElse state.conversationDefaults

        let state =
            ClientPanels.update
                (fun panel ->
                    match panel.state with
                    | PanelState.ModelPicker(_, settings, effort, customProvider) ->
                        { panel with
                            state = PanelState.ModelPicker(destination, settings, effort, customProvider) }
                    | _ -> panel)
                state

        openPanel ClientPanels.openPanel (PanelState.ModelPicker(destination, settings, None, None)) state

    let actOpenModelSettings = actOpenModelPicker ModelPickerDestination.Interactive

    let actOpenAvatarSettings field state =
        let next, effects = actOpenPanel PanelKind.Settings state

        let next =
            next
            |> ClientPanelUpdate.update PanelOwner.Active (PanelAction.SetFieldText(PanelField.SettingsFilter, ""))
            |> ClientPanelUpdate.update PanelOwner.Active PanelAction.ClearSelectedField

        let key =
            { panel = PanelKind.Settings
              slot = PanelListSlot.SettingsFields }

        ClientPanels.update (PanelInteraction.update (PanelAction.SelectList(key, (PanelField.Avatar field).key))) next,
        effects

    let actBrowseTools state =
        match state.panel with
        | Some { state = PanelState.Settings _ } ->
            let field = PanelField.Session SettingField.Tools

            state
            |> ClientPanelUpdate.update
                PanelOwner.Active
                (PanelAction.SelectList(
                    { panel = PanelKind.Settings
                      slot = PanelListSlot.SettingsFields },
                    field.key
                ))
            |> actOpenPanel PanelKind.Tools
        | Some { state = PanelState.Context _ } -> actOpenPanel PanelKind.Tools state
        | _ -> state, []

    let actOpenAttention (state: ClientSnapshot) =
        match state.panel |> Option.bind _.sessions with
        | Some browser when browser.attentionOnly ->
            openPanel ClientPanels.openPanel (PanelState.Sessions browser) state
        | _ ->
            let page =
                PanelState.Sessions
                    { SessionBrowserState.Empty with
                        attentionOnly = true }

            ClientPanels.openPanel page state |> openPanel ClientPanels.openPanel page

    let actOpenCall callId (state: ClientSnapshot) =
        match state.panel with
        | Some { state = PanelState.Call selected } when selected = callId -> state, []
        | _ ->
            state
            |> clearPanelFeedback PanelKind.Call
            |> ClientPanels.openPanel (PanelState.Call callId)
            |> clearOmniPalette,
            []

    let actVisitSession session destination (state: ClientSnapshot) =
        let covered = ClientPanels.cover state
        let selected, firstEffects = actSelectSession session covered

        let selected =
            { selected with
                coveredPanels = covered.coveredPanels
                interaction =
                    { selected.interaction with
                        focusReturns =
                            if selected.active <> covered.active then
                                FocusReturns.setSurface None covered.interaction.focusReturns
                            else
                                covered.interaction.focusReturns } }
            |> ClientPanels.restoreReaders covered

        let arrived, nextEffects =
            match destination with
            | SessionDestination.Panel panel -> actOpenPanel panel selected
            | SessionDestination.Call call -> actOpenCall call selected

        arrived, firstEffects @ nextEffects

    let actLoadHistory cursor around (state: ClientSnapshot) =
        let view = conversation state

        match around, view.historyRequest with
        | _ when rewindBusy state -> state, []
        | Some target, Some(_, activeAround) when view.session.IsSome && state.connected ->
            change
                state.selected
                (fun value ->
                    { value with
                        desiredHistoryTarget = if activeAround = Some target then None else Some target
                        reveal = if activeAround = Some target then Some target else None })
                state,
            []
        | _ -> history true state.selected cursor around state

    let actSearchHistory cursor (state: ClientSnapshot) =
        readHistory
            { ConversationQuery.empty with
                query = Some(pageText PanelField.Query "" state)
                cursor = cursor }
            state

    let actRevealSearchResult id (state: ClientSnapshot) =
        let reader = state.interaction.reader (ReaderKey.Conversation state.selected)

        let returning =
            { target = state.selected
              bookmark = reader.Bookmark()
              expanded = (conversation state).expanded }

        let next = ClientPanels.cover state

        actLoadHistory
            None
            (Some id)
            { next with
                interaction =
                    { next.interaction with
                        focusReturns = FocusReturns.setSearch (Some returning) next.interaction.focusReturns } }

    let actReturnToSearch (state: ClientSnapshot) =
        match FocusReturns.search state.interaction.focusReturns with
        | Some returning when returning.target = state.selected ->
            let next =
                state
                |> change returning.target (fun view ->
                    { view with
                        expanded = returning.expanded })
                |> ClientPanels.pop

            let reader = next.interaction.reader (ReaderKey.Conversation returning.target)

            { next with
                interaction =
                    { next.interaction with
                        readers =
                            next.interaction.readers.Add(
                                ReaderKey.Conversation returning.target,
                                reader.RestoreBookmark returning.bookmark
                            )
                        focusReturns = FocusReturns.setSearch None next.interaction.focusReturns } },
            []
        | _ -> state, []

    let actRewindPrompt input (state: ClientSnapshot) =
        match pendingRewind state with
        | Some(pending, draft) when draft.input = input ->
            sendAs pending.target (state.panel |> Option.map _.scope) pending.context pending.request state
        | Some _ ->
            { state with
                feedback =
                    localFeedback
                        ClientOperation.Control
                        "Finish the current prompt edit before selecting another turn."
                        state },
            []
        | None ->
            match (conversation state).session with
            | Some session when not (rewindBusy state) ->
                let id, next = requestId state

                let version =
                    state.interaction.editors.TryFind(EditorKey.composer state.selected false)
                    |> Option.map (fun editor -> editor.Version, editor.Text)
                    |> Option.defaultValue (0L, "")

                sendAs
                    state.selected
                    (state.panel |> Option.map _.scope)
                    (RequestContext.PrepareRewind(fst version, snd version))
                    (Request.ReadHistory(
                        id,
                        { session = session
                          view = HistoryReadView.InputDraft(RecordId.create input) }
                    ))
                    next
            | _ -> state, []

    let actForkConversation (state: ClientSnapshot) =
        match (conversation state).session with
        | _ when rewindBusy state -> state, []
        | None ->
            let notice = "Send a message before creating a fork."
            actNotice notice state
        | Some session ->
            match pendingFork session state with
            | Some pending -> sendAs pending.target None pending.context pending.request state
            | None ->
                sendControl (fun _ -> ControlRequest.Fork(session, "fork-" + (requestId state |> fst), None)) state

    let actForkBeforePrompt input state =
        if rewindBusy state then
            state, []
        else
            let selector = "fork-" + (requestId state |> fst)
            sendControl (fun session -> ControlRequest.Fork(session, selector, Some input)) state

    let actBacktrackEscape (state: ClientSnapshot) =
        if not (canBacktrack state) || state.panel.IsSome then
            { state with
                interaction =
                    { state.interaction with
                        backtrackPrimed = false } },
            []
        elif state.interaction.backtrackPrimed then
            actOpenPanel PanelKind.Rewind state
        else
            { state with
                interaction =
                    { state.interaction with
                        backtrackPrimed = true } },
            []

    let actJumpToLatest (state: ClientSnapshot) =
        let rKey = state.readerKey

        let reader = (state.interaction.reader rKey).JumpToLatest()

        let next =
            { state with
                interaction =
                    { state.interaction with
                        readers = state.interaction.readers.Add(rKey, reader) } }

        (match state.active with
         | ActiveSurface.Channel _ -> next
         | ActiveSurface.Session key ->
             next
             |> change key (fun view ->
                 { view with
                     reveal = None
                     desiredHistoryTarget = None }))
        |> ClientPanels.showConversation,
        []

    let actAppendQuestionAnswer question text (state: ClientSnapshot) =
        let field = PanelField.QuestionAnswer question

        let owner =
            ClientChannels.currentQuestion state
            |> Option.map (fun (sid, _, _) -> sid)
            |> Option.defaultValue state.selected

        let editor = ClientEditors.panelEditor owner field "" state

        ClientPanelUpdate.update
            (PanelOwner.Conversation owner)
            (PanelAction.SetField(field, editor.Replace(editor.Text + text)))
            state,
        []

    let actAnswerQuestion session question text (state: ClientSnapshot) =
        let current =
            match state.active with
            | ActiveSurface.Channel _ ->
                channelQuestions state
                |> List.exists (fun (sid, _, current) -> sid = session && current.id = question)
            | ActiveSurface.Session _ ->
                selectedSession state
                |> Option.exists (fun value ->
                    value.session = session
                    && (value.question |> Option.exists (fun value -> value.id = question)))

        let operation =
            if state.activeChannel.IsSome then
                ClientOperation.ChannelAnswer
            else
                ClientOperation.Answer

        if not current then
            { state with
                feedback = localFeedback operation "This question was already resolved." state },
            []
        elif
            String.IsNullOrWhiteSpace text
            || int64 (Encoding.UTF8.GetByteCount text) > ClientLimits.maxMessageUtf8Bytes
        then
            { state with
                feedback = localFeedback operation "Enter a nonempty answer within the message size limit." state },
            []
        elif
            state.pending
            |> Map.exists (fun _ pending ->
                match pending.request with
                | Request.Answer(_, sid, number, _) -> sid = session && number = question
                | _ -> false)
        then
            state, []
        else
            let state =
                ClientEditors.setPanelText (answerOwner session state) (PanelField.QuestionAnswer question) text state

            let id, next = requestId state
            let request = Request.Answer(id, session, question, text)

            match state.active with
            | ActiveSurface.Session _ -> sendRequest RequestContext.Default request next
            | ActiveSurface.Channel cid -> sendAs cid None (RequestContext.ChannelAnswer cid) request next

    let actInspectConversationItem id (state: ClientSnapshot) =
        let reader = state.interaction.reader (ReaderKey.Conversation state.selected)

        let item = (conversation state).items.TryFind id

        let text =
            if reader.SelectedText <> "" then
                reader.SelectedText
            else
                match reader.Entries |> List.tryFind (fun entry -> entry.id = id) with
                | Some entry when entry.kind = TranscriptKind.Tool ->
                    let displayed =
                        TranscriptState()
                            .SetEntries([ { entry with expanded = true } ])
                            .BeginSelection({ entryId = id; offset = 0 })
                            .ExtendSelection(
                                { entryId = id
                                  offset = entry.text.Length }
                            )

                    displayed.SelectedText
                | _ -> item |> Option.map _.text |> Option.defaultValue ""

        let previous =
            state.panel
            |> Option.map _.inspection
            |> Option.defaultValue ItemInspectionState.empty

        let inspection =
            { itemId = id
              text = text
              fromSelection = reader.SelectedText <> ""
              codeBlock = reader.CodeBlockAtCursor
              selectedPartIndex =
                if id = previous.itemId then
                    previous.selectedPartIndex
                else
                    None }

        state
        |> clearPanelFeedback PanelKind.Item
        |> ClientPanels.openPanel (PanelState.Item inspection)
        |> clearOmniPalette,
        []

    let actToggleDetails id (state: ClientSnapshot) =
        let next =
            change
                state.selected
                (fun v ->
                    { v with
                        expanded =
                            if v.expanded.Contains id then
                                v.expanded.Remove id
                            else
                                v.expanded.Add id })
                state

        let view = conversation next

        match view.items.TryFind id with
        | Some value when
            view.expanded.Contains id
            && value.availability = Some ContentAvailability.Chunked
            ->
            let field = ClientItem.textField value
            ClientReads.loadText id field next
        | _ -> next, []

    let private copyLatestSession (state: ClientSnapshot) =
        let latest =
            ConversationItems.ordered (conversation state)
            |> List.tryFindBack (fun i -> i.kind = ItemKind.Assistant && i.state = ItemState.Complete)

        match latest with
        | Some reply -> ClientReads.copyItem reply.id (CopyContent.Record RecordField.Text) state
        | None ->
            { state with
                pendingCopy = None
                feedback = localFeedback ClientOperation.Copy "No completed reply is available to copy." state },
            []

    let actCopyLatest (state: ClientSnapshot) =
        match state.active with
        | ActiveSurface.Session _ -> copyLatestSession state
        | ActiveSurface.Channel _ ->
            let latest =
                (state.interaction.reader state.readerKey).Entries
                |> List.tryFindBack (fun e -> e.kind = TranscriptKind.AssistantMessage && e.complete)

            match latest with
            | Some reply -> { state with pendingCopy = None }, [ ClientEffect.Copy(state.active.target, reply.text) ]
            | None -> validationFailed ClientOperation.Copy "No completed reply is available to copy." state

    let actBrowseInput direction (state: ClientSnapshot) =
        match inputNavigation direction state with
        | None -> state, []
        | Some(key, entries, index) ->
            let next =
                updateEditor key (fun editor -> editor.Replace(if index < 0 then "" else entries[index])) state

            if index < 0 then
                next, []
            else
                { next with
                    interaction =
                        { next.interaction with
                            historyPositions = next.interaction.historyPositions.Add(key, (entries, index)) } },
                []

    let actSetEditor key editor (state: ClientSnapshot) =
        let previousText =
            state.interaction.editors.TryFind key
            |> Option.map _.Text
            |> Option.defaultValue ""

        let next = updateEditor key (fun _ -> editor) state

        let next =
            if previousText = editor.Text then
                next
            else
                { next with
                    interaction =
                        { next.interaction with
                            slashIndex = 0
                            slashDismissed =
                                if editor.Text.StartsWith("/", StringComparison.Ordinal) then
                                    next.interaction.slashDismissed |> Option.filter ((=) editor.Text)
                                else
                                    None } }

        match next.interaction.referenceOrigin, next.panel with
        | Some(target, start), Some panel when
            panel.name = PanelKind.Reference
            && target = next.selected
            && key = composerKey next
            ->
            match referenceQuery start editor with
            | None ->
                closePanel
                    { next with
                        interaction =
                            { next.interaction with
                                referenceOrigin = None } }
            | Some query when panel.referenceSearch |> Option.exists (fun search -> search.query = query) -> next, []
            | Some query -> searchPaths 120 query next
        | _ -> next, []

    let actOpenExternalEditor (state: ClientSnapshot) =
        match externalEditorReason state with
        | Some reason -> actNotice reason state
        | None ->
            let key = composerKey state
            let editor = composerEditor state
            let extension = if shellMode state then ".sh" else ".md"

            ClientEditors.set key editor { state with pendingCopy = None },
            [ ClientEffect.OpenExternalEditor(ExternalEditTarget.Composer key, editor.Version, editor.Text, extension) ]

    let actOpenPanelExternalEditor field (state: ClientSnapshot) =
        match state.panel with
        | Some panel when panel.request.IsSome ->
            actNotice "Wait for the current request to finish before opening $EDITOR." state
        | Some panel when
            (panelMultilineFields panel |> List.contains field)
            && not state.interaction.exiting
            ->
            let editor = ClientEditors.pageEditor panel field ""

            let extension =
                match field with
                | PanelField.Detail(DetailFieldId.Instructions | DetailFieldId.Profile ProfileField.SystemPrompt) ->
                    ".md"
                | _ -> ".txt"

            ClientPanelUpdate.update
                PanelOwner.Active
                (PanelAction.SetField(field, editor))
                { state with pendingCopy = None },
            [ ClientEffect.OpenExternalEditor(
                  ExternalEditTarget.Panel(panel.scope, field),
                  editor.Version,
                  editor.Text,
                  extension
              ) ]
        | _ -> state, []

    let externalEditFinished target version (result: Result<string, string>) (state: ClientSnapshot) =
        let notice text state =
            { state with
                feedback = ClientFeedback.progress text state.feedback }

        let panelNotice text state =
            { state with
                feedback = localFeedback ClientOperation.Notice text state }

        match target with
        | ExternalEditTarget.Panel(scope, field) ->
            match result with
            | Error reason -> panelNotice reason state, []
            | Ok text ->
                match state.panel with
                | Some panel when
                    panel.scope = scope
                    && panel.request.IsNone
                    && (panel.editors.TryFind field
                        |> Option.exists (fun editor -> editor.Version = version))
                    ->
                    let next =
                        ClientPanels.update
                            (fun panel ->
                                { panel with
                                    editors = panel.editors.Add(field, TextEditor text) })
                            state

                    let terminal =
                        { next.interaction.terminal with
                            FocusedKey = PanelControlKey.entry panel.name field
                            FocusedRegion = FocusRegion.Panel.key }

                    let next =
                        { next with
                            interaction =
                                { next.interaction with
                                    terminal = terminal } }

                    notice "Form updated from external editor." next, []
                | _ ->
                    let id, next = requestId state

                    ClientDrafts.retain id state.active (TextEditor text) [] AdmissionState.NotSent next
                    |> panelNotice "Panel changed while editing; edited text saved to Alerts",
                    []
        | ExternalEditTarget.Composer key ->
            match result, state.interaction.editors.TryFind key with
            | Error reason, _ -> notice reason state, []
            | Ok text, _ when int64 (System.Text.Encoding.UTF8.GetByteCount text) > ClientLimits.maxMessageUtf8Bytes ->
                notice "External editor draft exceeds the message byte limit. Draft unchanged." state, []
            | Ok text, Some editor when editor.Version = version ->
                let text = text.Replace("\r\n", "\n").Replace('\r', '\n')

                if editor.Text = text then
                    state, []
                else
                    let next, effects = actSetEditor key (editor.Replace text) state
                    notice "Draft updated from external editor." next, effects
            | Ok _, _ -> notice "The draft changed while the editor was open. Kept the current draft." state, []

    let actSetShellMode enabled (state: ClientSnapshot) =
        let next =
            change state.selected (fun view -> { view with shellMode = enabled }) state

        { next with
            interaction =
                { next.interaction with
                    focusIntent = FocusIntent.ComposerMode } },
        []

    /// Replaces the `@query` being typed with `@path `; the agent reads the file itself.
    let actCompleteReference path (state: ClientSnapshot) =
        match state.interaction.referenceOrigin, state.panel with
        | Some(target, start), Some { state = PanelState.Reference _ } when target = state.selected ->
            let key = composerKey state
            let editor = state.interaction.editor key

            if start < editor.Length && start <= editor.Cursor then
                let completed =
                    ((editor.SetCursor start).SetCursor(editor.Cursor, true)).Insert("@" + path + " ")

                actSetEditor key completed state
            else
                state, []
        | _ -> state, []

    let actInsertComposerText part (state: ClientSnapshot) =
        let shell = shellMode state
        let key = composerKey state

        let editor = state.interaction.editor key

        let position = editor.Cursor
        let before = editor.Text.Substring(0, position)

        let canComplete =
            not editor.HasSelection
            && not shell
            && (position = 0 || Char.IsWhiteSpace before[before.Length - 1])
            && before.Split("```").Length % 2 = 1
            && before.Split('`').Length % 2 = 1

        if part = "!" && position = 0 && not shell then
            match state.active with
            | ActiveSurface.Channel _ -> actNotice "Available in a private Session." state
            | ActiveSurface.Session _ -> actSetShellMode true state
        else
            let inserted = editor.Insert part

            let next, effects = actSetEditor key inserted state

            if part = "@" && canComplete then
                let next =
                    { next with
                        interaction =
                            { next.interaction with
                                referenceOrigin = Some(next.selected, position) } }

                let next, opening = actOpenPanel PanelKind.Reference next

                next, effects @ opening
            else
                next, effects

    let actAppendToComposer target text (state: ClientSnapshot) =
        let key =
            state.conversations
            |> Map.toSeq
            |> Seq.tryFind (fun (k, v) -> k = target || v.session = Some target)
            |> Option.map fst
            |> Option.defaultValue target

        let edKey = EditorKey.composer key false

        let ed = state.interaction.editor edKey

        let updated = (ed.SetCursor ed.Length).Insert text

        let next, effects = actSetEditor edKey updated state

        if
            next.panel.IsSome
            && (next.panel |> Option.map _.scope) = (state.panel |> Option.map _.scope)
        then
            let closed, closeEffects = closePanel next

            closed, effects @ closeEffects
        else
            next, effects

    let actRunShell id command (state: ClientSnapshot) =
        let state = resolveLocal ClientOperation.Shell state
        let view = conversation state

        if view.session.IsSome && (selectedSession state).IsNone then
            { state with
                feedback = localFeedback ClientOperation.Shell ("Refresh chat details before running a command.") state },
            []
        elif view.shellRunning.IsSome then
            { state with
                feedback =
                    localFeedback ClientOperation.Shell "A user command is already running in this conversation." state },
            []
        elif String.IsNullOrWhiteSpace command then
            state, []
        else
            let next =
                change
                    state.selected
                    (fun v ->
                        { v with
                            shellMode = true
                            shellRunning = Some id
                            shellPending = false })
                    state
                |> add
                    state.selected
                    ((item ("shell:" + id) ItemKind.Shell "User shell" "" ClientItemSource.Local ItemState.Running)
                     |> ClientItem.metadata (
                         Some
                             { ItemMetadata.empty with
                                 shell = Some(ShellMetadata.Running command) }
                     ))

            change
                state.selected
                (fun view ->
                    { view with
                        shellHistory = command :: (List.filter ((<>) command) view.shellHistory) })
                next,
            [ ClientEffect.RunShell(state.selected, id, view.workdir, command, view.shareShell) ]

    let private submitSessionComposer (state: ClientSnapshot) =
        let view = conversation state
        let key = (EditorKey.composer state.selected view.shellMode)

        let editor = state.interaction.editor key

        let text = editor.Text

        if String.IsNullOrWhiteSpace text && (view.shellMode || view.attachments.IsEmpty) then
            state, []
        elif view.shellMode then
            if view.shellRunning.IsSome then
                state, []
            else
                let id, next = requestId state

                let next, effects = actRunShell id text next

                if next.conversations[state.selected].shellRunning = Some id then
                    updateEditor key (fun value -> value.Replace "") next, effects
                else
                    next, effects
        else
            let id, next = requestId state

            submitDraft id state.selected key text editor.Version next

    let actSubmitComposer (state: ClientSnapshot) =
        match state.active with
        | ActiveSurface.Channel _ -> ClientChannels.post (resolveLocal ClientOperation.ChannelPost state)
        | ActiveSurface.Session _ -> submitSessionComposer state

    let actSideQuestion question (state: ClientSnapshot) =
        match (conversation state).session with
        | Some session ->
            let id, next = requestId state
            let opened = ClientPanels.openPanel (PanelState.Btw(question, None)) next
            sendRequest RequestContext.Default (Request.Btw(id, session, question)) opened
        | None -> state, []

    let actSessionControl create (state: ClientSnapshot) =
        if (conversation state).session.IsNone then
            { state with
                feedback = localFeedback ClientOperation.Control "Send the first message to create this Session." state },
            []
        else
            sendControl create state

    let actCyclePermissionMode (state: ClientSnapshot) =
        // Bypass is never reached by cycling; only configuration or an explicit bind selects it.
        let mode = permissionMode None state

        let next =
            match mode with
            | SessionPermissionMode.Auto
            | SessionPermissionMode.Bypass -> SessionPermissionMode.Ask
            | SessionPermissionMode.Ask -> SessionPermissionMode.Plan
            | SessionPermissionMode.Plan -> SessionPermissionMode.Auto

        ClientSettingsActions.setSessionPermission next state

    let actTogglePlanMode (state: ClientSnapshot) =
        let next =
            match permissionMode None state with
            | SessionPermissionMode.Plan ->
                (conversation state).previousPermissionMode
                |> Option.orElseWith (fun () ->
                    state.conversationDefaults
                    |> Option.bind _.config.permissions
                    |> Option.bind _.mode
                    |> Option.bind SessionPermissionMode.tryOfKey)
                |> Option.filter (fun mode -> mode = SessionPermissionMode.Auto || mode = SessionPermissionMode.Ask)
                |> Option.defaultValue SessionPermissionMode.Auto
            | _ -> SessionPermissionMode.Plan

        ClientSettingsActions.setSessionPermission next state

    let actStopAgent (state: ClientSnapshot) =
        if state.activeChannel.IsSome then
            ClientChannels.cancelRunning state
        elif (conversation state).session.IsSome && hasPendingCancel state.selected state then
            state, []
        else
            actSessionControl ControlRequest.Cancel state

    let canInterruptChannel state = (composerEditor state).Length = 0

    let actInterrupt (state: ClientSnapshot) =
        let view = conversation state

        if state.activeChannel.IsSome then
            if canInterruptChannel state then
                ClientChannels.cancelRunning state
            else
                state, []
        elif shellMode state then
            match view.shellRunning with
            | Some id when not view.shellPending ->
                change state.selected (fun v -> { v with shellPending = true }) state,
                [ ClientEffect.InterruptShell id ]
            | _ -> state, []
        else
            actStopAgent state

    let private panelDismissFilter (state: ClientSnapshot) (panel: ClientPanel) =
        let filter, clearOnFocus =
            match panel.name with
            | PanelKind.Settings when panel.settingField.IsNone -> Some PanelField.SettingsFilter, true
            | PanelKind.Tools -> Some PanelField.CapabilityQuery, true
            | PanelKind.Search -> Some PanelField.Query, false
            | PanelKind.PromptHistory -> Some PanelField.PromptHistoryQuery, false
            | PanelKind.Sessions -> Some PanelField.SessionQuery, true
            | PanelKind.PathPicker -> Some PanelField.PathFilter, true
            | PanelKind.Profiles -> Some PanelField.ProfileFilter, true
            | PanelKind.Channels -> Some PanelField.ChannelFilter, true
            | _ -> None, false

        filter
        |> Option.filter (fun field ->
            ClientEditors.pageText panel field "" <> ""
            || (clearOnFocus
                && state.focusOrigin.key = Some(PanelControlKey.entry panel.name field)))

    let panelEscapeLabel (state: ClientSnapshot) (panel: ClientPanel) =
        match panel.state with
        | PanelState.Sessions { deletion = Some _ } when panel.request.IsNone -> "Esc Back"
        | PanelState.ProfileDetail(ProfileDetail.ConfirmDelete _) when panel.request.IsNone -> "Esc Back"
        | _ when (panelDismissFilter state panel).IsSome -> "Esc Clear filter"
        | _ when
            panel.settingField.IsSome
            || not state.coveredPanels.IsEmpty
            || panel.name = PanelKind.Reference
            ->
            "Esc Back"
        | _ -> "Esc Close"

    let private tryDismissInteraction (state: ClientSnapshot) =
        match state.interaction.omniPalette, state.panel with
        | Some _, _ ->
            Some(
                { state with
                    interaction =
                        { state.interaction with
                            omniPalette = None
                            focusIntent = FocusIntent.OmniClosed } },
                []
            )
        | None,
          Some { state = PanelState.Sessions { deletion = Some _ }
                 request = None } -> Some(ClientDetails.act DetailAction.CancelSessionDelete state)
        | None,
          Some { state = PanelState.ProfileDetail(ProfileDetail.ConfirmDelete _)
                 request = None } -> Some(closePanel state)
        | None, Some currentPanel ->
            let clearFilter field =
                ClientPanelUpdate.update PanelOwner.Active (PanelAction.SetFieldText(field, "")) state

            match panelDismissFilter state currentPanel with
            | Some field ->
                let cleared = clearFilter field

                Some(
                    match currentPanel.name with
                    | PanelKind.Sessions -> actSearchSessions None cleared
                    | PanelKind.Search -> actSearchHistory None cleared
                    | PanelKind.Tools -> actRefreshCapabilities "" None cleared
                    | PanelKind.PathPicker ->
                        ClientPanels.update
                            (fun panel ->
                                match panel.state with
                                | PanelState.PathPicker({ reading = Some(_, PathTravel.Submit, _) } as picker) ->
                                    { panel with
                                        state = PanelState.PathPicker { picker with reading = None } }
                                | _ -> panel)
                            cleared,
                        []
                    | _ -> cleared, []
                )
            | None when currentPanel.settingField.IsSome ->
                Some(ClientPanelUpdate.update PanelOwner.Active PanelAction.ClearSelectedField state, [])
            | None -> Some(closePanel state)
        | None, None -> None

    /// Quitting a shared host while work runs asks whether to keep that work or stop it first.
    let actQuit (state: ClientSnapshot) =
        if
            not (LeaveChoices.hasRunningWork state)
            || state.panel |> Option.exists (fun panel -> panel.name = PanelKind.Leave)
        then
            state, [ ClientEffect.Quit ]
        else
            actOpenPanel PanelKind.Leave state

    let actLeave stop (state: ClientSnapshot) =
        state,
        [ if stop then
              ClientEffect.QuitAgent true
          else
              ClientEffect.Quit ]

    let actExitEmptyComposer (state: ClientSnapshot) =
        let recoveredWork = not state.recoveredDrafts.IsEmpty

        let pendingHistoryChange =
            state.pending
            |> Map.exists (fun _ pending ->
                match pending.request with
                | Request.Control(_, ControlRequest.Rewind _)
                | Request.Control(_, ControlRequest.Fork _) -> true
                | _ -> false)

        if recoveredWork || pendingHistoryChange then
            let message =
                if pendingHistoryChange then
                    "Unconfirmed history changes remain. Confirm them before exiting, or use /quit."
                else
                    "Recovered drafts remain. Review them before exiting, or use /quit."

            let noticed, noticeEffects = actNotice message state

            let opened, openEffects = actOpenPanel PanelKind.Notice noticed

            opened, noticeEffects @ openEffects
        elif state.panel.IsNone then
            actQuit state
        else
            state, []

    let actEscape (state: ClientSnapshot) =
        let unprimed =
            { state with
                interaction =
                    { state.interaction with
                        backtrackPrimed = false } }

        let convReaderKey = unprimed.readerKey

        let convReader = unprimed.interaction.reader convReaderKey

        let activeRegion = unprimed.focusOrigin.region

        if unprimed.interaction.omniPalette.IsSome then
            { unprimed with
                interaction =
                    { unprimed.interaction with
                        omniPalette = None
                        focusIntent = FocusIntent.OmniClosed } },
            []
        elif
            convReader.Selection.IsSome
            && (unprimed.panel.IsNone || activeRegion = FocusRegion.Conversation)
        then
            { unprimed with
                interaction =
                    { unprimed.interaction with
                        readers = unprimed.interaction.readers.Add(convReaderKey, convReader.ClearSelection()) } },
            []
        else
            match tryDismissInteraction unprimed with
            | Some result -> result
            | None ->
                if
                    FocusReturns.search unprimed.interaction.focusReturns
                    |> Option.exists (fun returning -> returning.target = unprimed.selected)
                then
                    actReturnToSearch unprimed
                elif not (composerFocused unprimed) then
                    unprimed, []
                elif unprimed.activeChannel.IsSome || executionActive unprimed then
                    actInterrupt unprimed
                elif shellMode unprimed then
                    actSetShellMode false unprimed
                elif canBacktrack state then
                    actBacktrackEscape state
                else
                    unprimed, []

    let actHandleInterrupt (state: ClientSnapshot) =
        match tryDismissInteraction state with
        | Some result -> result
        | None when executionActive state -> actInterrupt state
        | None ->
            let key = composerKey state
            let active = composerEditor state

            if
                active.Length > 0
                || (state.activeChannel.IsNone
                    && not (shellMode state)
                    && not (conversation state).attachments.IsEmpty)
            then
                let cleared = active.Replace ""
                let next, released = clearAttachments state
                let next, changed = actSetEditor key cleared next
                next, released @ changed
            else
                actExitEmptyComposer state

    let actDismissOrInterrupt (state: ClientSnapshot) =
        match tryDismissInteraction state with
        | Some result -> result
        | None when executionActive state -> actInterrupt state
        | None -> state, []

    let finish before next effects =
        let next =
            next
            |> ClientChannels.reconcileQuestion before
            |> selectFeedback
            |> invalidateWorkspace before

        let previousChannel = desiredChannelSubscription before

        let next =
            if previousChannel <> desiredChannelSubscription next then
                ClientChannels.leaveSubscription previousChannel next
            else
                next

        let rec refresh current =
            match current.metadataRefresh with
            | target :: rest when current.connected && not (hasPendingMetadata None current) ->
                let current = { current with metadataRefresh = rest }

                match current.conversations.TryFind target |> Option.bind _.session with
                | Some session -> requestSessionMetadata false target session current
                | None -> refresh current
            | _ -> current, []

        let next, refreshEffects = refresh next
        let effects = effects @ refreshEffects
        next, effects
