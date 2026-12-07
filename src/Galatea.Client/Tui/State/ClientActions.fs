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
            if state.activeGroup.IsSome then
                ClientOperation.GroupManagement
            else
                ClientOperation.Notice

        { state with
            feedback = localFeedback operation text state
        },
        []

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
                        focusIntent = FocusIntent.Composer
                    }
                lastSession = id
                groupReturn = None
                conversations = state.conversations.Add(id, ClientConversations.fresh state.workdir)
                presentationUpdates = state.presentationUpdates.Add id
                feedback = { state.feedback with progress = None }
            }
            |> PanelRouter.showConversation

        let configured, effects = queryConfiguration true next

        if selectionChanged then
            { configured with
                feedback =
                    { configured.feedback with
                        actionOwner = None
                    }
            },
            effects
        else
            configured, effects

    let private clearPanelFeedback name (state: ClientSnapshot) =
        let panelChanged = state.panel |> Option.map _.name <> Some name

        if panelChanged && (ClientFeedback.actionTransient state.feedback).IsSome then
            { state with
                feedback = { state.feedback with progress = None }
            }
        else
            state

    let private currentInspection (state: ClientSnapshot) =
        match state.panel with
        | Some { state = PanelPage.Item local } -> local.inspection
        | _ -> ItemInspectionState.empty

    let private openPanel openPage (page: PanelPage) (state: ClientSnapshot) =
        let name = page.kind

        let state =
            match name, state.active with
            | PanelKind.Settings, ActiveSurface.Group _ ->
                { state with
                    active = ActiveSurface.Session state.lastSession
                    groupReturn = None
                    interaction =
                        { state.interaction with
                            focusIntent = FocusIntent.Composer
                        }
                }
                |> PanelRouter.showConversation
            | _ -> state

        let state = clearPanelFeedback name state

        let page =
            if name = PanelKind.Question then
                PanelPage.Question(
                    if state.activeGroup.IsSome then
                        QuestionModel.Group state.groupQuestion
                    else
                        QuestionModel.Private(selectedSession state |> Option.bind _.question, None)
                )

            elif name = PanelKind.Rewind then
                let origin = (state.interaction.reader state.readerKey).ScrollState()
                let selected = rewindPrompts state |> List.tryLast |> Option.map fst

                PanelPage.Rewind
                    { RewindState.init with
                        originScroll = Some origin
                        selectedPrompt = selected
                    }
            elif name = PanelKind.Diagnostics then
                PanelPage.Item(ItemPanelState.init ItemMode.Diagnostics (currentInspection state))
            else
                page

        let next =
            match state.panel with
            | Some panel when panel.name = name && panel.owner = state.selected ->
                match panel.state, page with
                | PanelPage.Question current, PanelPage.Question incoming ->
                    PanelRouter.update
                        (fun panel ->
                            { panel with
                                state = PanelPage.Question(QuestionModel.refresh current incoming)
                            })
                        state
                | _ -> state
            | _ -> openPage page state

        let next = OmniPalette.clear next

        match next.panel with
        | None -> next, []
        | Some panel ->
            match name with
            | PanelKind.Hub ->
                let next, sessions = HubActions.search None next
                let next, groups = ClientGroups.list next
                next, sessions @ groups
            | PanelKind.Settings
            | PanelKind.ModelPicker -> readSettings next
            | PanelKind.Context -> requestContext next
            | PanelKind.Profiles -> listProfiles next
            | PanelKind.Rewind when (conversation next).cursor.IsSome -> loadRewindHistory next.selected next
            | PanelKind.Rewind -> history false next.selected None None next
            | PanelKind.Tools -> Tools.initialize true next
            | _ -> initializePanel panel next

    let actOpenPanel name (state: ClientSnapshot) =
        let title = selectedSession state |> Option.bind _.title |> Option.defaultValue ""

        match PanelRouter.tryCreate name title with
        | None -> state, []
        | Some page ->
            let state =
                match state.panel with
                | Some { state = PanelPage.Hub browser } when name = PanelKind.Hub && browser.attentionOnly ->
                    PanelRouter.openPanel page state
                | _ -> state

            let next, effects = openPanel PanelRouter.openPanel page state

            next,
            (if name = PanelKind.Settings then
                 ClientEffect.ReloadThemes :: effects
             else
                 effects)

    let actOpenHub start (state: ClientSnapshot) =
        let focused =
            match start, state.active with
            | (HubStart.Groups | HubStart.Relevant), ActiveSurface.Group cid -> Some(HubRowId.Group cid)
            | _ -> None

        let browser =
            { HubModel.Empty with
                hubStart = start
                focusedRow = focused
            }

        let state =
            state
            |> PanelRouter.update (
                ClientPanel.updateSessions (fun current ->
                    { current with
                        hubStart = start
                        focusedRow = focused
                    })
            )

        openPanel PanelRouter.openPanel (PanelPage.Hub browser) state

    let actOpenModelSettings state =
        openPanel PanelRouter.openPanel (PanelPage.ModelPicker ModelPickerModel.Empty) state

    let actOpenAvatarSettings field state =
        let next, effects = actOpenPanel PanelKind.Settings state

        next
        |> ClientPanelUpdate.update (PanelAction.SetFieldText(FormField.SettingsFilter, ""))
        |> PanelRouter.update (PanelRouter.selectRow PanelMsg.Config (FormField.Avatar field).key),
        effects

    let actBrowseTools (state: ClientSnapshot) =
        match state.panel with
        | Some {
                   state = PanelPage.Settings _ | PanelPage.Context _
               } -> actOpenPanel PanelKind.Tools state
        | _ -> state, []

    let actOpenAttention (state: ClientSnapshot) =
        match state.panel |> Option.bind _.sessions with
        | Some browser when browser.attentionOnly -> openPanel PanelRouter.openPanel (PanelPage.Hub browser) state
        | _ ->
            let page =
                PanelPage.Hub
                    { HubModel.Empty with
                        attentionOnly = true
                    }


            PanelRouter.openPanel page state |> openPanel PanelRouter.openPanel page

    let actOpenCall callId (state: ClientSnapshot) : ClientSnapshot * ClientEffect list =
        match state.panel with
        | Some {
                   state = PanelPage.Call { reference = selected }
               } when selected = callId -> state, []
        | _ ->
            state
            |> clearPanelFeedback PanelKind.Call
            |> PanelRouter.openPanel (PanelPage.Call { reference = callId })
            |> OmniPalette.clear,
            []

    let actVisitSession session destination (state: ClientSnapshot) =
        let covered = PanelRouter.cover state
        let selected, firstEffects = actSelectSession session covered

        let selected =
            { selected with
                panelStack = covered.panelStack
                interaction =
                    { selected.interaction with
                        focusReturns =
                            if selected.active <> covered.active then
                                FocusReturns.setSurface None covered.interaction.focusReturns
                            else
                                covered.interaction.focusReturns
                    }
            }
            |> PanelRouter.restoreReaders covered

        let arrived, nextEffects =
            match destination with
            | SessionDestination.Panel panel -> actOpenPanel panel selected
            | SessionDestination.Call call -> actOpenCall call selected

        arrived, firstEffects @ nextEffects

    let actLoadHistory cursor around (state: ClientSnapshot) =
        let view = conversation state

        match around, historyRead state.selected state with
        | _ when rewindBusy state -> state, []
        | Some target, Some(_, activeAround) when view.session.IsSome && state.connected ->
            change
                state.selected
                (fun value ->
                    { value with
                        desiredHistoryTarget = if activeAround = Some target then None else Some target
                        reveal = if activeAround = Some target then Some target else None
                    })
                state,
            []
        | _ -> history true state.selected cursor around state

    let actSearchHistory (cursor: string option) (state: ClientSnapshot) =
        match state.panel with
        | Some({ state = PanelPage.Search local } as panel) when
            cursor.IsNone
            || cursor = SearchState.moreCursor (PanelRouter.activeRequest state panel).IsSome local
            ->
            let query = local.query.Text.Trim()

            let next, effects =
                readHistory
                    { ConversationQuery.empty with
                        query = Some query
                        cursor = cursor
                    }
                    state

            if effects.IsEmpty || query = local.submittedQuery then
                next, effects
            else
                PanelRouter.update
                    (fun panel ->
                        { panel with
                            state =
                                PanelPage.Search
                                    { local with
                                        submittedQuery = query
                                        page = None
                                        selected = None
                                    }
                        })
                    next,
                effects
        | _ -> state, []

    let actRevealSearchResult id (state: ClientSnapshot) =
        let reader = state.interaction.reader (ReaderKey.Conversation state.selected)

        let returning =
            {
                target = state.selected
                bookmark = reader.Bookmark()
                expanded = (conversation state).expanded
            }

        let next = PanelRouter.cover state

        actLoadHistory
            None
            (Some id)
            { next with
                interaction =
                    { next.interaction with
                        focusReturns = FocusReturns.setSearch (Some returning) next.interaction.focusReturns
                    }
            }

    let actReturnToSearch (state: ClientSnapshot) =
        match FocusReturns.search state.interaction.focusReturns with
        | Some returning when returning.target = state.selected ->
            let next =
                state
                |> change returning.target (fun view ->
                    { view with
                        expanded = returning.expanded
                        reveal = None
                        desiredHistoryTarget = None
                    })
                |> PanelRouter.pop

            let reader = next.interaction.reader (ReaderKey.Conversation returning.target)

            { next with
                interaction =
                    { next.interaction with
                        readers =
                            next.interaction.readers.Add(
                                ReaderKey.Conversation returning.target,
                                reader.RestoreBookmark returning.bookmark
                            )
                        focusReturns = FocusReturns.setSearch None next.interaction.focusReturns
                    }
            },
            []
        | _ -> state, []

    let actRewindPrompt input (state: ClientSnapshot) =
        let scope =
            match state.panel with
            | Some {
                       state = (PanelPage.Rewind _ | PanelPage.Item _)
                       scope = scope
                   } -> Some scope
            | _ -> None

        match pendingRewind state with
        | Some(pending, draft) when draft.input = input ->
            sendAs pending.target scope pending.context pending.request state
        | Some _ ->
            { state with
                feedback =
                    localFeedback
                        ClientOperation.Control
                        "Finish the current prompt edit before selecting another turn."
                        state
            },
            []
        | None ->
            match (conversation state).session with
            | Some session when not (rewindBusy state) ->
                let state =
                    PanelRouter.update
                        (fun panel ->
                            match panel.state with
                            | PanelPage.Rewind local ->
                                { panel with
                                    state =
                                        PanelPage.Rewind
                                            { local with
                                                selectedPrompt = Some input
                                            }
                                }
                            | _ -> panel)
                        state

                let id, next = requestId state

                let version =
                    state.interaction.editors.TryFind(EditorKey.composer state.selected false)
                    |> Option.map (fun editor -> editor.Version, editor.Text)
                    |> Option.defaultValue (0L, "")

                sendAs
                    state.selected
                    scope
                    (RequestContext.PrepareRewind(fst version, snd version))
                    (Request.ReadHistory(
                        id,
                        {
                            session = session
                            view = HistoryReadView.InputDraft(RecordId.create input)
                        }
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
                        backtrackPrimed = false
                    }
            },
            []
        elif state.interaction.backtrackPrimed then
            actOpenPanel PanelKind.Rewind state
        else
            { state with
                interaction =
                    { state.interaction with
                        backtrackPrimed = true
                    }
            },
            []

    let actJumpToLatest (state: ClientSnapshot) =
        let rKey = state.readerKey

        let reader = (state.interaction.reader rKey).JumpToLatest()

        let next =
            { state with
                interaction =
                    { state.interaction with
                        readers = state.interaction.readers.Add(rKey, reader)
                    }
            }

        match state.active with
        | ActiveSurface.Group _ -> next, []
        | ActiveSurface.Session key ->
            next
            |> change key (fun view ->
                { view with
                    reveal = None
                    desiredHistoryTarget = None
                }),
            []

    let actAppendQuestionAnswer session question text (state: ClientSnapshot) =
        let key = answerEditorKey session question state
        let editor = ClientEditors.editor key "" state

        ClientEditors.set key (editor.Replace(editor.Text + text)) state, []

    let actAnswerQuestion session question text (state: ClientSnapshot) =
        let current =
            match state.active with
            | ActiveSurface.Group _ ->
                groupQuestions state
                |> List.exists (fun (sid, _, current) -> sid = session && current.id = question)
            | ActiveSurface.Session _ ->
                selectedSession state
                |> Option.exists (fun value ->
                    value.session = session
                    && (value.question |> Option.exists (fun value -> value.id = question)))

        let operation =
            if state.activeGroup.IsSome then
                ClientOperation.GroupAnswer
            else
                ClientOperation.Answer

        if not current then
            { state with
                feedback = localFeedback operation "This question was already resolved." state
            },
            []
        elif
            String.IsNullOrWhiteSpace text
            || int64 (Encoding.UTF8.GetByteCount text) > ClientLimits.maxMessageUtf8Bytes
        then
            { state with
                feedback = localFeedback operation "Enter a nonempty answer within the message size limit." state
            },
            []
        elif
            pendingAnswers state
            |> List.exists (fun (_, sid, number, _) -> sid = session && number = question)
        then
            state, []
        else
            let state =
                ClientEditors.setText (answerEditorKey session question state) text state

            let id, next = requestId state

            match state.active with
            | ActiveSurface.Session _ ->
                let scope =
                    state.panel
                    |> Option.filter (fun panel -> panel.name = PanelKind.Question)
                    |> Option.map _.scope

                sendRequest scope RequestContext.Default (Request.Answer(id, session, question, text)) next
            | ActiveSurface.Group cid ->
                sendAs cid None (RequestContext.GroupAnswer cid) (Request.Answer(id, session, question, text)) next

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
                                {
                                    entryId = id
                                    offset = entry.text.Length
                                }
                            )

                    displayed.SelectedText
                | _ -> item |> Option.map _.text |> Option.defaultValue ""

        let previous = currentInspection state

        let inspection =
            {
                itemId = id
                text = text
                fromSelection = reader.SelectedText <> ""
                codeBlock = reader.CodeBlockAtCursor
                selectedPartIndex =
                    if id = previous.itemId then
                        previous.selectedPartIndex
                    else
                        None
            }

        state
        |> clearPanelFeedback PanelKind.Item
        |> PanelRouter.openPanel (PanelPage.Item(ItemPanelState.init ItemMode.Actions inspection))
        |> OmniPalette.clear,
        []

    let actToggleDetails id (state: ClientSnapshot) =
        let reader = state.interaction.reader state.readerKey

        let state =
            match reader.Cursor, reader.Entry id with
            | Some(TranscriptPosition.Text position), Some entry when position.entryId = id && entry.expanded ->
                let cursor = TranscriptPosition.Summary { entryId = id; offset = 0 }

                { state with
                    interaction =
                        { state.interaction with
                            readers = state.interaction.readers.Add(state.readerKey, reader.SetCursor cursor)
                        }
                }
            | _ -> state

        let next =
            change
                state.selected
                (fun v ->
                    { v with
                        expanded =
                            if v.expanded.Contains id then
                                v.expanded.Remove id
                            else
                                v.expanded.Add id
                    })
                state

        let view = conversation next

        match view.items.TryFind id with
        | Some value when view.expanded.Contains id ->
            let fields =
                if value.kind = ItemKind.Tool then
                    ClientItem.missingToolFields value
                elif ClientItem.needsTextRead value then
                    [ ClientItem.textField value ]
                else
                    []

            ((next, []), fields)
            ||> List.fold (fun (next, effects) field ->
                let next, added = ClientReads.loadText id field next
                next, effects @ added)
        | _ -> next, []

    let private copyLatestSession (state: ClientSnapshot) =
        let latest =
            (conversation state).timeline.Ordered
            |> List.tryFindBack (fun i -> i.kind = ItemKind.Assistant && i.state = ItemState.Complete)

        match latest with
        | Some reply -> ClientReads.copyItem reply.id (CopyContent.Record RecordField.Text) state
        | None ->
            { state with
                pendingCopy = None
                feedback = localFeedback ClientOperation.Copy "No completed reply is available to copy." state
            },
            []

    let actCopyLatest (state: ClientSnapshot) =
        match state.active with
        | ActiveSurface.Session _ -> copyLatestSession state
        | ActiveSurface.Group _ ->
            let latest =
                (state.interaction.reader state.readerKey).Entries
                |> List.tryFindBack (fun e -> e.kind = TranscriptKind.AssistantMessage && e.complete)

            match latest with
            | Some reply -> { state with pendingCopy = None }, [ ClientEffect.Copy(state.active.target, reply.text) ]
            | None -> validationFailed ClientOperation.Copy "No completed reply is available to copy." state

    let actOpenExternalEditor (state: ClientSnapshot) =
        let state = resolveLocal ClientOperation.ExternalEditor state

        match externalEditorReason state with
        | Some reason -> validationFailed ClientOperation.ExternalEditor reason state
        | None ->
            let key = composerKey state
            let editor = composerEditor state
            let extension = if shellMode state then ".sh" else ".md"

            ClientEditors.set key editor { state with pendingCopy = None },
            [
                ClientEffect.OpenExternalEditor(ExternalEditTarget.Composer key, editor.Version, editor.Text, extension)
            ]

    let actOpenPanelExternalEditor field (state: ClientSnapshot) =
        match state.panel with
        | Some panel when (PanelRouter.activeRequest state panel).IsSome ->
            actNotice "Wait for the current request to finish before opening $EDITOR." state
        | Some panel when
            (panelMultilineFields state.conversationDefaults panel |> List.contains field)
            && not state.interaction.exiting
            ->
            let editor = ClientEditors.pageEditor panel field ""

            let extension =
                match field with
                | FormField.Detail(ConfigFieldId.Instructions | ConfigFieldId.Profile ProfileField.SystemPrompt) ->
                    ".md"
                | _ -> ".txt"

            ClientPanelUpdate.update

                (PanelAction.SetField(field, editor))
                { state with pendingCopy = None },
            [
                ClientEffect.OpenExternalEditor(
                    ExternalEditTarget.Panel(panel.scope, field, state.active),
                    editor.Version,
                    editor.Text,
                    extension
                )
            ]
        | _ -> state, []

    let externalEditFinished target version (result: Result<string, string>) (state: ClientSnapshot) =
        let panelNotice (origin: ActiveSurface) text state =
            { state with
                feedback = localFeedbackFor origin.target ClientOperation.Notice text state
            }

        match target with
        | ExternalEditTarget.Panel(scope, field, origin) ->
            match result with
            | Error reason -> panelNotice origin reason state, []
            | Ok text ->
                match state.panel with
                | Some panel when
                    panel.scope = scope
                    && state.active = origin
                    && (PanelRouter.activeRequest state panel).IsNone
                    && (panel.tryEditor field |> Option.exists (fun editor -> editor.Version = version))
                    ->
                    let next =
                        PanelRouter.update
                            (fun panel ->
                                ClientPanel.withEditor
                                    field
                                    ((ClientEditors.pageEditor panel field "").Replace text)
                                    panel)
                            state

                    let terminal =
                        { next.interaction.terminal with
                            FocusedKey = panel.ControlKey(PanelKeys.entry panel.name field)
                            FocusedRegion = FocusRegion.Panel.key
                        }

                    let next =
                        { next with
                            interaction =
                                { next.interaction with
                                    terminal = terminal
                                }
                        }

                    { next with
                        feedback = ClientFeedback.confirm "Form updated from external editor." next.feedback
                    },
                    []
                | _ ->
                    let id, next = requestId state

                    ClientDrafts.retain id origin (TextEditor text) [] AdmissionState.NotSent next
                    |> panelNotice origin "Panel changed while editing; edited text saved to Alerts",
                    []
        | ExternalEditTarget.Composer key ->
            match result, state.interaction.editors.TryFind key with
            | Error reason, _ -> validationFailed ClientOperation.ExternalEditor reason state
            | Ok text, _ when int64 (System.Text.Encoding.UTF8.GetByteCount text) > ClientLimits.maxMessageUtf8Bytes ->
                validationFailed
                    ClientOperation.ExternalEditor
                    "External editor draft exceeds the message byte limit. Draft unchanged."
                    state
            | Ok text, Some editor when editor.Version = version ->
                let text = text.Replace("\r\n", "\n").Replace('\r', '\n')

                if editor.Text = text then
                    state, []
                else
                    let next, effects = Composer.setEditor key (editor.Replace text) state

                    { next with
                        feedback = ClientFeedback.confirm "Draft updated from external editor." next.feedback
                    },
                    effects
            | Ok _, _ ->
                { state with
                    feedback =
                        ClientFeedback.attention
                            "The draft changed while the editor was open. Kept the current draft."
                            state.feedback
                },
                []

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

        let next, effects = Composer.setEditor edKey updated state

        if
            next.panel.IsSome
            && (next.panel |> Option.map _.scope) = (state.panel |> Option.map _.scope)
        then
            let closed, closeEffects = closePanel next

            closed, effects @ closeEffects
        else
            next, effects

    let actSideQuestion question (state: ClientSnapshot) =
        match (conversation state).session with
        | Some session ->
            let id, next = requestId state
            let opened = PanelRouter.openPanel (PanelPage.Btw(Dialogs.Btw.init question)) next
            sendPanelRequest RequestContext.Default (Request.Btw(id, session, question)) opened
        | None -> state, []

    let actSessionControl create (state: ClientSnapshot) =
        if (conversation state).session.IsNone then
            { state with
                feedback = localFeedback ClientOperation.Control "Send the first message to create this Session." state
            },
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

        SettingsActions.setSessionPermission next state

    let actTogglePlanMode (state: ClientSnapshot) =
        let next =
            match permissionMode None state with
            | SessionPermissionMode.Plan ->
                (conversation state).previousPermissionMode
                |> Option.orElseWith (fun () ->
                    state.conversationDefaults
                    |> Option.bind _.config.permissions
                    |> Option.bind _.mode)
                |> Option.filter (fun mode -> mode = SessionPermissionMode.Auto || mode = SessionPermissionMode.Ask)
                |> Option.defaultValue SessionPermissionMode.Auto
            | _ -> SessionPermissionMode.Plan

        SettingsActions.setSessionPermission next state

    let actStopAgent (state: ClientSnapshot) =
        if state.activeGroup.IsSome then
            state, []
        elif (conversation state).session.IsSome && hasPendingCancel state.selected state then
            state, []
        else
            actSessionControl (fun session -> ControlRequest.Cancel(session, None)) state

    let actInterrupt (state: ClientSnapshot) =
        let view = conversation state

        if state.activeGroup.IsSome then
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
        let filter =
            match panel.name with
            | PanelKind.ModelPicker -> Some(FormField.ModelFilter, PanelList.Models)
            | PanelKind.Settings -> Some(FormField.SettingsFilter, PanelList.SettingsFields)
            | PanelKind.Tools -> Some(FormField.CapabilityQuery, PanelList.Capabilities)
            | PanelKind.Hub -> Some(FormField.HubQuery, PanelList.Hub)
            | PanelKind.PathPicker -> Some(FormField.PathFilter, PanelList.Paths)
            | PanelKind.Profiles -> Some(FormField.ProfileFilter, PanelList.Profiles)
            | _ -> None

        filter
        |> Option.filter (fun (field, _) ->
            ClientEditors.pageText panel field "" <> ""
            || state.focusOrigin.key = Some(panel.ControlKey(PanelKeys.entry panel.name field)))

    let panelEscapeLabel (state: ClientSnapshot) (panel: ClientPanel) =
        match panel.state with
        | PanelPage.Hub { confirmation = Some _ } when (PanelRouter.activeRequest state panel).IsNone -> "Esc Back"
        | PanelPage.ProfileDetail { mode = ProfileDetail.ConfirmDelete _ } when
            (PanelRouter.activeRequest state panel).IsNone
            ->
            "Esc Back"
        | PanelPage.Search { query = query } when query.Length > 0 -> "Esc Clear filter"
        | _ when (panelDismissFilter state panel).IsSome -> "Esc Clear filter"
        | _ when panel.settingField.IsSome || not state.coveredPanels.IsEmpty -> "Esc Back"
        | _ -> "Esc Close"

    let private tryDismissInteraction (state: ClientSnapshot) =
        match state.interaction.omniPalette, state.panel with
        | Some _, _ ->
            Some(
                { state with
                    interaction =
                        { state.interaction with
                            omniPalette = None
                            focusIntent = FocusIntent.OmniClosed
                        }
                },
                []
            )
        | None,
          Some({
                   state = PanelPage.Hub { confirmation = Some _ }
               } as panel) when (PanelRouter.activeRequest state panel).IsNone ->
            Some(HubActions.act DetailAction.CancelHubConfirmation state)
        | None,
          Some({
                   state = PanelPage.ProfileDetail { mode = ProfileDetail.ConfirmDelete _ }
               } as panel) when (PanelRouter.activeRequest state panel).IsNone -> Some(closePanel state)
        | None, Some { state = PanelPage.Search local } when local.query.Length > 0 ->
            let cleared =
                PanelRouter.update
                    (fun panel ->
                        { panel with
                            state =
                                PanelPage.Search
                                    { local with
                                        query = local.query.Replace ""
                                    }
                        })
                    state

            Some(actSearchHistory None cleared)
        | None, Some currentPanel ->
            let clearFilter field =
                ClientPanelUpdate.update (PanelAction.SetFieldText(field, "")) state

            match panelDismissFilter state currentPanel with
            | Some(field, list) ->
                let cleared =
                    clearFilter field |> PanelRouter.requestFocus (fun _ -> list.terminalKey)

                Some(
                    match currentPanel.name with
                    | PanelKind.Hub -> HubActions.search None cleared
                    | PanelKind.Tools -> refreshCapabilities "" cleared
                    | PanelKind.PathPicker ->
                        PanelRouter.update
                            (fun panel ->
                                match panel.state with
                                | PanelPage.PathPicker picker ->
                                    { panel with
                                        state = PanelPage.PathPicker(PathPicker.clearFilter picker)
                                    }
                                | _ -> panel)
                            cleared,
                        []
                    | _ -> cleared, []
                )
            | None when currentPanel.name = PanelKind.PathPicker -> Some(PanelPickers.act PathPickerAction.Cancel state)
            | None when currentPanel.name = PanelKind.ChoicePicker ->
                Some(SettingsActions.actChoicePicker ChoicePickerAction.Cancel state)
            | None when currentPanel.settingField.IsSome ->
                Some(ClientPanelUpdate.update PanelAction.ClearSelectedField state, [])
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
        [
            if stop then
                ClientEffect.QuitAgent true
            else
                ClientEffect.Quit
        ]

    let actExitEmptyComposer (state: ClientSnapshot) =
        let recoveredWork = not state.recoveredDrafts.IsEmpty

        let pendingGroupPost =
            state.pending
            |> Map.exists (fun _ pending -> pending.unconfirmed && pending.operation = ClientOperation.GroupPost)

        let pendingHistoryChange =
            state.pending
            |> Map.exists (fun _ pending ->
                match pending.request with
                | Request.Control(_, ControlRequest.Rewind _)
                | Request.Control(_, ControlRequest.Fork _) -> true
                | _ -> false)

        if recoveredWork || pendingHistoryChange || pendingGroupPost then
            let message =
                if pendingHistoryChange then
                    "Unconfirmed history changes remain. Confirm them before exiting, or use /quit."
                elif pendingGroupPost then
                    "An unconfirmed group post remains. Retry it before exiting, or use /quit."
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
                        backtrackPrimed = false
                    }
            }

        let convReaderKey = unprimed.readerKey

        let convReader = unprimed.interaction.reader convReaderKey

        let activeRegion = unprimed.focusOrigin.region

        if unprimed.interaction.omniPalette.IsSome then
            { unprimed with
                interaction =
                    { unprimed.interaction with
                        omniPalette = None
                        focusIntent = FocusIntent.OmniClosed
                    }
            },
            []
        elif
            convReader.Selection.IsSome
            && (unprimed.panel.IsNone || activeRegion = FocusRegion.Conversation)
        then
            { unprimed with
                interaction =
                    { unprimed.interaction with
                        readers = unprimed.interaction.readers.Add(convReaderKey, convReader.ClearSelection())
                    }
            },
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
                elif unprimed.activeGroup.IsSome || executionActive unprimed then
                    actInterrupt unprimed
                elif shellMode unprimed then
                    Composer.setShellMode false unprimed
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
                || (state.activeGroup.IsNone
                    && not (shellMode state)
                    && not (conversation state).attachments.IsEmpty)
            then
                let cleared = active.Replace ""
                let next, released = clearAttachments state
                let next, changed = Composer.setEditor key cleared next
                next, released @ changed
            else
                actExitEmptyComposer state

    let actDismissOrInterrupt (state: ClientSnapshot) =
        match tryDismissInteraction state with
        | Some result -> result
        | None when executionActive state -> actInterrupt state
        | None -> state, []

    let finish (before: ClientSnapshot) next effects =
        let next = next |> QuestionActions.reconcileQuestion |> selectFeedback

        let next =
            match next.groupSubscription with
            | GroupSubscription.Confirmed group when desiredGroupSubscription next <> Some group ->
                { next with
                    groupSubscription = GroupSubscription.Requested group
                }
            | _ -> next

        let rec refresh current =
            match current.metadataRefresh with
            | target :: rest when current.connected && not (hasPendingMetadata None current) ->
                let current = { current with metadataRefresh = rest }

                match current.conversations.TryFind target |> Option.bind _.session with
                | Some session -> requestSessionMetadata false target session current
                | None -> refresh current
            | _ -> current, []

        let next, panelEffects =
            match next.panel with
            | Some({
                       state = PanelPage.Hub {
                                                 refreshNeeded = true
                                                 confirmation = None
                                             }
                   } as panel) when next.connected && (PanelRouter.activeRequest next panel).IsNone ->
                HubActions.search None next
            | Some {
                       state = PanelPage.PathPicker({ root = None; reading = None } as picker)
                       scope = scope
                   } when before.coveredPanels |> List.exists (fun (covered, _) -> covered.scope = scope) ->
                PanelPickers.resume picker next
            | Some({
                       state = PanelPage.ProfileDetail _ | PanelPage.GroupEditor _
                   } as panel) when
                before.coveredPanels
                |> List.exists (fun (covered, _) -> covered.scope = panel.scope)
                ->
                initializePanel panel next
            | Some({
                       state = PanelPage.Status { snapshot = None }
                   } as panel) when before.panel |> Option.forall (fun previous -> previous.scope <> panel.scope) ->
                if (PanelRouter.activeRequest next panel).IsNone then
                    initializePanel panel next
                else
                    next, []
            | _ -> next, []

        let next, refreshEffects = refresh next

        let next, projectEffects =
            match next.active, next.setup, (conversation next).binding with
            | ActiveSurface.Session _, None, Conversation.Draft draft when
                next.connected
                && (projectResolution next draft.workdir).IsNone
                && not (readingProjectDefaults next draft.workdir)
                && (before.active <> next.active
                    || before.setup.IsSome
                    || (conversation before).Workdir(before.sessions) <> draft.workdir
                    || (before.projectDefaults.IsSome && next.projectDefaults.IsNone))
                ->
                queryConfiguration false next
            | _ -> next, []

        next, effects @ panelEffects @ refreshEffects @ projectEffects


    let actCopy text (state: ClientSnapshot) =
        { state with pendingCopy = None }, [ ClientEffect.Copy(state.active.target, text) ]

    let actReconnect (state: ClientSnapshot) =
        if state.connected || state.reconnecting then
            state, []
        else
            { state with
                connection = ConnectionState.Reconnecting
            },
            [ ClientEffect.Reconnect ]

    let actPanelMessage route scope message state =
        let next, outcome = PanelRouter.updateMessage scope message state

        match outcome with
        | PanelOutcome.Stay -> next, []
        | PanelOutcome.Focus _ -> PanelRouter.applyFocus outcome next, []
        | PanelOutcome.Config message -> route [ PanelCommands.config message ] next
        | PanelOutcome.ConfigDetail message
        | PanelOutcome.Profiles message -> route [ ClientAction.Detail message ] next
        | PanelOutcome.BackdropDim message -> route [ PanelCommands.backdropDim message ] next
        | PanelOutcome.ModelPicker message -> route [ PanelCommands.modelPicker message ] next
        | PanelOutcome.Tools message -> route [ PanelCommands.tools message ] next
        | PanelOutcome.PathPicker command -> PanelPickers.execute command next
        | PanelOutcome.ChoicePicker outcome -> SettingsActions.completeChoice outcome next
        | PanelOutcome.Route intent ->
            match intent with
            | HostIntent.RenameSession title -> rename title next
            | HostIntent.CloseSession -> actSessionControl ControlRequest.Close next
            | HostIntent.Leave stop -> actLeave stop next
            | HostIntent.VisitStatus id -> actVisitSession id (SessionDestination.Panel PanelKind.Status) next
            | HostIntent.VisitTask(id, task) -> actVisitSession id (SessionDestination.Call(CallRef.Task task)) next
            | HostIntent.OpenCall call -> actOpenCall call next
            | HostIntent.Copy text -> actCopy text next
            | HostIntent.Reconnect -> actReconnect next
            | HostIntent.ReadPanel(slot, action) ->
                match next.panel with
                | Some panel ->
                    let key = ReaderKey.Panel(panel.scope, panel.owner, panel.name, Some slot)
                    route [ ClientAction.Reader(key, action) ] next
                | None -> next, []
            | HostIntent.Dismiss -> actEscape next
            | HostIntent.RefreshSessionMetadata -> actRefreshSelectedSessionMetadata next
            | HostIntent.CompactContext -> route [ ClientAction.CompactContext None ] next
            | HostIntent.BrowseTools -> route [ ClientAction.BrowseTools ] next
            | HostIntent.LoadRecordText(id, field) -> route [ ClientAction.LoadRecordText(id, field) ] next
            | HostIntent.CopyRecord(id, field) -> route [ ClientAction.CopyItem(id, field) ] next
            | HostIntent.OpenLink url -> route [ ClientAction.OpenLink url ] next
            | HostIntent.OpenDiagnostics -> route [ ClientAction.OpenPanel PanelKind.Diagnostics ] next
            | HostIntent.ToggleDetails id -> route [ ClientAction.ClosePanel; ClientAction.ToggleDetails id ] next
            | HostIntent.AddExcerpt text -> route [ ClientAction.ClosePanel; ClientAction.InsertComposerText text ] next
            | HostIntent.Notice text -> route [ ClientAction.Notice text ] next
            | HostIntent.DismissNotice -> route [ ClientAction.DismissNotice ] next
            | HostIntent.RestoreRecovered id -> route [ ClientAction.RestoreRecovered id ] next
            | HostIntent.CopyRecovered id -> route [ ClientAction.CopyRecovered id ] next
            | HostIntent.RetryPending id -> route [ ClientAction.RetryPending id ] next
            | HostIntent.Rewind input -> route [ ClientAction.RewindPrompt input ] next
            | HostIntent.ForkBefore(input, close) ->
                route
                    [
                        yield ClientAction.ForkBeforePrompt input
                        if close then
                            yield ClientAction.ClosePanel
                    ]
                    next
            | HostIntent.SearchHistory cursor -> route [ ClientAction.SearchHistory cursor ] next
            | HostIntent.RevealSearchHit(record, entry) ->
                route [ ClientAction.RevealSearchResult(HistoryTarget.displayed record entry) ] next
            | HostIntent.CopyAndDismiss text -> route [ ClientAction.ClosePanel; ClientAction.Copy text ] next
            | HostIntent.CopyRecordAndDismiss(id, field) ->
                route [ ClientAction.ClosePanel; ClientAction.CopyItem(id, field) ] next
