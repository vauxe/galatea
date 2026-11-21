namespace Galatea.Tui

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
                        toolDetails = Map.empty
                        includedInputs = Set.empty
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
            key = next.selected
            && question.IsSome
            && previousQuestion <> (question |> Option.map _.id)
            && next.panel.IsNone
            && not view.shellMode
            && (editor |> Option.forall (fun value -> value.Length = 0))
        then
            ClientPanels.openPanel PanelKind.Question (question |> Option.map ClientPanelData.Question) next
        else
            next

    let private applyCall (call: CallSnapshot) (state: ClientSnapshot) =
        match state.calls.TryFind call.call with
        | Some prior when prior.sequence > call.sequence -> state, []
        | _ ->
            let target = keyFor call.session state

            let next =
                { state with
                    calls = state.calls.Add(call.call, call) }

            let next =
                if state.calls.TryFind call.call = Some call then
                    next
                else
                    change
                        target
                        (fun view ->
                            { view with
                                toolDetails = view.toolDetails.Remove call.call })
                        next

            let next =
                if call.state = CallRunState.Settled && call.problem.IsSome then
                    change
                        target
                        (fun view ->
                            let items =
                                view.items
                                |> Map.map (fun _ i ->
                                    if i.turn = Some call.call && i.state = ItemState.Streaming then
                                        { i with
                                            state = ItemState.Interrupted
                                            label =
                                                "Interrupted"
                                                + (call.problem
                                                   |> Option.map (fun p -> " · " + p)
                                                   |> Option.defaultValue "") }
                                    else
                                        i)

                            { view with items = items })
                        next
                else
                    next

            next, []

    let private applySession (snapshot: SessionSnapshot) (state: ClientSnapshot) =
        let previousOpt = state.sessions.TryFind snapshot.session

        let pathChanged = headRewound snapshot state

        let bindingChanged =
            previousOpt
            |> Option.exists (fun previous -> previous.binding <> snapshot.binding)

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
            | Some previous when key = state.selected ->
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

        let capabilities =
            if bindingChanged then
                next.capabilities
                |> Map.change
                    key
                    (Option.map (fun view ->
                        { view with
                            status = CapabilityStatus.Unavailable
                            cursor = None
                            notice = Some "Session binding changed. Refresh capabilities." }))
            else
                next.capabilities

        // A Session with nothing running or waiting has no live Calls, even if their settling events were missed.
        let next =
            if snapshot.state = SessionRunState.Idle || snapshot.state = SessionRunState.Closed then
                { next with
                    calls =
                        next.calls
                        |> Map.filter (fun _ call ->
                            call.session <> snapshot.session || call.state = CallRunState.Settled) }
            else
                next

        let next, effects =
            { next with
                attention = attention
                capabilities = capabilities
                pending =
                    if bindingChanged then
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
                { next with
                    shellInputs = next.shellInputs.Add("input:" + input, displayId) }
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
                        session = Some session })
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

        let waiting = next.queued.TryFind pending.target |> Option.defaultValue []

        let next =
            { next with
                queued = next.queued.Remove pending.target }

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

    let private acceptedRewind session (pending: PendingRequest) (next: ClientSnapshot) =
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

                if next.selected = pending.target && next.activePanel = pending.view then
                    { next with
                        activePanel = None
                        interaction =
                            { next.interaction with
                                panelOrigin =
                                    Some
                                        { key = None
                                          region = FocusRegion.Composer } } }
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
        let next =
            match next.panel with
            | Some panel when
                panel.owner = pending.target
                && next.activePanel = pending.view
                && (match panel.data with
                    | Some(ClientPanelData.Question value) -> value.id = question
                    | _ -> false)
                ->
                { next with activePanel = None }
            | _ -> next

        let next =
            { next with
                feedback = ClientFeedback.progress "Answer recorded." next.feedback }

        let next, metadataEffects = requestSessionMetadata false pending.target session next
        let next, historyEffects = history false pending.target None None next
        next, metadataEffects @ historyEffects

    let private receivedAccepted id session input sequence (state: ClientSnapshot) =
        match state.pending.TryFind id with
        | None -> state, []
        | Some pending ->
            let next = confirmAdmission id pending state

            match pending.request with
            | Request.Message message -> acceptedMessage id session input sequence pending message next
            | Request.Control(_, ControlRequest.Fork _) when next.selected = pending.target && pending.current ->
                applyAction (ClientAction.SelectSession session) (selectSession false session) next
            | Request.Control(_, ControlRequest.Rewind _) -> acceptedRewind session pending next
            | Request.Answer(_, _, question, _) -> acceptedAnswer session question pending next
            | _ ->
                { next with
                    feedback = ClientFeedback.progress "Accepted; waiting for the resulting state." next.feedback },
                []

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
                        { panel with
                            request = None
                            notice = Some problem.text })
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
                change
                    request.target
                    (fun v ->
                        let failedDefaults =
                            request.context = RequestContext.Configuration
                            && currentDefaults request initialState

                        { v with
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
            | Request.Message message ->
                let waiting =
                    if message.target.IsSelector then
                        next.queued.TryFind request.target |> Option.defaultValue []
                    else
                        []

                let affectedIds = message.id :: (waiting |> List.map _.message.id)

                let next =
                    change
                        request.target
                        (ConversationItems.remove (affectedIds |> List.map (fun id -> "pending:" + id) |> Set.ofList))
                        next

                let next =
                    { next with
                        queued = next.queued.Remove request.target }

                let next =
                    (next,
                     { message = message
                       origin = request.messageOrigin }
                     :: waiting)
                    ||> List.fold (fun current queued ->
                        match queued.origin with
                        | MessageOrigin.Composer ->
                            recoverMessage request.target queued.message AdmissionState.Refused current
                        | MessageOrigin.Shell _ ->
                            shellDelivery request.target queued.origin ItemState.NotShared current)

                { next with
                    drafts =
                        { next.drafts with
                            submitted =
                                affectedIds
                                |> List.fold (fun drafts id -> drafts.Remove id) next.drafts.submitted
                            retainedNewer =
                                markRetainedAdmission message.id AdmissionState.Refused next.drafts.retainedNewer } },
                []
            | _ when
                (match request.request with
                 | Request.Settings(_, SettingsRequest.Capabilities _) -> true
                 | _ -> false)
                ->
                let capabilities =
                    if request.current then
                        next.capabilities
                        |> Map.change
                            request.target
                            (Option.map (fun view ->
                                { view with
                                    status = CapabilityStatus.Failed
                                    notice = Some problem.text }))
                    else
                        next.capabilities

                { next with
                    capabilities = capabilities },
                []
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
                                        modelChoice = view.modelChoice.withDefault defaults.model
                                        effortChoice = view.effortChoice.withDefault defaults.effort })
                            configured

                    { next with
                        feedback =
                            if
                                (settings.effective.kind = ProviderKind.Stub)
                                && pending.target = next.selected
                                && next.feedback.transient.IsNone
                            then
                                ClientFeedback.progress ClientFeedback.demoEchoNotice next.feedback
                            else
                                next.feedback },
                    []
            elif
                (match pending.request with
                 | Request.Settings(_, SettingsRequest.SetDefaults _) -> true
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
                        (feedback, ClientPanels.configurationNames)
                        ||> List.fold (fun feedback panel ->
                            ClientFeedback.resolve (ClientRequests.settingsReadOwner target panel) feedback))

                let next =
                    ClientPanels.mapConfiguration
                        (fun _ panel ->
                            { ClientPanel.withData (Some(ClientPanelData.Settings settings)) panel with
                                request = panel.request |> Option.filter (fun id -> not (retired.ContainsKey id))
                                notice = Some "Defaults saved. Restart the backend to apply them." })
                        next

                let confirmed =
                    { next with
                        pending = remaining
                        feedback = feedback }

                let submitted =
                    match pending.request with
                    | Request.Settings(_, request) -> request
                    | _ -> invalidOp "Defaults confirmation requires a settings request."

                ClientEditors.confirmDefaults pending.target submitted settings confirmed,

                []
            elif ClientPanels.pending pending.target id state |> Option.isNone then
                next, []
            else
                let next = ClientEditors.refreshDefaults pending.target settings next

                ClientPanels.reply
                    pending
                    id
                    (fun panel ->
                        { ClientPanel.withData (Some(ClientPanelData.Settings settings)) panel with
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
    let private hideAbandoned session (state: ClientSnapshot) =
        match state.records.TryFind session with
        | None -> state
        | Some records ->
            let gone = SessionRecords.abandoned records

            if gone.IsEmpty then
                state
            else
                let owner (item: ClientItem) =
                    item.record |> Option.map (fun record -> record.value.Split('/', 2)[0])

                let ids =
                    state.conversations.TryFind(keyFor session state)
                    |> Option.map (fun view ->
                        view.items
                        |> Map.filter (fun _ item -> owner item |> Option.exists gone.Contains)
                        |> Map.keys
                        |> Set.ofSeq)
                    |> Option.defaultValue Set.empty

                if ids.IsEmpty then
                    state
                else
                    change (keyFor session state) (ConversationItems.remove ids) state

    /// Merges display items into a conversation. Existing rows keep their place and longer retained text.
    let private mergeEntries target (entries: HistoryItem list) (state: ClientSnapshot) =
        let entries = entries |> List.map ofHistoryItem

        change
            target
            (fun view ->
                let items =
                    entries
                    |> List.fold
                        (fun items entry ->
                            let entry = sharedShell state view entry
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
                    let entry = ofHistoryItem entry

                    let unchanged =
                        current.conversations.TryFind target
                        |> Option.bind (fun view -> view.items.TryFind entry.id)
                        |> Option.exists (fun shown -> shown = mergeItem (Some shown) entry)

                    if unchanged then current else add target entry current)
                state
            |> hideAbandoned session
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
                    && pending.view = next.activePanel
                    && pending.view.IsSome
                    && input.value = draft.input
                    ->
                    let controlId, next = requestId next

                    sendBackground
                        pending.target
                        pending.view
                        (RequestContext.RestorePrompt draft)
                        (Request.Control(controlId, ControlRequest.Rewind(session, draft.input)))
                        next
                | _ -> next, []
            | HistoryReply.ContentBytes slice ->
                match pending.contentRead with
                | Some read -> ClientReads.contentReceived pending id read slice next
                | None ->
                    { next with
                        feedback = requestFeedback pending id "Content response has no matching reader." next },
                    []
            | HistoryReply.RecordText slice ->
                match pending.recordRead with
                | Some read -> ClientReads.textReceived pending id read slice next
                | None ->
                    { next with
                        feedback = requestFeedback pending id "Record response has no matching reader." next },
                    []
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

                match pending.operation, historySnapshot pending.request data with
                | ClientOperation.History, _ when not (currentHistory pending.target id pending.request next) ->
                    next, []
                | ClientOperation.History, Error reason ->
                    { next with
                        feedback = requestFeedback pending id reason next }
                    |> finishHistory pending.target id
                | ClientOperation.History, Ok(query, snapshot) ->
                    let included =
                        data.entries
                        |> List.collect (fun entry ->
                            entry.metadata
                            |> Option.bind _.included_inputs
                            |> Option.defaultValue []
                            |> List.map ((+) "input:"))
                        |> Set.ofList

                    let next =
                        change
                            pending.target
                            (fun view ->
                                { view with
                                    includedInputs = Set.union view.includedInputs included })
                            next

                    let next =
                        mergeEntries pending.target data.entries next
                        |> fun merged ->
                            match session with
                            | Some session -> hideAbandoned session merged
                            | None -> merged

                    // Tasks read with history restore their Calls, such as one waiting for approval after attaching.
                    let next =
                        match session |> Option.bind next.records.TryFind with
                        | Some known ->
                            let chain = SessionRecords.chain known

                            records.tasks
                            |> List.fold
                                (fun current task -> applyCall (RecordProjection.call chain task) current |> fst)
                                next
                        | None -> next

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
                                            snapshot |> Option.orElse view.historyThrough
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
                | ClientOperation.Detail, _ ->
                    let next =
                        ClientPanels.reply pending id (fun panel -> { panel with request = None }) next

                    let groups = data.entries |> List.map ofHistoryItem |> List.groupBy _.call

                    change
                        pending.target
                        (fun view ->
                            let details =
                                (view.toolDetails, groups)
                                ||> List.fold (fun details (callId, records) ->
                                    match callId with
                                    | Some call -> details.Add(call, records)
                                    | None -> details)

                            { view with toolDetails = details })
                        next,
                    []
                | _ ->
                    ClientPanels.reply
                        pending
                        id
                        (fun panel ->
                            { ClientPanel.withData (Some(ClientPanelData.History data)) panel with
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

                    if currentSession <> Some requestedSession then
                        next, []
                    else
                        let snapshot =
                            match data.entries with
                            | [ entry ] when entry.snapshot.session = requestedSession -> Some entry.snapshot
                            | _ -> None

                        match snapshot with
                        | None ->
                            let reason = "Session metadata is unavailable. Refresh to try again."

                            { next with
                                feedback = requestFeedback pending id reason next },
                            []
                        | Some snapshot -> receivedSession snapshot next
            else
                browserReply pending id (ClientPanelData.Sessions data) state next, []

    let private receivedCapabilities id (data: CapabilityPage) (state: ClientSnapshot) =
        match state.pending.TryFind id with
        | None -> state, []
        | Some pending ->
            let next =
                { state with
                    pending = state.pending.Remove id }

            let current = state.capabilities.TryFind pending.target

            let requestQuery, requestCursor =
                match pending.request with
                | Request.Settings(_, SettingsRequest.Capabilities query) -> query.query, query.cursor
                | _ -> "", None

            match current with
            | Some view when pending.current && view.query = requestQuery ->
                let page =
                    if data.session_id <> view.sessionId then
                        Error "Capability response belongs to another Session."
                    elif
                        requestCursor.IsSome
                        && (view.version <> data.version || view.cursor <> requestCursor)
                    then
                        Error "Capabilities changed while paging. Refresh the list."
                    else
                        Ok data

                let updated, feedback =
                    match page with
                    | Ok page ->
                        let refreshedFeedback =
                            if next.feedback.transient = Some "Refreshing capabilities..." then
                                ClientFeedback.progress "Capabilities refreshed." next.feedback
                            else
                                next.feedback

                        { view with
                            entries = (view.entries @ page.entries) |> List.distinctBy _.id
                            cursor = page.cursor
                            version = page.version
                            status = CapabilityStatus.Ready
                            notice = None },
                        refreshedFeedback
                    | Error reason ->
                        { view with
                            status = CapabilityStatus.Failed
                            cursor = None
                            notice = Some reason },
                        requestFeedback pending id reason next

                { next with
                    feedback = feedback
                    capabilities = next.capabilities.Add(pending.target, updated) },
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
        let current = state.calls.TryFind turn

        if current |> Option.exists (fun c -> c.state <> CallRunState.Running) then
            state, []
        else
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
                |> Option.exists (fun item ->
                    item.source <> ClientItemSource.Local || item.state <> ItemState.Streaming)
            then
                state, []
            else
                add target entry state, []

    /// The position a model step's Call sorts at: after every record the client has read.
    let private stepPosition session (state: ClientSnapshot) =
        1L
        + (state.records.TryFind session
           |> Option.map SessionRecords.position
           |> Option.defaultValue 0L)

    /// Ends the streaming model step of a Session, marking unfinished text interrupted when it carries a problem.
    let private settleStep session (problem: string option) (state: ClientSnapshot) =
        match state.records.TryFind session |> Option.bind _.step with
        | None -> state, []
        | Some after ->
            let call =
                RecordProjection.modelCall
                    session
                    (RecordProjection.turnAfter session after)
                    (stepPosition session state)
                    CallRunState.Settled
                    problem

            state
            |> updateRecords session (fun records -> { records with step = None })
            |> applyCall call

    let private receivedMessage (message: MessageSnapshot) (state: ClientSnapshot) =
        let next =
            updateRecords message.session (SessionRecords.addMessages [ message ]) state

        let next, effects =
            match message.kind with
            | MessageKind.Assistant
            | MessageKind.Summary -> settleStep message.session None next
            | MessageKind.Notice -> settleStep message.session message.text next
            | MessageKind.Input
            | MessageKind.Result -> next, []

        let next = presentRecords message.session next
        let target = keyFor message.session next

        // The selected conversation reads its history once, so later synchronization knows where it stands.
        if
            target = next.selected
            && next.connected
            && next.conversations.TryFind target
               |> Option.exists (fun view -> not view.historyLoaded && view.historyRequest.IsNone)
        then
            let loaded, more = history false target None None next
            loaded, effects @ more
        else
            next, effects

    let private receivedTask (task: TaskSnapshot) (state: ClientSnapshot) =
        let next = updateRecords task.session (SessionRecords.addTasks [ task ]) state
        let chain = next.records[task.session] |> SessionRecords.chain
        let next, effects = applyCall (RecordProjection.call chain task) next
        presentRecords task.session next, effects

    /// Streamed text opens the step's model Call on its first delta, then appends to the provisional turn.
    let private receivedStepDelta session (after: string option) reasoning text (state: ClientSnapshot) =
        let turn = RecordProjection.turnAfter session after

        let next, opened =
            match state.records.TryFind session |> Option.bind _.step with
            | Some _ -> state, []
            | None ->
                let call =
                    RecordProjection.modelCall session turn (stepPosition session state) CallRunState.Running None

                state
                |> updateRecords session (fun records -> { records with step = Some after })
                |> applyCall call

        let next, effects = receivedDelta session turn reasoning text next
        next, opened @ effects

    let updateNotification notification (state: ClientSnapshot) =
        match notification with
        | Notification.Quitting _ ->
            { state with
                feedback =
                    ClientFeedback.progress
                        "Agent shutdown requested. External cleanup may still be running."
                        state.feedback },
            []
        | Notification.Host host when state.sessionInstance |> Option.exists ((<>) host.instance) -> state, []
        | Notification.Host host ->
            { state with
                host = Some host
                sessionInstance = Some host.instance },
            []
        | Notification.Session snapshot ->
            let next, effects = receivedSession snapshot state

            // A step that stops without a stored turn, such as an interrupted request, ends here.
            if snapshot.state = SessionRunState.Running then
                next, effects
            else
                let next, settled = settleStep snapshot.session (Some "Stopped.") next
                next, effects @ settled
        | Notification.Accepted(id, session, input, sequence) -> receivedAccepted id session input sequence state
        | Notification.Problem problem -> receivedProblem problem state
        | Notification.Settings(id, settings) -> receivedSettings id settings state
        | Notification.History(id, reply) -> receivedHistory id reply state
        | Notification.Sessions(id, data) -> receivedSessions id data state
        | Notification.Capabilities(id, data) -> receivedCapabilities id data state
        | Notification.Renamed(id, _) -> receivedRenamed id state
        | Notification.Message message -> receivedMessage message state
        | Notification.Task task -> receivedTask task state
        | Notification.Delta(session, after, reasoning, text) -> receivedStepDelta session after reasoning text state

    let onReferenceSearchDue target key version queryText (state: ClientSnapshot) =
        if
            target = state.selected
            && state.panel |> Option.exists (fun panel -> panel.name = PanelKind.Reference)
            && state.interaction.referenceOrigin
               |> Option.exists (fun (owner, _) -> owner = target)
            && state.interaction.editors.TryFind key
               |> Option.exists (fun editor -> editor.Version = version)
            && panelText PanelField.ReferenceQuery "" state = queryText
        then
            applyAction (ClientAction.SearchReferences target) (searchReferences target) state
        else
            state, []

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

            let queuedMessages =
                state.queued
                |> Map.toList
                |> List.collect (fun (target, messages) ->
                    messages
                    |> List.filter (fun queued -> queued.origin = MessageOrigin.Composer)
                    |> List.map (fun queued -> target, queued.message))

            let queuedShells =
                state.queued
                |> Map.toList
                |> List.collect (fun (target, messages) -> messages |> List.map (fun queued -> target, queued.origin))

            let queuedIds =
                state.queued
                |> Map.toSeq
                |> Seq.collect (fun (_, messages) -> messages |> Seq.map _.message.id)
                |> Set.ofSeq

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
                    capabilities =
                        state.capabilities
                        |> Map.map (fun _ view ->
                            { view with
                                status = CapabilityStatus.Unavailable
                                cursor = None
                                notice = Some "Disconnected. Refresh capabilities after reconnecting." })
                    queued = Map.empty
                    feedback =
                        ClientFeedback.report
                            FeedbackOwner.Connection
                            (string<int64> (state.feedback.sequence + 1L))
                            None
                            ("Disconnected: "
                             + reason
                             + ". Pending admission is unknown; inspect or retry the same request explicitly.")
                            (state.pending
                             |> Map.fold
                                 (fun feedback id pending ->
                                     if pending.current && pending.context = RequestContext.SessionMetadata then
                                         ClientFeedback.report
                                             (requestOwner pending)
                                             id
                                             (Some pending.target)
                                             "Disconnected before Session metadata arrived."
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
                (next, pendingMessages)
                ||> List.fold (fun current (target, message) ->
                    recoverMessage target message AdmissionState.Unknown current)

            let next =
                (next, queuedMessages)
                ||> List.fold (fun current (target, message) ->
                    recoverMessage target message AdmissionState.NotSent current)

            let next =
                (next, queuedShells)
                ||> List.fold (fun current (target, origin) -> shellDelivery target origin ItemState.NotShared current)

            { next with
                drafts =
                    { next.drafts with
                        submitted = next.drafts.submitted |> Map.filter (fun id _ -> not (queuedIds.Contains id)) } },
            []

    let onReconnected (state: ClientSnapshot) =
        let next =
            { state with
                connected = true
                sessionInstance = None
                host = None
                metadataRefresh =
                    state.selected :: (state.conversations |> Map.keys |> Seq.toList)
                    |> List.distinct
                feedback =
                    ClientFeedback.progress
                        ("Reconnected; refreshing Session state and retained history.")
                        (ClientFeedback.resolve FeedbackOwner.Connection state.feedback) }

        next, []

    let onShellFinished target id share result (state: ClientSnapshot) =
        let entry, shell, message = ClientShell.capture state.machineName id share result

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

            let sent, effects =
                beginMessage target ("shell-" + id) message origin (Some shell) next

            let accepted =
                sent.pending.ContainsKey("shell-" + id)
                || (sent.queued.TryFind target
                    |> Option.exists (List.exists (fun queued -> queued.message.id = "shell-" + id)))

            (if accepted then
                 sent
             else
                 shellDelivery target origin ItemState.NotShared sent),
            effects
