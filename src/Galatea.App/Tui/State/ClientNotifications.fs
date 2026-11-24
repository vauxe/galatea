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

    let private applySessionFacts key (snapshot: SessionSnapshot) (state: ClientSnapshot) =
        let next =
            { state with
                sessionInstance = Some snapshot.instance
                sessions = state.sessions.Add(snapshot.session, snapshot)
                metadataRefresh = state.metadataRefresh |> List.filter ((<>) key)
                feedback = ClientFeedback.resolve (operationOwner key ClientOperation.SessionMetadata) state.feedback }

        let next =
            change
                key
                (fun v ->
                    { v with
                        session = Some snapshot.session
                        workdir = snapshot.binding.workdir
                        providerChoice = BindingChoice.Inherited snapshot.binding.provider
                        modelChoice = BindingChoice.Inherited(Some snapshot.binding.model)
                        effortChoice = BindingChoice.Inherited snapshot.binding.reasoning_effort
                        historyThrough =
                            if v.session = Some snapshot.session then
                                v.historyThrough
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
                        reveal = if v.session = Some snapshot.session then v.reveal else None })
                next

        next

    let private resetSessionHistory key (state: ClientSnapshot) =
        let next =
            change
                key
                (fun view ->
                    let local =
                        view.items
                        |> Map.filter (fun _ item ->
                            item.recordPosition.IsNone && item.call.IsNone && item.turn.IsNone)

                    { view with
                        items = local
                        displayOrder = view.displayOrder |> List.filter local.ContainsKey
                        cursor = None
                        historyLoaded = false
                        historyThrough = None
                        historyRequest = None
                        desiredHistoryTarget = None
                        reveal = None
                        expanded = Set.empty })
                state

        let pending =
            next.pending
            |> Map.map (fun _ pending ->
                match pending.request with
                | Request.ReadHistory _ when pending.target = key -> { pending with current = false }
                | _ -> pending)

        { next with pending = pending }

    let private canClearAttention (snapshot: SessionSnapshot) =
        snapshot.question.IsNone && snapshot.state <> SessionRunState.Waiting

    let private showNewQuestion key (snapshot: SessionSnapshot) (state: ClientSnapshot) (next: ClientSnapshot) =
        let previousQuestion =
            state.sessions.TryFind snapshot.session
            |> Option.bind _.question
            |> Option.map _.id

        let question = snapshot.question

        let editor =
            next.interaction.editors.TryFind(EditorKey.composer next.selected false)

        let view = conversation next

        if
            next.active = ActiveSurface.Session key
            && question.IsSome
            && previousQuestion <> (question |> Option.map _.id)
            && next.panel.IsNone
            && not view.shellMode
            && (editor |> Option.forall (fun value -> value.Length = 0))
        then
            ClientPanels.openPanel (PanelState.Question question) next
        else
            next

    let private applySession (snapshot: SessionSnapshot) (state: ClientSnapshot) =
        let previousOpt = state.sessions.TryFind snapshot.session

        let pathChanged = headRewound snapshot state

        let directoryChanged =
            previousOpt
            |> Option.exists (fun previous -> previous.binding.workdir <> snapshot.binding.workdir)

        let key =
            state.conversations
            |> Map.tryFindKey (fun _ view -> view.session = Some snapshot.session)
            |> Option.defaultWith (fun () ->
                if state.conversations.ContainsKey snapshot.selector then
                    snapshot.selector
                else
                    snapshot.session)

        let stateChangeFeedback =
            match previousOpt with
            | Some previous when state.active = ActiveSurface.Session key ->
                if previous.binding.model <> snapshot.binding.model then
                    Some(sprintf "Session model: %s." snapshot.binding.model)
                elif previous.binding.reasoning_effort <> snapshot.binding.reasoning_effort then
                    Some(sprintf "Reasoning effort: %s." (defaultArg snapshot.binding.reasoning_effort "default"))
                elif previous.binding.workdir <> snapshot.binding.workdir then
                    Some(sprintf "Working directory: %s." snapshot.binding.workdir)
                elif previous.binding.tools <> snapshot.binding.tools then
                    Some(
                        if snapshot.binding.tools.IsEmpty then
                            "Allowed tools cleared."
                        else
                            sprintf "Allowed tools: %s." (String.concat ", " snapshot.binding.tools)
                    )
                elif previous.budget_limit <> snapshot.budget_limit then
                    Some(
                        match snapshot.budget_limit with
                        | Some lim -> sprintf "Token budget: %d." lim
                        | None -> "Token budget cleared."
                    )
                elif previous.state <> snapshot.state && snapshot.state = SessionRunState.Closed then
                    Some "Session closed."
                else
                    None
            | _ -> None

        let next = applySessionFacts key snapshot state

        let next =
            match stateChangeFeedback with
            | Some msg ->
                { next with
                    feedback = ClientFeedback.progress msg next.feedback }
            | None -> next

        let next =
            if pathChanged then
                { resetSessionHistory key next with
                    records = next.records.Remove snapshot.session }
            else
                next

        let attention =
            if canClearAttention snapshot then
                next.attention.Remove snapshot.session
            else
                next.attention.Add snapshot.session

        let next =
            if directoryChanged then
                change
                    key
                    (fun view ->
                        { view with
                            capabilities =
                                view.capabilities
                                |> Option.map (fun capabilities ->
                                    { capabilities with
                                        status = CapabilityStatus.Unavailable
                                        cursor = None
                                        notice = Some "Working directory changed." }) })
                    next
            else
                next

        let next, effects =
            { next with
                attention = attention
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
                        next.pending }
            |> fun current ->
                // A head this client has not read means it has not loaded the conversation or missed records, as
                // after reconnecting.
                let view = current.conversations[key]

                let wasLoaded =
                    state.conversations.TryFind key
                    |> Option.exists (fun previous -> previous.historyLoaded)

                if
                    (pathChanged || missingHead snapshot current)
                    && (key = current.selected || view.historyLoaded || wasLoaded)
                    && view.historyRequest.IsNone
                then
                    history false key None None current
                else
                    current, []

        showNewQuestion key snapshot state next, effects

    let private receivedSession (snapshot: SessionSnapshot) (state: ClientSnapshot) =
        if state.sessionInstance |> Option.exists ((<>) snapshot.instance) then
            state, []
        else
            applySession snapshot state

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
                            shellInputs = view.shellInputs.Add(inputId, displayId) })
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
                            ConversationItems.remove (Set.singleton inputId) v
                        else
                            v

                    { ConversationItems.rename ("pending:" + id) confirmedId v with
                        session = Some session
                        setup =
                            match message.target with
                            | MessageTarget.Selector(_, setup) -> setup
                            | MessageTarget.Session _ -> v.setup })
                next

        let next =
            if wasDraft then
                { next with
                    feedback = ClientFeedback.resolve (localOwner pending.target ClientOperation.Rename) next.feedback }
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
                        record = Some(RecordId.create input) }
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
                            target = MessageTarget.Session session }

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

                if next.selected = pending.target && active then
                    let next = ClientPanels.showConversation next

                    { next with
                        interaction =
                            { next.interaction with
                                focusReturns =
                                    FocusReturns.setSurface
                                        (Some
                                            { key = None
                                              region = FocusRegion.Composer })
                                        next.interaction.focusReturns } }
                else
                    next
            | _ -> next

        let next, effects = requestSessionMetadata false pending.target session next

        { next with
            feedback =
                ClientFeedback.progress
                    "Conversation rewound. Files and external resources were not reverted."
                    next.feedback },
        effects

    let private acceptedAnswer session question (pending: PendingRequest) (next: ClientSnapshot) =
        let next, returnEffects =
            match next.panel with
            | Some panel when
                next.activeChannel.IsNone
                && panel.owner = pending.target
                && (match panel.state with
                    | PanelState.Question(Some value) -> value.id = question
                    | _ -> false)
                ->
                closePanel next
            | _ -> next, []

        let next =
            match pending.context with
            | RequestContext.ChannelAnswer cid when desiredChannelSubscription next <> Some cid -> next
            | _ ->
                { next with
                    feedback = ClientFeedback.progress "Answer recorded." next.feedback }

        match pending.context with
        | RequestContext.ChannelAnswer cid -> ClientChannels.settleAnswer cid session question next, returnEffects
        | _ ->
            let next, metadataEffects = requestSessionMetadata false pending.target session next
            let next, historyEffects = history false pending.target None None next
            next, returnEffects @ metadataEffects @ historyEffects

    let private receivedAccepted id session input sequence (state: ClientSnapshot) =
        match state.pending.TryFind id with
        | None -> state, []
        | Some pending ->
            let active = state.panel |> Option.exists (ClientPanels.matchesRequest pending id)
            let next = confirmAdmission id pending state

            match pending.request with
            | Request.Message message -> acceptedMessage id session input sequence pending message next
            | Request.Control(_, ControlRequest.Fork _) when
                next.active = ActiveSurface.Session pending.target && pending.current
                ->
                selectSession false session next
            | Request.Control(_, ControlRequest.Rewind _) -> acceptedRewind active session pending next
            | Request.Control(_, ControlRequest.Bind _)
            | Request.Control(_, ControlRequest.Budget _) -> next, []
            | Request.Answer(_, _, question, _) -> acceptedAnswer session question pending next
            | Request.Control(_, ControlRequest.Cancel _) when pending.context = RequestContext.ChannelCancel ->
                next, []
            | _ ->
                { next with
                    feedback = ClientFeedback.progress "Sent · waiting for reply" next.feedback },
                []

    let private matchesInlineSave (pending: PendingRequest) (panel: ClientPanel) =
        match pending.context with
        | RequestContext.InlineDefaultSave(scope, field, version) ->
            obj.ReferenceEquals(panel.scope, scope)
            && panel.owner = pending.target
            && panel.settingField = Some field
            && panel.editors[field].Version = version
        | _ -> false

    let private receivedProblem (problem: ProtocolProblem) (state: ClientSnapshot) =
        let initialState = state
        let pending = problem.id |> Option.bind state.pending.TryFind

        let state =
            match pending, problem.id with
            | Some pending, Some id ->
                ClientPanels.reply
                    pending
                    id
                    (fun panel ->
                        { ClientManagementReplies.deleteRefusal problem pending panel with
                            request = None
                            notice = Some problem.text })
                    state
            | _ -> state

        let state =
            match pending with
            | Some({ context = RequestContext.InlineDefaultSave _ } as request) ->
                ClientPanels.mapConfiguration
                    (fun panel ->
                        match panel.state with
                        | PanelState.Settings(settings, editing, _) when matchesInlineSave request panel ->
                            { panel with
                                state = PanelState.Settings(settings, editing, true)
                                notice = Some problem.text }
                        | _ -> panel)
                    state
            | _ -> state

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
                    |> Option.defaultValue state.messageOrder }

        match pending, problem.id with
        | Some request, Some problemId ->
            let applies =
                if request.context = RequestContext.Configuration then
                    currentDefaults request initialState
                else
                    true

            let next =
                if request.current && applies then
                    { next with
                        feedback =
                            ClientFeedback.report
                                (requestOwner request)
                                problemId
                                (Some request.target)
                                problem.text
                                next.feedback }
                else
                    next

            let next =
                if request.context <> RequestContext.Configuration then
                    next
                else
                    change
                        request.target
                        (fun v ->
                            let failedDefaults =
                                request.context = RequestContext.Configuration
                                && currentDefaults request initialState

                            { v with
                                providerChoice =
                                    if failedDefaults then
                                        v.providerChoice.withDefault None
                                    else
                                        v.providerChoice
                                modelChoice =
                                    if failedDefaults then
                                        v.modelChoice.withDefault None
                                    else
                                        v.modelChoice
                                effortChoice =
                                    if failedDefaults then
                                        v.effortChoice.withDefault None
                                    else
                                        v.effortChoice })
                        next

            match request.request with
            | Request.Channel(_, operation) -> ClientChannels.fail problemId operation problem.text next, []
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
                        (ConversationItems.remove (affectedIds |> List.map (fun id -> "pending:" + id) |> Set.ofList))
                        next

                let next = change request.target (fun view -> { view with queued = [] }) next

                let next =
                    (next,
                     { message = message
                       origin = request.messageOrigin }
                     :: waiting
                     |> List.rev)
                    ||> List.fold (fun current queued ->
                        match queued.origin with
                        | MessageOrigin.Composer ->
                            recoverMessage request.target queued.message AdmissionState.Refused current
                        | MessageOrigin.Shell _ ->
                            shellDelivery request.target queued.origin ItemState.NotShared current)

                next, []
            | _ when
                (match request.request with
                 | Request.Settings(_, SettingsRequest.Capabilities _) -> true
                 | _ -> false)
                ->
                if request.current then
                    change
                        request.target
                        (fun view ->
                            { view with
                                capabilities =
                                    view.capabilities
                                    |> Option.map (fun capabilities ->
                                        { capabilities with
                                            status = CapabilityStatus.Failed
                                            notice = Some problem.text }) })
                        next,
                    []
                else
                    next, []
            | _ when
                request.operation = ClientOperation.History
                && (match request.request with
                    | Request.ReadHistory(_, { view = HistoryReadView.Conversation _ }) -> true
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
                        (string<int64> (next.feedback.sequence + 1L))
                        target
                        problem.text
                        next.feedback },
            []
        | _ -> next, []

    let private receivedSettings id (settings: SettingsSnapshot) (state: ClientSnapshot) =
        match state.pending.TryFind id with
        | None -> state, []
        | Some pending ->
            let next =
                { state with
                    pending = state.pending.Remove id }

            if not pending.current then
                next, []
            elif pending.context = RequestContext.Configuration then
                let projectMatches =
                    settings.project
                    |> Option.forall (fun project ->
                        state.conversations.TryFind pending.target
                        |> Option.exists (fun view -> view.workdir = project.workdir))

                if not (currentDefaults pending state) || not projectMatches then
                    next, []
                else
                    let configured =
                        { next with
                            conversationDefaults = Some settings }

                    let next =
                        change
                            pending.target
                            (fun view ->
                                if view.session.IsSome then
                                    view
                                else
                                    let defaults = draft configured view.workdir

                                    { view with
                                        providerChoice = view.providerChoice.withDefault defaults.provider
                                        modelChoice = view.modelChoice.withDefault defaults.model
                                        effortChoice = view.effortChoice.withDefault defaults.effort })
                            configured

                    { next with
                        feedback =
                            if
                                settings.saved.IsNone
                                && pending.target = next.selected
                                && next.feedback.transient.IsNone
                            then
                                ClientFeedback.progress ClientFeedback.unconfiguredModelHint next.feedback
                            else
                                next.feedback },
                    []
            elif
                (match pending.request with
                 | Request.Settings(_, SettingsRequest.Update _) -> true
                 | _ -> false)
            then
                // The write confirms application-wide saved settings, independently of any view's read.
                let retired, remaining =
                    next.pending
                    |> Map.partition (fun _ pending ->
                        match pending.context with
                        | RequestContext.SettingsRead _ -> true
                        | _ -> false)

                let feedback =
                    (next.feedback, next.conversations)
                    ||> Map.fold (fun feedback target _ ->
                        (feedback, [ PanelKind.Settings; PanelKind.ModelPicker ])
                        ||> List.fold (fun feedback panel ->
                            ClientFeedback.resolve (ClientRequests.settingsReadOwner target panel) feedback))

                let next =
                    ClientPanels.mapConfiguration
                        (fun panel ->
                            let panel =
                                if matchesInlineSave pending panel then
                                    ClientPanel.clearSettingEdit panel
                                else
                                    panel

                            { ClientPanel.acceptSettings settings panel with
                                request =
                                    panel.request
                                    |> Option.filter (fun request ->
                                        request <> id && not (retired.ContainsKey request))
                                notice = Some ClientFeedback.defaultsSavedNotice })
                        next

                let configured =
                    { next with
                        conversationDefaults = Some settings }

                let conversations =
                    configured.conversations
                    |> Map.map (fun _ view ->
                        if view.session.IsSome then
                            view
                        else
                            let defaults = draft configured view.workdir

                            { view with
                                providerChoice = view.providerChoice.withDefault defaults.provider
                                modelChoice = view.modelChoice.withDefault defaults.model
                                effortChoice = view.effortChoice.withDefault defaults.effort })

                let saved =
                    { configured with
                        conversations = conversations
                        pending = remaining
                        feedback = feedback }

                match pending.context with
                | RequestContext.DetailSettingsSave SettingsSaveDestination.Parent when
                    state.panel |> Option.exists (ClientPanels.matchesRequest pending id)
                    ->
                    closePanel saved
                | RequestContext.DetailSettingsSave(SettingsSaveDestination.Collection(Some selection)) ->
                    ClientPanels.map
                        (fun panel ->
                            if pending.panelScope = Some panel.scope then
                                let list =
                                    { panel = panel.name
                                      slot = PanelListSlot.Main }

                                { panel with
                                    listSelections = panel.listSelections.Add(list, selection) }
                            else
                                panel)
                        saved,
                    []
                | _ -> saved, []
            elif not (ClientPanels.exists (ClientPanels.matchesRequest pending id) state) then
                next, []
            else
                ClientPanels.reply
                    pending
                    id
                    (fun panel ->
                        { ClientPanel.acceptSettings settings panel with
                            request = None
                            notice = None })
                    next,
                []

    let private updateRecords session update (state: ClientSnapshot) =
        { state with
            records =
                state.records
                |> Map.change session (fun current -> Some(update (defaultArg current SessionRecords.empty))) }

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
                change target (ConversationItems.remove ids) state

    /// Merges display items into a conversation. Existing rows keep their place and longer retained text.
    let private mergeEntries target (entries: ClientItem list) (state: ClientSnapshot) =
        change
            target
            (fun view ->
                let items =
                    entries
                    |> List.fold
                        (fun items entry ->
                            let entry = sharedShell view entry
                            Map.add entry.id (mergeItem (Map.tryFind entry.id items) entry) items)
                        view.items

                ConversationItems.mergeHistory items view)
            state

    /// Rederives a Session's display items after a live record changed. Rows that appear now follow the rows
    /// already shown, in arrival order; existing rows keep their place.
    let private presentRecords session (state: ClientSnapshot) =
        match state.records.TryFind session with
        | Some records ->
            let target = keyFor session state

            SessionRecords.items records
            |> List.fold
                (fun current entry ->
                    let unchanged =
                        current.conversations.TryFind target
                        |> Option.bind (fun view -> view.items.TryFind entry.id)
                        |> Option.exists (fun shown -> shown = mergeItem (Some shown) entry)

                    if unchanged then current else add target entry current)
                state
            |> hideAbandoned target (SessionRecords.abandoned records)
        | None -> state

    let private receivedHistory id (reply: HistoryReply) (state: ClientSnapshot) =
        match state.pending.TryFind id with
        | None -> state, []
        | Some pending ->
            let next =
                { state with
                    pending = state.pending.Remove id }

            match reply with
            | HistoryReply.InputDraft draft ->
                let version =
                    next.interaction.editors.TryFind(EditorKey.composer pending.target false)
                    |> Option.map (fun editor -> editor.Version, editor.Text)
                    |> Option.defaultValue (0L, "")

                let unchanged = pending.context = RequestContext.PrepareRewind version

                match pending.request with
                | Request.ReadHistory(_,
                                      { session = session
                                        view = HistoryReadView.InputDraft input }) when
                    unchanged
                    && pending.current
                    && pending.target = next.selected
                    && (next.panel |> Option.exists (ClientPanels.matchesRequest pending id))
                    && input.value = draft.input
                    ->
                    let controlId, next = requestId next

                    sendBackground
                        pending.target
                        pending.panelScope
                        (RequestContext.RestorePrompt draft)
                        (Request.Control(controlId, ControlRequest.Rewind(session, draft.input)))
                        next
                | _ -> ClientPanels.complete pending id next, []
            | HistoryReply.RecordText slice ->
                match pending.recordRead with
                | Some read -> ClientReads.textReceived pending id read slice next
                | None ->
                    { next with
                        feedback = requestFeedback pending id "Record response has no matching reader." next },
                    []
            | HistoryReply.Conversation _ when
                pending.operation = ClientOperation.History
                && not (currentHistory pending.target id pending.request next)
                ->
                next, []
            | HistoryReply.Conversation records ->
                let session =
                    match pending.request with
                    | Request.ReadHistory(_, read) -> Some read.session
                    | _ -> None

                // The conversation keeps every record it has read, so a call's later results settle its item; a
                // detail or panel page shows only its own records.
                let next =
                    match session with
                    | Some session when pending.operation = ClientOperation.History ->
                        updateRecords
                            session
                            (SessionRecords.addMessages records.messages
                             >> SessionRecords.addTasks records.tasks)
                            next
                    | _ -> next

                let data: HistoryPage =
                    { snapshot = records.snapshot
                      entries =
                        match session |> Option.bind next.records.TryFind with
                        | Some known when pending.operation = ClientOperation.History -> SessionRecords.items known
                        | _ -> RecordProjection.items records.messages records.tasks
                      cursor = records.cursor }

                match pending.operation, pending.request with
                | ClientOperation.History, Request.ReadHistory(_, { view = HistoryReadView.Conversation query }) ->
                    let next =
                        mergeEntries pending.target data.entries next
                        |> fun merged ->
                            match session |> Option.bind next.records.TryFind with
                            | Some known -> hideAbandoned pending.target (SessionRecords.abandoned known) merged
                            | None -> merged

                    let freshCursor = data.cursor
                    let catchingUp = query.after.IsSome
                    let completeWindow = not catchingUp || freshCursor.IsNone

                    let next =
                        change
                            pending.target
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
                                            data.snapshot |> Option.orElse view.historyThrough
                                        else
                                            view.historyThrough })
                            next

                    let next, effects = finishHistory pending.target id next

                    if not effects.IsEmpty then
                        next, effects
                    elif catchingUp && freshCursor.IsSome then
                        requestHistory
                            false
                            pending.target
                            next.conversations[pending.target].reveal
                            { query with cursor = freshCursor }
                            next
                    else
                        next, []
                | ClientOperation.History, _ ->
                    { next with
                        feedback = requestFeedback pending id "History response has no conversation request." next }
                    |> finishHistory pending.target id
                | _ ->
                    ClientPanels.reply
                        pending
                        id
                        (fun panel ->
                            { ClientPanel.acceptHistory data panel with
                                request = None
                                notice = None })
                        next,
                    []

    let private receivedSessions id (data: SessionPage) (state: ClientSnapshot) =
        match state.pending.TryFind id with
        | None -> state, []
        | Some pending ->
            let next =
                { state with
                    pending = state.pending.Remove id }

            if pending.context = RequestContext.SessionMetadata then
                if not pending.current then
                    next, []
                else
                    let requestedSession =
                        match pending.request with
                        | Request.Sessions(_, query) -> query.session_id |> Option.defaultValue ""
                        | _ -> ""

                    let currentSession =
                        state.conversations.TryFind pending.target |> Option.bind _.session

                    if defaultArg currentSession pending.target <> requestedSession then
                        next, []
                    else
                        let snapshot =
                            match data.entries with
                            | [ entry ] when
                                entry.snapshot.session = requestedSession
                                || (currentSession.IsNone && entry.snapshot.selector = requestedSession)
                                ->
                                Some entry.snapshot
                            | _ -> None

                        match snapshot with
                        | None ->
                            let reason = "Chat details could not load. Refresh to try again."

                            { next with
                                feedback = requestFeedback pending id reason next },
                            []
                        | Some snapshot -> receivedSession snapshot next
            else
                match pending.request with
                | Request.Sessions(_, query) when pending.current ->
                    ClientPanels.reply
                        pending
                        id
                        (fun panel ->
                            { ClientPanel.acceptSessions query data panel with
                                request = None
                                notice = None })
                        next,
                    []
                | _ -> next, []

    let private receivedCapabilities id (data: CapabilityPage) (state: ClientSnapshot) =
        match state.pending.TryFind id with
        | None -> state, []
        | Some pending ->
            let next =
                ClientPanels.complete
                    pending
                    id
                    { state with
                        pending = state.pending.Remove id }

            let current = state.conversations[pending.target].capabilities

            let requestQuery, requestCursor =
                match pending.request with
                | Request.Settings(_, SettingsRequest.Capabilities query) -> query.query, query.cursor
                | _ -> "", None

            match current with
            | Some view when pending.current && view.query = requestQuery ->
                let page =
                    if
                        data.session_id <> view.sessionId
                        || (requestCursor.IsSome && view.cursor <> requestCursor)
                    then
                        Error "Tool list changed. Refresh to update."
                    else
                        Ok data

                let updated, feedback =
                    match page with
                    | Ok page ->
                        { view with
                            entries =
                                if requestCursor.IsSome then
                                    (view.entries @ page.entries) |> List.distinctBy _.name
                                else
                                    page.entries
                            cursor = page.cursor
                            status = CapabilityStatus.Ready
                            notice = None },
                        ClientFeedback.progress "Tools refreshed." next.feedback
                    | Error reason ->
                        { view with
                            status = CapabilityStatus.Failed
                            cursor = None
                            notice = Some reason },
                        requestFeedback pending id reason next

                change
                    pending.target
                    (fun view ->
                        { view with
                            capabilities = Some updated })
                    { next with feedback = feedback },
                []
            | _ -> next, []

    let private receivedRenamed id (state: ClientSnapshot) =
        match state.pending.TryFind id with
        | None -> state, []
        | Some _ ->
            let next =
                { state with
                    pending = state.pending.Remove id }

            { next with
                feedback = ClientFeedback.progress "Session renamed." next.feedback },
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
                turn = Some turn }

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
                            step = ModelStep.Inactive })
                    state

            match problem with
            | None -> next
            | Some reason ->
                let turn = RecordProjection.turnAfter session after

                change
                    (keyFor session state)
                    (fun view ->
                        { view with
                            items =
                                view.items
                                |> Map.map (fun _ item ->
                                    if item.turn = Some turn && item.state = ItemState.Streaming then
                                        { item with
                                            state = ItemState.Interrupted
                                            label = "Interrupted · " + reason }
                                    else
                                        item) })
                    next

    let private receivedMessage (message: MessageSnapshot) (state: ClientSnapshot) =
        let next =
            updateRecords message.session (SessionRecords.addMessages [ message ]) state

        let next =
            match message.body with
            | MessageContent.Assistant _
            | MessageContent.Summary _ -> settleStep message.session None next
            | MessageContent.Notice preview -> settleStep message.session (Some preview.text) next
            | MessageContent.Input _
            | MessageContent.Result _ -> next

        let next = presentRecords message.session next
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
        let next = updateRecords task.session (SessionRecords.addTasks [ task ]) state
        presentRecords task.session next, []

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
                        step = ModelStep.Streaming after })
                next,
            effects

    let updateNotification notification (state: ClientSnapshot) =
        match notification with
        | Notification.Profile(id, reply) -> ClientManagementReplies.profileReply id reply state
        | Notification.HostStatus(id, status) -> ClientManagementReplies.hostStatus id status state
        | Notification.Deleted(id, session, count) -> ClientManagementReplies.deleted id session count state
        | Notification.Channel _
        | Notification.ChannelUpdated _
        | Notification.ChannelDeleted _
        | Notification.ChannelMessage _
        | Notification.ChannelDelta _ -> ClientChannels.receive notification state
        | Notification.Subscribed _ -> state, []
        | Notification.Quitting _ ->
            { state with
                feedback = ClientFeedback.progress "Shutting down…" state.feedback },
            []
        | Notification.Host host when state.sessionInstance |> Option.exists ((<>) host.instance) -> state, []
        | Notification.Host host ->
            { state with
                host = Some host
                sessionInstance = Some host.instance },
            []
        | Notification.Session snapshot ->
            let next, effects = receivedSession snapshot state

            // An idle or closed Session can retire live work even when a settling notification was missed.
            let next =
                match snapshot.state, next.records.TryFind snapshot.session with
                | (SessionRunState.Idle | SessionRunState.Closed), Some records when not records.liveTasks.IsEmpty ->
                    updateRecords snapshot.session (fun records -> { records with liveTasks = Set.empty }) next
                | _ -> next

            // A step that stops without a stored turn, such as an interrupted request, ends here.
            if snapshot.stepping then
                next, effects
            else
                settleStep snapshot.session (Some "Stopped.") next, effects
        | Notification.Accepted(id, session, input, sequence) -> receivedAccepted id session input sequence state
        | Notification.Problem problem -> receivedProblem problem state
        | Notification.StartupNotice(instance, index, text) ->
            let display =
                if text = SettingsSnapshot.noModelNotice then
                    ClientFeedback.unconfiguredModelHint
                else
                    text

            { state with
                feedback =
                    ClientFeedback.report
                        (FeedbackOwner.StartupNotice(instance, index))
                        text
                        None
                        display
                        state.feedback },
            []
        | Notification.Settings(id, settings) -> receivedSettings id settings state
        | Notification.History(id, reply) -> receivedHistory id reply state
        | Notification.Sessions(id, data) -> receivedSessions id data state
        | Notification.Capabilities(id, data) -> receivedCapabilities id data state
        | Notification.Renamed(id, _) -> receivedRenamed id state
        | Notification.Message message -> receivedMessage message state
        | Notification.Task task -> receivedTask task state
        | Notification.Delta(session, after, reasoning, text) -> receivedStepDelta session after reasoning text state

    let onSelectionCopied key snapshot (state: ClientSnapshot) =
        { state with
            interaction =
                { state.interaction with
                    readers =
                        state.interaction.readers
                        |> Map.change key (Option.map (fun reader -> reader.ClearCopiedSelection snapshot)) } },
        []

    let onClipboardStarted operation target selection (state: ClientSnapshot) =
        let feedback =
            ClientFeedback.resolve (localOwner target ClientOperation.Copy) state.feedback

        { state with
            interaction =
                { state.interaction with
                    clipboardPending =
                        Some
                            { operation = operation
                              target = target
                              selection = selection } }
            feedback =
                if target = state.selected then
                    ClientFeedback.progress "Copying..." feedback
                else
                    feedback },
        []

    let onClipboardFinished operation target result (state: ClientSnapshot) =
        match state.interaction.clipboardPending with
        | Some pending when pending.operation = operation && pending.target = target ->
            let feedback =
                match result with
                | Ok() -> ClientFeedback.resolve (localOwner target ClientOperation.Copy) state.feedback
                | Error text ->
                    ClientFeedback.report
                        (localOwner target ClientOperation.Copy)
                        operation
                        (Some target)
                        text
                        state.feedback

            let next =
                { state with
                    interaction =
                        { state.interaction with
                            clipboardPending = None }
                    feedback =
                        if Result.isOk result && target = state.selected then
                            ClientFeedback.progress "Copied." feedback
                        else
                            feedback }

            match result, pending.selection with
            | Ok(), Some(key, snapshot) -> onSelectionCopied key snapshot next
            | _ -> next, []
        | _ -> state, []

    let onGitBranchRead target id directory branch (state: ClientSnapshot) =
        match state.conversations.TryFind target with
        | Some view when
            view.gitBranchRequest = Some(id, directory, view.session)
            && view.workdir = directory
            ->
            change
                target
                (fun view ->
                    { view with
                        gitBranchCache = Some(directory, view.session, branch)
                        gitBranchRequest = None })
                state,
            []
        | _ -> state, []

    let onDisconnected reason (state: ClientSnapshot) =
        if not state.connected then
            state, []
        else
            let pendingMessages =
                state.messageOrder
                |> List.choose (fun id ->
                    state.pending.TryFind id
                    |> Option.bind (fun pending ->
                        match pending.request with
                        | Request.Message message when not message.context_only -> Some(pending.target, message)
                        | _ -> None))

            let queued =
                [ for KeyValue(target, view) in state.conversations do
                      for message in view.queued do
                          yield target, message ]

            let retained =
                state.pending
                |> Map.filter (fun _ request ->
                    match request.request, request.context with
                    | Request.Message _, _
                    | Request.Answer _, _
                    | Request.Control(_, ControlRequest.Fork _), _
                    | Request.Control(_, ControlRequest.Rewind _), RequestContext.RestorePrompt _ -> true
                    | _ -> false)

            let next =
                { state with
                    connected = false
                    pendingCopy = None
                    pending = retained
                    metadataRefresh = []
                    conversations =
                        state.conversations
                        |> Map.map (fun _ view ->
                            if view.queued.IsEmpty && view.capabilities.IsNone then
                                view
                            else
                                { view with
                                    queued = []
                                    capabilities =
                                        view.capabilities
                                        |> Option.map (fun capabilities ->
                                            { capabilities with
                                                status = CapabilityStatus.Unavailable
                                                cursor = None
                                                notice = Some "Reconnect to refresh tools." }) })
                    feedback =
                        ClientFeedback.report
                            FeedbackOwner.Connection
                            (string<int64> (state.feedback.sequence + 1L))
                            None
                            (if pendingMessages.IsEmpty then
                                 "Connection dropped. " + reason
                             else
                                 "Connection dropped before confirmation. Check or retry your message.")
                            (state.pending
                             |> Map.fold
                                 (fun feedback id pending ->
                                     if pending.current && pending.context = RequestContext.SessionMetadata then
                                         ClientFeedback.report
                                             (requestOwner pending)
                                             id
                                             (Some pending.target)
                                             "Connection dropped while loading chat details."
                                             feedback
                                     else
                                         feedback)
                                 state.feedback) }

            let views =
                next.conversations
                |> Map.map (fun _ view ->
                    { view with
                        historyRequest = None
                        desiredHistoryTarget = None
                        reveal = None
                        items =
                            view.items
                            |> Map.map (fun _ item ->
                                if item.state = ItemState.Sharing then
                                    { item with
                                        state = ItemState.Unconfirmed }
                                elif item.state = ItemState.Streaming then
                                    { item with
                                        state = ItemState.Interrupted
                                        label = "Interrupted · output may be incomplete"
                                        availability = Some ContentAvailability.Partial }
                                else
                                    item) })

            let next =
                { next with
                    conversations = views
                    presentationUpdates = Set.union next.presentationUpdates (views |> Map.keys |> Set.ofSeq) }

            let next =
                (next, List.rev queued)
                ||> List.fold (fun current (target, queued) ->
                    match queued.origin with
                    | MessageOrigin.Composer -> recoverMessage target queued.message AdmissionState.NotSent current
                    | MessageOrigin.Shell _ -> shellDelivery target queued.origin ItemState.NotShared current)

            let next =
                (next, List.rev pendingMessages)
                ||> List.fold (fun current (target, message) ->
                    recoverMessage target message AdmissionState.Unknown current)

            ClientPanels.map
                (fun panel ->
                    { panel with
                        request = panel.request |> Option.filter retained.ContainsKey })
                (ClientChannels.disconnected state.pending next),
            []

    let onReconnected (state: ClientSnapshot) =
        let next =
            { state with
                connected = true
                sessionInstance = None
                host = None
                hostStatus = None
                metadataRefresh =
                    state.selected :: (state.conversations |> Map.keys |> Seq.toList)
                    |> List.distinct
                feedback =
                    ClientFeedback.progress
                        ("Reconnected.")
                        (ClientFeedback.resolve FeedbackOwner.Connection state.feedback) }

        let next, browser = ClientChannels.list None next

        let refreshed, effects =
            match next.panel with
            | Some({ state = PanelState.Settings _ | PanelState.ModelPicker _ | PanelState.SettingsDetail(SettingsDetail.Collection _,
                                                                                                          _) } as panel) ->
                querySettings (RequestContext.SettingsRead panel.name) (SettingsRequest.Get None) next
            | Some { state = PanelState.Status } ->
                let id, next = requestId next
                sendRequest RequestContext.Default (Request.HostStatus id) next
            | Some { state = PanelState.Profiles _ | PanelState.SettingsDetail(SettingsDetail.SessionProfile _, _) | PanelState.ChannelDetail(ChannelDetail.Add(_,
                                                                                                                                                                ChannelMemberSource.Profile,
                                                                                                                                                                _)) } ->
                let id, next = requestId next
                sendRequest RequestContext.Default (Request.Profile(id, ProfileRequest.List)) next
            | Some { state = PanelState.ProfileDetail(ProfileDetail.Loading name) } ->
                let id, next = requestId next
                sendRequest RequestContext.Default (Request.Profile(id, ProfileRequest.Get name)) next
            | _ -> next, []

        refreshed, browser @ effects

    let onShellFinished target id share result (state: ClientSnapshot) =
        let entry, message = ClientShell.capture id share result

        let next =
            change
                target
                (fun view ->
                    { view with
                        shellRunning = None
                        shellPending = false })
                state
            |> add target entry

        if not share then
            next, []
        else
            let origin = MessageOrigin.Shell entry.id

            let sent, effects = beginMessage target ("shell-" + id) message origin next

            let accepted =
                sent.pending.ContainsKey("shell-" + id)
                || (sent.conversations[target].queued
                    |> List.exists (fun queued -> queued.message.id = "shell-" + id))

            (if accepted then
                 sent
             else
                 shellDelivery target origin ItemState.NotShared sent),
            effects
