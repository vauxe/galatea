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

    let rec private actNewSession id (state: ClientSnapshot) =
        let id, state =
            if String.IsNullOrWhiteSpace id then
                requestId state
            else
                id, state

        let selectionChanged = id <> state.selected

        let next =
            { state with
                selected = id
                pendingCopy = None
                conversations = state.conversations.Add(id, draft state state.workdir)
                presentationUpdates = state.presentationUpdates.Add id
                activePanel = None
                feedback = { state.feedback with transient = None } }

        let configured, effects = dispatchAction ClientAction.QueryConfiguration next

        if selectionChanged then
            { configured with
                feedback =
                    { configured.feedback with
                        actionOwner = None } },
            effects
        else
            configured, effects

    and private actSelectSession id (state: ClientSnapshot) = selectSession true id state

    and private actRefreshSelectedSessionMetadata (state: ClientSnapshot) =
        refreshSelectedSessionMetadata true state

    and private actClosePanel (state: ClientSnapshot) =
        let closed = { state with activePanel = None }

        let returnOwner = state.interaction.panelReturn |> Option.map _.owner

        match returnOwner with
        | Some owner when owner <> state.selected -> dispatchAction (ClientAction.SelectSession owner) closed
        | _ -> closed, []

    and private actRestorePanel saved (state: ClientSnapshot) =
        match state.panels.TryFind saved with
        | Some panel when panel.owner = state.selected ->
            let state =
                match state.interaction.searchReturn with
                | Some returning when returning.target = state.selected && returning.pageId = saved ->
                    change
                        returning.target
                        (fun view ->
                            { view with
                                expanded = returning.expanded })
                        state
                | _ -> state

            { state with activePanel = Some saved }, []
        | _ -> state, []

    and private actShowConversation (state: ClientSnapshot) = { state with activePanel = None }, []

    and private clearOmniPalette (state: ClientSnapshot) =
        if state.interaction.omniPalette.IsNone && state.interaction.omniOrigin.IsNone then
            state
        else
            { state with
                interaction =
                    { state.interaction with
                        omniPalette = None
                        omniOrigin = None } }

    and private actNotice text (state: ClientSnapshot) =
        { state with
            feedback = localFeedback ClientOperation.Notice text state },
        []

    and private actForkConversation (state: ClientSnapshot) =
        match (conversation state).session with
        | None -> dispatchAction (ClientAction.Notice "Send a message before creating a fork.") state
        | Some session ->
            match pendingFork session state with
            | Some pending -> sendAs pending.target None pending.context pending.request state
            | None ->
                sendControl (fun _ -> ControlRequest.Fork(session, "fork-" + Guid.NewGuid().ToString("N"), None)) state

    and private actRewindPrompt input (state: ClientSnapshot) =
        match pendingRewind state with
        | Some(pending, draft) when draft.input = input ->
            sendAs pending.target state.activePanel pending.context pending.request state
        | Some _ ->
            { state with
                feedback =
                    localFeedback
                        ClientOperation.Control
                        "Finish the current prompt edit before selecting another turn."
                        state },
            []
        | None ->
            let pending =
                state.pending
                |> Map.exists (fun _ request ->
                    request.target = state.selected
                    && match request.request with
                       | Request.ReadHistory(_, { view = HistoryReadView.InputDraft _ })
                       | Request.Control(_, ControlRequest.Rewind _) -> true
                       | _ -> false)

            match (conversation state).session with
            | Some session when not pending ->
                let id, next = requestId state

                let version =
                    state.interaction.editors.TryFind(EditorKey.composer state.selected false)
                    |> Option.map (fun editor -> editor.Version, editor.Text)
                    |> Option.defaultValue (0L, "")

                sendAs
                    state.selected
                    state.activePanel
                    (RequestContext.PrepareRewind version)
                    (Request.ReadHistory(
                        id,
                        { session = session
                          view = HistoryReadView.InputDraft(RecordId.create input) }
                    ))
                    next
            | _ -> state, []

    and private actBrowseInput direction (state: ClientSnapshot) =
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

    and private actSetEditor key editor (state: ClientSnapshot) =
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
            && key = (EditorKey.composer target false)
            ->
            if
                editor.Cursor <= start
                || start >= editor.Length
                || editor.Text[start] <> '@'
                || editor.Text.Substring(start, editor.Cursor - start)
                   |> Seq.exists Char.IsWhiteSpace
            then
                dispatchAction
                    ClientAction.ClosePanel
                    { next with
                        interaction =
                            { next.interaction with
                                referenceOrigin = None } }
            else
                let query = editor.Text.Substring(start + 1, editor.Cursor - start - 1)

                if panelText PanelField.ReferenceQuery "" next = query then
                    next, []
                else
                    ClientEditors.setPanelText target PanelField.ReferenceQuery query next,
                    [ ClientEffect.DelayReferenceSearch(target, key, editor.Version, query) ]
        | _ -> next, []

    and private actLoadHistory cursor around (state: ClientSnapshot) =
        let view = conversation state

        match around, view.historyRequest with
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

    and private actRevealSearchResult id (state: ClientSnapshot) =
        let reader = state.interaction.reader (ReaderKey.Conversation state.selected)

        let returning =
            state.activePanel
            |> Option.map (fun panel ->
                { target = state.selected
                  pageId = panel
                  bookmark = reader.Bookmark()
                  expanded = (conversation state).expanded })

        let next =
            { state with
                interaction =
                    { state.interaction with
                        searchReturn = returning } }

        let next, effects = dispatchAction ClientAction.ClosePanel next

        let next, loading = dispatchAction (ClientAction.LoadHistory(None, Some id)) next

        next, effects @ loading

    and private actReturnToSearch (state: ClientSnapshot) =
        match state.interaction.searchReturn with
        | Some returning when returning.target = state.selected ->
            let next, effects =
                dispatchAction (ClientAction.RestorePanel returning.pageId) state

            let reader = next.interaction.reader (ReaderKey.Conversation returning.target)

            { next with
                interaction =
                    { next.interaction with
                        readers =
                            next.interaction.readers.Add(
                                ReaderKey.Conversation returning.target,
                                reader.RestoreBookmark returning.bookmark
                            )
                        searchReturn = None } },
            effects
        | _ -> state, []

    and private actUpdateDirectory id action (state: ClientSnapshot) =
        ClientPanels.update
            id
            (fun panel ->
                let tree = panel.tree

                let tree =
                    match action with
                    | DirectoryAction.Expand path ->
                        { tree with
                            expanded = tree.expanded.Add path
                            pages = tree.pages.Remove path }
                    | DirectoryAction.Collapse path ->
                        { tree with
                            expanded = tree.expanded.Remove path }
                    | DirectoryAction.Clear -> { tree with pages = Map.empty }
                    | DirectoryAction.SetRoot root -> { tree with root = root }

                ClientPanel.withTree tree panel)
            state,
        []

    and private actInspectReference token (state: ClientSnapshot) =
        match
            (conversation state).references
            |> List.tryFind (fun reference -> reference.token = token)
        with
        | None ->
            { state with
                feedback = localFeedback ClientOperation.References "Reference is no longer available." state },
            []
        | Some reference ->
            let id = state.viewSequence + 1L

            let readerPanel =
                { ClientPanel.create state.selected PanelKind.Reader None with
                    viewIdentity = id
                    saveOnClose = true
                    state =
                        PanelState.Reader
                            { source = ReaderSource.Capture
                              path = reference.label
                              data = Some(WorkspaceReply.Capture reference) } }

            let model = panelState state

            { state with
                viewSequence = id
                activePanel = Some id
                presentationUpdates = state.presentationUpdates.Add state.selected
                panels = state.panels.Add(id, readerPanel)
                panelStates =
                    state.panelStates.Add(
                        state.selected,
                        { model with
                            browserCache =
                                { model.browserCache with
                                    browsers = model.browserCache.browsers.Remove PanelKind.Reader } }
                    ) },
            []

    and private actRefreshCapabilities queryText (cursor: string option) (state: ClientSnapshot) =
        match (conversation state).session with
        | None ->
            let view =
                { query = queryText
                  entries = []
                  cursor = None
                  version = ""
                  sessionId = ""
                  status = CapabilityStatus.Unavailable
                  notice = Some "Send a message to create a Session before inspecting its capabilities." }

            { state with
                capabilities = state.capabilities.Add(state.selected, view) },
            []
        | Some session ->
            let previous = state.capabilities.TryFind state.selected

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
                            "Capabilities changed. Refresh the list."
                            state },
                []
            else
                let view =
                    { query = queryText
                      entries =
                        if cursor.IsSome then
                            previous |> Option.map _.entries |> Option.defaultValue []
                        else
                            []
                      cursor = cursor
                      version =
                        if cursor.IsSome then
                            previous |> Option.map _.version |> Option.defaultValue ""
                        else
                            ""
                      sessionId = session
                      status = CapabilityStatus.Loading
                      notice = None }

                let next =
                    { state with
                        capabilities = state.capabilities.Add(state.selected, view) }

                let request =
                    SettingsRequest.Capabilities
                        { session_id = session
                          query = queryText
                          page_size = 30
                          cursor = cursor }

                dispatchAction (ClientAction.QuerySettings request) next

    and private actQuerySessions query (state: ClientSnapshot) =
        let id, next = requestId state
        sendRequest RequestContext.Default (Request.Sessions(id, query)) next

    and private actApplyDefaults (state: ClientSnapshot) =
        let request =
            (panelState state).settings.defaultsDraft
            |> Option.map (ConfigurationDraft.request (panelDefaultValues state))
            |> Option.defaultValue (Error "No settings were supplied.")

        match request with
        | Ok request ->
            let cleared =
                ClientPanelUpdate.update (PanelOwner.Conversation state.selected) PanelAction.ClearSelectedField state

            dispatchAction (ClientAction.QuerySettings request) cleared
        | Error reason ->
            dispatchAction
                (ClientAction.ValidationFailed((ClientOperation.Settings SettingsOperation.SetDefaults), reason))
                state

    and private actAnswerQuestion session question text (state: ClientSnapshot) =
        let active = selectedSession state

        let current =
            active
            |> Option.exists (fun value ->
                value.session = session
                && (value.question |> Option.exists (fun value -> value.id = question)))

        if not current then
            { state with
                feedback =
                    localFeedback
                        ClientOperation.Answer
                        "This question is no longer awaiting an answer in the selected Session."
                        state },
            []
        elif
            String.IsNullOrWhiteSpace text
            || int64 (Encoding.UTF8.GetByteCount text) > ClientLimits.maxMessageUtf8Bytes
        then
            { state with
                feedback =
                    localFeedback ClientOperation.Answer "Enter a nonempty answer within the message size limit." state },
            []
        elif pendingAnswers state |> List.exists (fun (_, id, _) -> id = question) then
            state, []
        else
            let state =
                ClientEditors.setPanelText state.selected (PanelField.QuestionAnswer question) text state

            let id, next = requestId state
            sendRequest RequestContext.Default (Request.Answer(id, session, question, text)) next

    and private actClearReveal id (state: ClientSnapshot) =
        change
            state.selected
            (fun v ->
                { v with
                    reveal = if v.reveal = Some id then None else v.reveal
                    desiredHistoryTarget =
                        if v.desiredHistoryTarget = Some id then
                            None
                        else
                            v.desiredHistoryTarget })
            state,
        []

    and private actToggleDetails id (state: ClientSnapshot) =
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
        | Some({ call = Some callId } as value) when view.expanded.Contains id && value.kind = ItemKind.Tool ->
            readHistory
                { ConversationQuery.empty with
                    record = Some(RecordId.create callId) }
                next
        | Some value when
            view.expanded.Contains id
            && value.availability = Some ContentAvailability.Chunked
            ->
            dispatchAction (ClientAction.LoadRecordText(id, RecordField.Text)) next
        | _ -> next, []

    and private actSetBinding workdir model effort (state: ClientSnapshot) =
        let view = conversation state

        if view.session.IsNone then
            let directoryChanged = workdir |> Option.exists ((<>) view.workdir)

            let choose (current: BindingChoice) selection =
                let current =
                    if directoryChanged then
                        current.withDefault None
                    else
                        current

                current.choose selection

            let summary =
                match workdir, model, effort with
                | _, Some m, Some e -> Some(sprintf "Model: %s · effort: %s." m e)
                | _, Some m, None -> Some(sprintf "Session model: %s." m)
                | _, None, Some e -> Some(sprintf "Reasoning effort: %s." e)
                | Some w, None, None -> Some(sprintf "Working directory: %s." w)
                | None, None, None -> None

            let next =
                change
                    state.selected
                    (fun v ->
                        { v with
                            workdir = defaultArg workdir v.workdir
                            modelChoice = choose v.modelChoice model
                            effortChoice = choose v.effortChoice effort })
                    state

            let next =
                match summary with
                | Some msg ->
                    { next with
                        feedback = ClientFeedback.progress msg next.feedback }
                | None -> next

            if directoryChanged then
                dispatchAction ClientAction.QueryConfiguration next
            else
                next, []
        else if workdir.IsNone && model.IsNone && effort.IsNone then
            state, []
        else
            let change =
                { BindingRequest.empty with
                    workdir = workdir
                    model = model
                    reasoning_effort = effort |> Option.map Some }

            sendControl (fun session -> ControlRequest.Bind(session, change)) state

    and private actClearEffort (state: ClientSnapshot) =
        if (conversation state).session.IsNone then
            let next =
                change
                    state.selected
                    (fun v ->
                        { v with
                            effortChoice = BindingChoice.Inherited((draft state v.workdir).effort) })
                    state

            let next =
                { next with
                    feedback = ClientFeedback.progress "Reasoning effort: default." next.feedback }

            dispatchAction ClientAction.QueryConfiguration next
        else
            sendControl
                (fun session ->
                    ControlRequest.Bind(
                        session,
                        { BindingRequest.empty with
                            reasoning_effort = Some None }
                    ))
                state

    and private actSetShellMode enabled (state: ClientSnapshot) =
        change state.selected (fun view -> { view with shellMode = enabled }) state, []

    and private actSessionControl create (state: ClientSnapshot) =
        if (conversation state).session.IsNone then
            { state with
                feedback = localFeedback ClientOperation.Control "Send the first message to create this Session." state },
            []
        else
            sendControl create state

    and private actCyclePermissionMode (state: ClientSnapshot) =
        // Bypass is never reached by cycling; only configuration or an explicit bind selects it.
        let next =
            match ClientState.selectedSession state |> Option.map _.binding.permission_mode with
            | Some SessionPermissionMode.Default -> SessionPermissionMode.AcceptEdits
            | Some SessionPermissionMode.AcceptEdits -> SessionPermissionMode.Plan
            | Some SessionPermissionMode.Plan -> SessionPermissionMode.Auto
            | Some SessionPermissionMode.Auto
            | Some SessionPermissionMode.Bypass
            | None -> SessionPermissionMode.Default

        actSessionControl
            (fun session ->
                ControlRequest.Bind(
                    session,
                    { BindingRequest.empty with
                        permission_mode = Some next }
                ))
            state

    and private actStopAgent (state: ClientSnapshot) =
        if (conversation state).session.IsSome && hasPendingCancel state.selected state then
            state, []
        else
            actSessionControl ControlRequest.Cancel state

    and private actRunShell id command (state: ClientSnapshot) =
        let view = conversation state

        if view.session.IsSome && (selectedSession state).IsNone then
            { state with
                feedback =
                    localFeedback
                        ClientOperation.Shell
                        ("Session metadata is unavailable. Refresh it before running a local command.")
                        state },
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
                    { item ("shell:" + id) ItemKind.Shell "User shell" "" ClientItemSource.Local ItemState.Running with
                        metadata =
                            Some
                                { ItemMetadata.empty with
                                    shell =
                                        Some
                                            { ShellCapture.empty with
                                                command = Some command
                                                directory = Some view.workdir
                                                host = Some state.machineName } } }

            let previous =
                next.interaction.shellHistory.TryFind state.selected |> Option.defaultValue []

            { next with
                interaction =
                    { next.interaction with
                        shellHistory =
                            next.interaction.shellHistory.Add(
                                state.selected,
                                command :: (previous |> List.filter ((<>) command))
                            ) } },
            [ ClientEffect.RunShell(state.selected, id, view.workdir, command, view.shareShell) ]

    and private actInterrupt (state: ClientSnapshot) =
        let view = conversation state

        if view.shellMode then
            match view.shellRunning with
            | Some id when not view.shellPending ->
                change state.selected (fun v -> { v with shellPending = true }) state,
                [ ClientEffect.InterruptShell id ]
            | _ -> state, []
        else
            dispatchAction ClientAction.StopAgent state

    and private actRemoveReference token (state: ClientSnapshot) =
        let next =
            change
                state.selected
                (fun v ->
                    { v with
                        references = v.references |> List.filter (fun r -> r.token <> token) })
                state

        { next with
            feedback = ClientFeedback.progress ("Removed @" + token + ".") next.feedback },
        []

    and private actCopyLatest (state: ClientSnapshot) =
        let latest =
            ConversationItems.ordered (conversation state)
            |> List.tryFindBack (fun i -> i.kind = ItemKind.Assistant && i.state = ItemState.Complete)

        match latest with
        | Some reply -> dispatchAction (ClientAction.CopyItem(reply.id, CopyContent.Record RecordField.Text)) state
        | None ->
            { state with
                pendingCopy = None
                feedback = localFeedback ClientOperation.Copy "No completed reply is available to copy." state },
            []

    and private actOpenPanel name (state: ClientSnapshot) =
        let panelChanged = state.panel |> Option.map _.name <> Some name

        let state =
            if panelChanged && (ClientFeedback.actionTransient state.feedback).IsSome then
                { state with
                    feedback = { state.feedback with transient = None } }
            else
                state

        let state = clearOmniPalette state

        let data =
            if name = PanelKind.Question then
                selectedSession state
                |> Option.bind _.question
                |> Option.map ClientPanelData.Question
            else
                None

        let next =
            match state.panel, state.activePanel with
            | Some panel, Some activeId when panel.name = name && panel.owner = state.selected ->
                if name = PanelKind.Question then
                    ClientPanels.update activeId (ClientPanel.withData data) state
                else
                    state
            | _ -> ClientPanels.openPanel name data state

        let model = pageState next

        match next.panel with
        | None -> next, []
        | Some panel ->
            match name with
            | PanelKind.Sessions ->
                let query = sessionQuery panel next
                dispatchAction (ClientAction.QuerySessions query) next
            | PanelKind.Settings
            | PanelKind.Model
            | PanelKind.Setup ->
                let request = SettingsRequest.Get None
                dispatchAction (ClientAction.QuerySettings request) next
            | PanelKind.Files ->
                let action =
                    if
                        panel.data
                        |> Option.exists (function
                            | ClientPanelData.Workspace(WorkspaceReply.Search _) -> true
                            | _ -> false)
                    then
                        WorkspaceAction.Search(
                            panel.searchSource
                            |> Option.map snd
                            |> Option.defaultValue model.fileSearchDirectory,
                            panel.searchSource |> Option.map fst |> Option.defaultValue model.fileSearch,
                            WorkspaceSearchMode.Paths,
                            None,
                            50
                        )
                    else
                        let root = if panel.tree.root = "" then "." else panel.tree.root
                        WorkspaceAction.List(root, None, 128, false)

                sendWorkspace action next
            | PanelKind.Changes -> sendWorkspace (WorkspaceAction.GitStatus(".", None, 50)) next
            | PanelKind.Rewind -> history true next.selected None None next
            | PanelKind.Tools -> dispatchAction (ClientAction.RefreshCapabilities("", None)) next
            | _ -> next, []

    and private actOpenAttention (state: ClientSnapshot) =
        let next =
            if
                state.panel
                |> Option.exists (fun panel -> panel.name = PanelKind.Sessions && panel.view.attentionOnly)
            then
                state
            else
                let opened = ClientPanels.openFresh PanelKind.Sessions None state

                match opened.activePanel with
                | Some pageId ->
                    ClientPanels.update
                        pageId
                        (fun panel ->
                            { panel with
                                view = { panel.view with attentionOnly = true } })
                        opened
                | None -> opened

        dispatchAction (ClientAction.OpenPanel PanelKind.Sessions) next

    and private actOpenCall callId (state: ClientSnapshot) =
        let model =
            { panelState state with
                selectedCall = callId }

        let next =
            { state with
                panelStates = state.panelStates.Add(state.selected, model) }

        let opened, effects = dispatchAction (ClientAction.OpenPanel PanelKind.Call) next

        if
            opened.calls.ContainsKey callId
            || (conversation opened).toolDetails.ContainsKey callId
        then
            opened, effects
        elif (conversation opened).session.IsSome then
            let loading, emitted =
                readHistory
                    { ConversationQuery.empty with
                        record = Some(RecordId.create callId) }
                    opened

            loading, effects @ emitted
        else
            opened, effects

    and private actBacktrackEscape (state: ClientSnapshot) =
        if not (canBacktrack state) || state.panel.IsSome then
            { state with
                interaction =
                    { state.interaction with
                        backtrackPrimed = false } },
            []
        elif state.interaction.backtrackPrimed then
            dispatchAction (ClientAction.OpenPanel PanelKind.Rewind) state
        else
            { state with
                interaction =
                    { state.interaction with
                        backtrackPrimed = true } },
            []

    and private actOpenWorkspace (state: ClientSnapshot) =
        let hasReader =
            (panelState state).browserCache.browsers.ContainsKey PanelKind.Reader
            || (state.panels
                |> Map.values
                |> Seq.exists (fun panel -> panel.owner = state.selected && panel.name = PanelKind.Reader))

        let kind = if hasReader then PanelKind.Reader else PanelKind.Files
        dispatchAction (ClientAction.OpenPanel kind) state

    and private actInsertComposerText part (state: ClientSnapshot) =
        let view = conversation state
        let key = (EditorKey.composer state.selected view.shellMode)

        let editor = state.interaction.editor key

        let position = editor.Cursor
        let before = editor.Text.Substring(0, position)

        let canComplete =
            not editor.HasSelection
            && not view.shellMode
            && (position = 0 || Char.IsWhiteSpace before[before.Length - 1])
            && before.Split("```").Length % 2 = 1
            && before.Split('`').Length % 2 = 1

        if part = "!" && position = 0 && not view.shellMode then
            dispatchAction (ClientAction.SetShellMode true) state
        else
            let inserted = editor.Insert part

            let next, effects = dispatchAction (ClientAction.SetEditor(key, inserted)) state

            if part = "@" && canComplete then
                let next =
                    ClientEditors.setPanelText next.selected PanelField.ReferenceQuery "" next

                let next =
                    { next with
                        interaction =
                            { next.interaction with
                                referenceOrigin = Some(next.selected, position) } }

                let next, opening = dispatchAction (ClientAction.OpenPanel PanelKind.Reference) next

                next, effects @ opening
            else
                next, effects

    and private tryDismissInteraction (state: ClientSnapshot) =
        match state.interaction.omniPalette, state.panel with
        | Some _, _ ->
            Some(
                { state with
                    interaction =
                        { state.interaction with
                            omniPalette = None } },
                []
            )
        | None, Some currentPanel ->
            let pState = panelState state
            let settingsSelected = pState.settings.ActiveField

            let filterFocusedAndNonEmpty field =
                let text = panelText field "" state

                text <> ""
                && (state.focusOrigin.key |> Option.exists PanelControlKey.isFilterEntry)

            if
                currentPanel.name = PanelKind.Settings
                && (settingsSelected.IsSome || pState.settings.editingSessionBudget)
            then
                let cleared =
                    ClientPanelUpdate.update
                        (PanelOwner.Conversation state.selected)
                        PanelAction.ClearSelectedField
                        state

                let cleaned =
                    if
                        pState.settings.scope = SettingsScope.Defaults
                        && not (ClientRequests.savingDefaults cleared)
                    then
                        ClientPanelUpdate.update
                            (PanelOwner.Conversation cleared.selected)
                            PanelAction.DiscardDefaults
                            cleared
                    else
                        cleared

                Some(cleaned, [])
            elif
                currentPanel.name = PanelKind.Settings
                && pState.settings.defaultsDraft.IsSome
                && not (ClientRequests.savingDefaults state)
            then
                Some(
                    ClientPanelUpdate.update (PanelOwner.Conversation state.selected) PanelAction.DiscardDefaults state,
                    []
                )
            elif
                currentPanel.name = PanelKind.Settings
                && filterFocusedAndNonEmpty PanelField.SettingsFilter
            then
                Some(ClientEditors.setPanelText state.selected PanelField.SettingsFilter "" state, [])
            elif
                currentPanel.name = PanelKind.Model
                && filterFocusedAndNonEmpty PanelField.ModelFilter
            then
                Some(ClientEditors.setPanelText state.selected PanelField.ModelFilter "" state, [])
            else
                Some(dispatchAction ClientAction.ClosePanel state)
        | None, None -> None

    and private actInspectConversationItem id (state: ClientSnapshot) =
        let reader = state.interaction.reader (ReaderKey.Conversation state.selected)

        let item = (conversation state).items.TryFind id

        let text =
            if reader.SelectedText <> "" then
                reader.SelectedText
            elif item |> Option.exists (fun entry -> entry.kind = ItemKind.Tool) then
                match reader.Entries |> List.tryFind (fun entry -> entry.id = id) with
                | Some entry ->
                    let displayed =
                        TranscriptState()
                            .SetEntries([ { entry with expanded = true } ])
                            .BeginSelection({ entryId = id; offset = 0 })
                            .ExtendSelection(
                                { entryId = id
                                  offset = entry.text.Length }
                            )

                    displayed.SelectedText
                | None -> ""
            else
                item |> Option.map _.text |> Option.defaultValue ""

        let currentPanel = panelState state

        let updatedPanel =
            { currentPanel with
                item =
                    { itemId = id
                      text = text
                      fromSelection = (reader.SelectedText <> "")
                      codeBlock = reader.CodeBlockAtCursor
                      selectedPartIndex =
                        if id = currentPanel.item.itemId then
                            currentPanel.item.selectedPartIndex
                        else
                            None } }

        let next =
            { state with
                panelStates = state.panelStates.Add(state.selected, updatedPanel) }

        dispatchAction (ClientAction.OpenPanel PanelKind.Item) next

    and private actExitEmptyComposer (state: ClientSnapshot) =
        let recoveredWork =
            state.drafts.recovered
            |> Map.exists (fun _ draft -> draft.admission <> AdmissionState.Accepted)

        let retainedWork =
            state.drafts.retainedNewer
            |> Map.exists (fun _ draft -> draft.editor.Length > 0 || not draft.references.IsEmpty)

        let pendingHistoryChange =
            state.pending
            |> Map.exists (fun _ pending ->
                match pending.request with
                | Request.Control(_, ControlRequest.Rewind _)
                | Request.Control(_, ControlRequest.Fork _) -> true
                | _ -> false)

        if recoveredWork || retainedWork || pendingHistoryChange then
            let message =
                if pendingHistoryChange then
                    "Unconfirmed history changes remain. Confirm them before exiting, or use /quit."
                else
                    "Recovered drafts remain. Review them before exiting, or use /quit."

            let noticed, noticeEffects = dispatchAction (ClientAction.Notice message) state

            let opened, openEffects =
                dispatchAction (ClientAction.OpenPanel PanelKind.Notice) noticed

            opened, noticeEffects @ openEffects
        elif
            state.panel.IsNone
            && (conversation state).references.IsEmpty
            && not (hasPendingCapture state.selected state)
        then
            state, [ ClientEffect.Quit ]
        else
            let message =
                "Unsent references remain. Send or remove them before exiting, or use /quit."

            dispatchAction (ClientAction.Notice message) state

    and private actEscape (state: ClientSnapshot) =
        let unprimed =
            { state with
                interaction =
                    { state.interaction with
                        backtrackPrimed = false } }

        let view = conversation unprimed
        let convReaderKey = ReaderKey.Conversation unprimed.selected

        let convReader = unprimed.interaction.reader convReaderKey

        let activeRegion = unprimed.focusOrigin.region
        let panelReaderKey = ReaderKey.Panel(unprimed.selected, PanelKind.Reader, None)

        if unprimed.interaction.omniPalette.IsSome then
            { unprimed with
                interaction =
                    { unprimed.interaction with
                        omniPalette = None } },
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
        elif
            unprimed.panel |> Option.exists (fun panel -> panel.name = PanelKind.Reader)
            && (unprimed.interaction.readers.TryFind panelReaderKey
                |> Option.exists (fun reader -> reader.Selection.IsSome))
        then
            let panelReader = unprimed.interaction.readers[panelReaderKey]

            { unprimed with
                interaction =
                    { unprimed.interaction with
                        readers = unprimed.interaction.readers.Add(panelReaderKey, panelReader.ClearSelection()) } },
            []
        else
            match tryDismissInteraction unprimed with
            | Some result -> result
            | None ->
                if
                    unprimed.interaction.searchReturn
                    |> Option.exists (fun returning -> returning.target = unprimed.selected)
                then
                    dispatchAction ClientAction.ReturnToSearch unprimed
                elif not (composerFocused unprimed) then
                    unprimed, []
                elif executionActive unprimed then
                    dispatchAction ClientAction.Interrupt unprimed
                elif view.shellMode then
                    dispatchAction (ClientAction.SetShellMode false) unprimed
                elif canBacktrack state then
                    dispatchAction ClientAction.BacktrackEscape state
                else
                    unprimed, []

    and private actHandleInterrupt (state: ClientSnapshot) =
        match tryDismissInteraction state with
        | Some result -> result
        | None when executionActive state -> dispatchAction ClientAction.Interrupt state
        | None ->
            let key = composerKey state
            let active = composerEditor state

            if active.Length > 0 then
                let cleared = active.Replace ""
                dispatchAction (ClientAction.SetEditor(key, cleared)) state
            else
                actExitEmptyComposer state

    and private actDismissOrInterrupt (state: ClientSnapshot) =
        match tryDismissInteraction state with
        | Some result -> result
        | None when executionActive state -> dispatchAction ClientAction.Interrupt state
        | None -> state, []

    and private actAppendToComposer target text (state: ClientSnapshot) =
        let key =
            state.conversations
            |> Map.toSeq
            |> Seq.tryFind (fun (k, v) -> k = target || v.session = Some target)
            |> Option.map fst
            |> Option.defaultValue target

        let edKey = EditorKey.composer key false

        let ed = state.interaction.editor edKey

        let updated = (ed.SetCursor ed.Length).Insert text

        let next, effects = dispatchAction (ClientAction.SetEditor(edKey, updated)) state

        if next.panel.IsSome then
            let closed, closeEffects = dispatchAction ClientAction.ClosePanel next

            closed, effects @ closeEffects
        else
            next, effects

    and private actJumpToLatest (state: ClientSnapshot) =
        let rKey = ReaderKey.Conversation state.selected

        let reader = (state.interaction.reader rKey).JumpToLatest()

        let next =
            { state with
                interaction =
                    { state.interaction with
                        readers = state.interaction.readers.Add(rKey, reader) } }

        dispatchAction ClientAction.ShowConversation next

    /// Nested actions keep feedback and request invalidation around the handler their action selects.
    and private dispatchAction action state =
        applyTransition (ClientEvent.Act action) (updateAction action) state

    and private actSubmitComposer (state: ClientSnapshot) =
        let view = conversation state
        let key = (EditorKey.composer state.selected view.shellMode)

        let editor = state.interaction.editor key

        let text = editor.Text

        if
            String.IsNullOrWhiteSpace text
            && view.references.IsEmpty
            && not (hasPendingCapture state.selected state)
        then
            state, []
        elif view.shellMode then
            if view.shellRunning.IsSome then
                state, []
            else
                let id, next = requestId state
                let next, effects = dispatchAction (ClientAction.RunShell(id, text)) next

                if next.conversations[state.selected].shellRunning = Some id then
                    updateEditor key (fun value -> value.Replace "") next, effects
                else
                    next, effects
        else
            let id, next = requestId state

            dispatchAction
                (ClientAction.SubmitDraft(id, state.selected, key, text, editor.Version, view.references))
                next

    and private updateAction action (state: ClientSnapshot) =
        match action with
        | ClientAction.NewSession id -> actNewSession id state
        | ClientAction.SelectSession id -> actSelectSession id state
        | ClientAction.RefreshSelectedSessionMetadata -> actRefreshSelectedSessionMetadata state
        | ClientAction.RefreshGitBranch -> refreshGitBranch state
        | ClientAction.VisitSession(session, destination) ->
            let selected, firstEffects =
                dispatchAction (ClientAction.SelectSession session) state

            let arrived, nextEffects = dispatchAction destination selected
            arrived, firstEffects @ nextEffects
        // Switching tabs differs only in the focus that navigation restores afterward.
        | ClientAction.OpenPanel name
        | ClientAction.SwitchPanel name -> actOpenPanel name state
        | ClientAction.OpenAttention -> actOpenAttention state
        | ClientAction.OpenCall callId -> actOpenCall callId state
        | ClientAction.InspectConversationItem id -> actInspectConversationItem id state
        | ClientAction.OpenEvidence record ->
            let next, _ = dispatchAction ClientAction.ShowConversation state
            let target = Some(HistoryTarget.recordOnly record)
            dispatchAction (ClientAction.LoadHistory(None, target)) next
        | ClientAction.BacktrackEscape -> actBacktrackEscape state
        | ClientAction.ForkConversation -> actForkConversation state
        | ClientAction.RewindPrompt input -> actRewindPrompt input state
        | ClientAction.BrowseInput direction -> actBrowseInput direction state
        | ClientAction.SetEditor(key, editor) -> actSetEditor key editor state
        | ClientAction.SearchReferences target -> searchReferences target state
        | ClientAction.SubmitComposer -> actSubmitComposer state
        | ClientAction.RefreshLayout -> state, []
        | ClientAction.SetReader(key, reader) ->
            { state with
                interaction =
                    { state.interaction with
                        readers = state.interaction.readers.Add(key, reader) } },
            []
        | ClientAction.OpenOmniPalette ->
            { state with
                interaction =
                    { state.interaction with
                        omniPalette =
                            Some
                                { editor = TextEditor()
                                  completion = CommandCompletion() }
                        omniOrigin =
                            if state.interaction.omniPalette.IsSome then
                                state.interaction.omniOrigin
                            else
                                Some state.focusOrigin } },
            []
        | ClientAction.SetOmniPalette paletteState ->
            { state with
                interaction =
                    { state.interaction with
                        omniPalette = Some paletteState } },
            []
        | ClientAction.CloseOmniPalette ->
            { state with
                interaction =
                    { state.interaction with
                        omniPalette = None } },
            []
        | ClientAction.MoveSlash delta ->
            { state with
                interaction =
                    { state.interaction with
                        slashIndex = state.interaction.slashIndex + delta } },
            []
        | ClientAction.DismissSlash text ->
            { state with
                interaction =
                    { state.interaction with
                        slashIndex = 0
                        slashDismissed = Some text } },
            []
        | ClientAction.RevealSearchResult id -> actRevealSearchResult id state
        | ClientAction.ReturnToSearch -> actReturnToSearch state
        | ClientAction.InsertComposerText part -> actInsertComposerText part state
        | ClientAction.UpdateDirectory(id, action) -> actUpdateDirectory id action state
        | ClientAction.UpdatePanel(owner, action) -> ClientPanelUpdate.update owner action state, []
        | ClientAction.FromPage _ -> invalidOp "ClientTransition must validate page actions before reduction."
        | ClientAction.ClosePanel -> actClosePanel state
        | ClientAction.RestorePanel saved -> actRestorePanel saved state
        | ClientAction.OpenWorkspace -> actOpenWorkspace state
        | ClientAction.InspectReference token -> actInspectReference token state
        | ClientAction.ShowConversation -> actShowConversation state
        | ClientAction.SendMessage(id, text) ->
            beginMessage state.selected (conversation state).references id text MessageOrigin.Composer None state
        | ClientAction.SubmitDraft(id, target, editorKey, text, editorVersion, references) ->
            submitDraft id target editorKey text editorVersion references state
        | ClientAction.RetryPending id -> retryPending id state
        | ClientAction.RestoreRecovered id -> restoreRecovered id state
        | ClientAction.ReturnNewerDraft id -> returnNewerDraft id state
        | ClientAction.CopyRecovered id -> copyRecovered id state
        | ClientAction.RefreshCapabilities(queryText, cursor) -> actRefreshCapabilities queryText cursor state
        | ClientAction.QuerySessions query -> actQuerySessions query state
        | ClientAction.ApplyDefaults -> actApplyDefaults state
        | ClientAction.QueryWorkspace request -> queryWorkspace request state
        | ClientAction.QuerySettings request -> querySettings request state
        | ClientAction.QueryHistory request -> queryHistoryRequest request state
        | ClientAction.QueryConfiguration -> queryConfiguration state
        | ClientAction.AnswerQuestion(session, question, text) -> actAnswerQuestion session question text state
        | ClientAction.SendRequest request -> sendRequest (requestContext request state) request state
        | ClientAction.SendControl control -> sendControlRequest control state
        | ClientAction.RenameSession title -> rename title state
        | ClientAction.LoadHistory(cursor, around) -> actLoadHistory cursor around state
        | ClientAction.LoadRecordText(displayId, field) -> ClientReads.loadText displayId field state
        | ClientAction.LoadContentPart(displayId, index) -> ClientReads.loadPart displayId index state
        | ClientAction.ClearReveal id -> actClearReveal id state
        | ClientAction.ToggleDetails id -> actToggleDetails id state
        | ClientAction.SetBinding(workdir, model, effort) -> actSetBinding workdir model effort state
        | ClientAction.ClearEffort -> actClearEffort state
        | ClientAction.SetShellMode enabled -> actSetShellMode enabled state
        | ClientAction.SetShellSharing enabled ->
            change state.selected (fun v -> { v with shareShell = enabled }) state, []
        | ClientAction.RunShell(id, command) -> actRunShell id command state
        | ClientAction.Interrupt -> actInterrupt state
        | ClientAction.CompactContext -> actSessionControl ControlRequest.Compact state
        | ClientAction.CyclePermissionMode -> actCyclePermissionMode state
        | ClientAction.StopAgent -> actStopAgent state
        | ClientAction.RemoveReference token -> actRemoveReference token state
        | ClientAction.CopySelection key ->
            match state.interaction.readers.TryFind key with
            | Some reader when reader.SelectedText <> "" ->
                { state with pendingCopy = None }, [ ClientEffect.CopySelection(key, reader) ]
            | _ -> state, []
        | ClientAction.CopyLatest -> actCopyLatest state
        | ClientAction.CopyItem(displayId, field) -> ClientReads.copyItem displayId field state
        | ClientAction.Copy text -> { state with pendingCopy = None }, [ ClientEffect.Copy text ]
        | ClientAction.ValidationFailed(action, text) -> validationFailed action text state
        | ClientAction.Notice text -> actNotice text state
        | ClientAction.Progress text ->
            { state with
                feedback = ClientFeedback.progress text state.feedback },
            []
        | ClientAction.DismissNotice ->
            { state with
                feedback = ClientFeedback.dismiss state.feedback },
            []
        | ClientAction.ExitEmptyComposer -> actExitEmptyComposer state
        | ClientAction.Escape -> actEscape state
        | ClientAction.HandleInterrupt -> actHandleInterrupt state
        | ClientAction.DismissOrInterrupt -> actDismissOrInterrupt state
        | ClientAction.AppendToComposer(target, text) -> actAppendToComposer target text state
        | ClientAction.JumpToLatest -> actJumpToLatest state
        | ClientAction.FocusRegion _ -> state, []
        | ClientAction.Quit -> state, [ ClientEffect.Quit ]
        | ClientAction.QuitAgent -> state, [ ClientEffect.QuitAgent ]

    let private updateCore event (state: ClientSnapshot) =
        match event with
        | ClientEvent.Act action -> updateAction action state
        | ClientEvent.Received notification -> updateNotification notification state
        | ClientEvent.ReferenceSearchDue(target, key, version, queryText) ->
            onReferenceSearchDue target key version queryText state
        | ClientEvent.ClipboardStarted(operation, target, selection) ->
            onClipboardStarted operation target selection state
        | ClientEvent.ClipboardFinished(operation, target, result) -> onClipboardFinished operation target result state
        | ClientEvent.SelectionCopied(key, snapshot) -> onSelectionCopied key snapshot state
        | ClientEvent.GitBranchRead(target, id, directory, branch) -> onGitBranchRead target id directory branch state
        | ClientEvent.Disconnected reason -> onDisconnected reason state
        | ClientEvent.Reconnected -> onReconnected state
        | ClientEvent.ShellOutput(target, id, text) ->
            match state.conversations[target].items.TryFind("shell:" + id) with
            | Some previous -> add target (ClientShell.append text previous) state, []
            | None -> state, []
        | ClientEvent.ShellFinished(target, id, share, result) -> onShellFinished target id share result state

    let private apply event state =
        applyTransition event (updateCore event) state

    /// Apply a validated event. ClientTransition owns validation, navigation, and presentation.
    let internal reduce event state =
        let panel =
            panelState state
            |> ConversationPanelState.ensureWorkspace (state.selected, state.conversations[state.selected].workdir)

        let state =
            { state with
                panelStates = state.panelStates.Add(state.selected, panel) }

        let next, effects = apply event state
        let next = invalidateWorkspace state next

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
