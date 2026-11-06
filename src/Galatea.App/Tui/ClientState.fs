namespace Galatea.Tui

open System
open System.IO
open System.Text
open System.Text.Json
open System.Text.Json.Nodes
open Galatea.Protocol
open Galatea.Terminal

module ClientState =
    open ClientConversations
    open ClientRequests
    open ClientReads

    /// Count both deferred creation messages and sent messages awaiting admission.
    /// Accepted messages waiting for a model reply do not consume this capacity.
    let messageAdmissionLimit = 128

    let hasPendingCapture target (state: ClientSnapshot) =
        state.pending
        |> Map.exists (fun _ pending ->
            pending.target = target
            && (match pending.context with
                | RequestContext.Capture _ -> true
                | _ -> false))

    let hasPendingMetadata target (state: ClientSnapshot) =
        state.pending
        |> Map.exists (fun _ pending ->
            pending.current
            && pending.context = RequestContext.SessionMetadata
            && Option.forall ((=) pending.target) target)

    let hasPendingCancel target (state: ClientSnapshot) =
        state.pending
        |> Map.exists (fun _ pending ->
            pending.target = target
            && match pending.request with
               | Request.Control(_, ControlRequest.Cancel _) -> true
               | _ -> false)

    let isRestored id (state: ClientSnapshot) =
        state.submittedDrafts.TryFind id |> Option.exists _.recoveryPresented

    let metadataFailure target (state: ClientSnapshot) =
        state.feedback.conditions.TryFind(operationOwner target ClientOperation.SessionMetadata)
        |> Option.map _.text

    let private localAction =
        function
        | ClientAction.AnswerQuestion _ -> Some ClientOperation.Answer
        | ClientAction.RenameSession _ -> Some ClientOperation.Rename
        | ClientAction.SendMessage _
        | ClientAction.SubmitDraft _ -> Some ClientOperation.Message
        | ClientAction.BeginGoalEdit
        | ClientAction.ReviewGoalEdit
        | ClientAction.ApplyGoalEdit
        | ClientAction.SendControl(ControlRequest.Goal _) -> Some ClientOperation.Goal
        | ClientAction.CopyLatest
        | ClientAction.CopyItem _
        | ClientAction.CopySelection _
        | ClientAction.Copy _ -> Some ClientOperation.Copy
        | ClientAction.SendControl(ControlRequest.Budget _) -> Some ClientOperation.Budget
        | ClientAction.SendControl(ControlRequest.Bind _)
        | ClientAction.SetBinding _
        | ClientAction.ClearEffort -> Some ClientOperation.Binding
        | ClientAction.PauseAgent
        | ClientAction.ResumeAgent
        | ClientAction.StopAgent
        | ClientAction.CompactContext
        | ClientAction.ForkConversation
        | ClientAction.RewindPrompt _
        | ClientAction.SendControl _ -> Some ClientOperation.Control
        | ClientAction.RunShell _ -> Some ClientOperation.Shell
        | ClientAction.RefreshSelectedSessionMetadata -> Some ClientOperation.SessionMetadata
        | ClientAction.RefreshCapabilities _ -> Some(ClientOperation.Settings SettingsOperation.Capabilities)
        | ClientAction.InspectReference _
        | ClientAction.RemoveReference _ -> Some ClientOperation.References
        | ClientAction.RetryPending _ -> Some ClientOperation.Retry
        | ClientAction.RestoreRecovered _
        | ClientAction.ReturnNewerDraft _
        | ClientAction.CopyRecovered _ -> Some ClientOperation.Recovery
        | ClientAction.LoadContentPart _ -> Some ClientOperation.ContentBytes
        | ClientAction.QueryWorkspace request ->
            Some(ClientOperation.Workspace(WorkspaceAction.operation request.action))
        | ClientAction.QueryConfiguration -> Some ClientOperation.Configuration
        | ClientAction.ApplyDefaults -> Some(ClientOperation.Settings SettingsOperation.SetDefaults)
        | ClientAction.QuerySettings request -> Some(ClientOperation.Settings(SettingsRequest.operation request))
        | ClientAction.QueryHistory request -> Some(ClientOperation.ofHistory request)
        | ClientAction.SendRequest request -> Some(ClientOperation.ofRequest request)
        | _ -> None

    let noticeDetails (state: ClientSnapshot) = ClientFeedback.details state.feedback

    let panelModel state =
        state.panelModels.TryFind state.selected
        |> Option.defaultValue TerminalPanelModel.empty

    let pageState (state: ClientSnapshot) =
        state.panel |> Option.map _.view |> Option.defaultValue PanelViewState.Empty

    let internal refreshGitBranch state =
        let view = state.conversations[state.selected]

        if
            String.IsNullOrWhiteSpace view.workdir
            || not (Path.IsPathFullyQualified view.workdir)
        then
            state, []
        elif
            view.gitBranchRequest
            |> Option.exists (fun (_, directory, session) -> directory = view.workdir && session = view.session)
        then
            state, []
        else
            let id, next = requestId state

            change
                state.selected
                (fun view ->
                    { view with
                        gitBranchRequest = Some(id, view.workdir, view.session) })
                next,
            [ ClientEffect.ReadGitBranch(state.selected, id, view.workdir) ]

    let private browserReply (pending: PendingRequest) id data before state =
        let accepted =
            match pending.request with
            | Request.Workspace(_, { action = WorkspaceAction.List _ }) -> ownsDirectory pending before
            | _ -> pending.current && (ClientPanels.pending pending.target id before).IsSome

        match pending.view with
        | Some view when accepted ->
            ClientPanels.update
                view
                (fun panel ->
                    let updated = ClientPanel.applyResponse pending.request data panel

                    { updated with
                        request = if panel.request = Some id then None else panel.request
                        notice = if panel.request = Some id then None else panel.notice })
                state
        | _ -> state

    let create workdir selector =
        { selected = selector
          requestPrefix = Guid.NewGuid().ToString("N")
          requestSequence = 0L
          workdir = workdir
          machineName = Environment.MachineName
          conversations = Map.ofList [ selector, fresh workdir ]
          sessionInstance = None
          host = None
          sessions = Map.empty
          calls = Map.empty
          pending = Map.empty
          queued = Map.empty
          messageOrder = []
          submittedDrafts = Map.empty
          recoveredDrafts = Map.empty
          retainedNewerDrafts = Map.empty
          metadataRefresh = []
          shellInputs = Map.empty
          recordProgress = Map.empty
          pendingCopy = None
          conversationDefaults = None
          capabilities = Map.empty
          workView = ClientWorkView.Conversation
          viewSequence = 0L
          settingsView = 0L
          panels = Map.ofList [ 0L, ClientPanel.create selector PanelKind.Settings None ]
          activePanel = None
          panelModels = Map.empty
          interaction = TerminalInteractionState.empty
          connected = true
          feedback = ClientFeedback.empty
          attention = Set.empty }

    let private draft state workdir =
        let model, effort =
            match state.conversationDefaults with
            | Some settings ->
                match settings.project with
                | Some project when project.workdir = workdir -> Some project.model, project.reasoning_effort
                | _ -> Some settings.effective.model, settings.effective.reasoning_effort
            | None -> None, None

        { fresh workdir with
            modelChoice = BindingChoice.Inherited model
            effortChoice = BindingChoice.Inherited effort }

    let conversation state = state.conversations[state.selected]

    let gitBranch state =
        let view = conversation state

        match view.gitBranchCache with
        | Some(directory, session, branch) when directory = view.workdir && session = view.session -> branch
        | _ -> None

    let readerPanel state =
        (conversation state).reader
        |> Option.map (fun reader ->
            { ClientPanel.create state.selected reader.kind reader.data with
                request = reader.request
                notice = reader.notice })

    let selectedSession state =
        match (conversation state).session with
        | Some id -> state.sessions.TryFind id
        | None ->
            state.sessions
            |> Map.toSeq
            |> Seq.map snd
            |> Seq.tryFind (fun s -> s.selector = state.selected)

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

    let private pendingFork session (state: ClientSnapshot) =
        state.pending
        |> Map.toSeq
        |> Seq.tryPick (fun (_, pending) ->
            match pending.request with
            | Request.Control(_, ControlRequest.Fork(source, _, _)) when source = session -> Some pending
            | _ -> None)

    let rewindCandidates (state: ClientSnapshot) =
        let view = conversation state

        view.displayOrder
        |> List.rev
        |> List.choose (fun id -> view.items.TryFind id)
        |> List.filter (fun item ->
            item.kind = ItemKind.User
            && item.record.IsSome
            && item.metadata
               |> Option.exists (fun value ->
                   ClientJson.field "starts_turn" value
                   |> Option.exists (fun field -> field.ValueKind = JsonValueKind.True)))

    let canBacktrack (state: ClientSnapshot) =
        let view = conversation state

        let editor =
            state.interaction.editors.TryFind(EditorKey.composer state.selected false)

        state.connected
        && view.session.IsSome
        && not view.shellMode
        && view.references.IsEmpty
        && not (hasPendingCapture state.selected state)
        && editor |> Option.forall (fun editor -> editor.Length = 0)
        && not (hasPendingCancel state.selected state)
        && selectedSession state
           |> Option.exists (fun session ->
               session.running_calls = 0
               && session.state <> SessionRunState.Running
               && session.state <> SessionRunState.Ended)

    /// Admission belongs to the request, even after the shared question resolves or its panel closes.
    let pendingAnswers (state: ClientSnapshot) =
        state.pending
        |> Map.toList
        |> List.choose (fun (id, pending) ->
            match pending.request with
            | Request.Answer(_, _, question, text) when pending.target = state.selected -> Some(id, question, text)
            | _ -> None)

    let hasQuestions state =
        (selectedSession state |> Option.bind _.question |> Option.isSome)
        || not (pendingAnswers state).IsEmpty

    let private nonempty text =
        if String.IsNullOrEmpty text then None else Some text

    let workspace action state =
        let view = conversation state

        ClientAction.QueryWorkspace
            { target =
                match view.session with
                | Some id -> WorkspaceTarget.Session id
                | None -> WorkspaceTarget.Directory view.workdir
              action = action }

    let queryHistory query state =
        ClientAction.QueryHistory
            { session = (conversation state).session |> Option.defaultValue ""
              view = HistoryReadView.Conversation query }

    let private currentDefaults (pending: PendingRequest) state =
        pending.current
        && match pending.request with
           | Request.Settings(_, SettingsRequest.Get workdir) ->
               workdir
               |> Option.forall (fun directory ->
                   state.conversations.TryFind pending.target
                   |> Option.exists (fun view -> view.session.IsNone && view.workdir = directory))
           | _ -> false

    let sessionQuery (model: PanelViewState) =
        { SessionsQuery.empty with
            include_ended = true
            attention_only = model.attentionOnly
            query = Some model.sessionQuery
            directory = nonempty model.directoryFilter
            state = model.stateFilter }

    let control create state =
        let target = (conversation state).session |> Option.defaultValue state.selected

        ClientAction.SendControl(create target)

    let private requestContext request state =
        match request with
        | Request.Workspace(_, { action = WorkspaceAction.CaptureText _ | WorkspaceAction.CaptureFile _ }) ->
            state.interaction.referenceOrigin
            |> Option.bind (fun (owner, start) ->
                state.interaction.editors.TryFind((EditorKey.composer owner false))
                |> Option.filter (fun editor -> owner = state.selected && start <= editor.Cursor)
                |> Option.map (fun editor ->
                    let mutable ending = editor.Cursor

                    while ending < editor.Length && not (Char.IsWhiteSpace editor.Text[ending]) do
                        ending <- ending + 1

                    (EditorKey.composer owner false), editor.Version, start, ending - start))
            |> RequestContext.Capture
        | Request.Settings(_, SettingsRequest.Get _) ->
            RequestContext.SettingsRead(state.panel |> Option.map _.name |> Option.defaultValue PanelKind.Settings)
        | _ -> RequestContext.Default

    let private requestSessionMetadata target session state =
        let id, next = requestId state

        let request =
            Request.Sessions(
                id,
                { SessionsQuery.empty with
                    session_id = Some session
                    include_ended = true }
            )

        sendAs target None RequestContext.SessionMetadata request next

    let private sendRequest context request (state: ClientSnapshot) =
        let view =
            match request, context with
            | Request.Settings(_, SettingsRequest.SetDefaults _), _
            | _, RequestContext.Configuration -> None
            | Request.Workspace(_, { action = WorkspaceAction.Preview _ | WorkspaceAction.GitDiff _ }), _ when
                state.panel |> Option.forall (fun panel -> panel.name <> PanelKind.Reference)
                ->
                None
            | _ ->
                state.activePanel
                |> Option.orElseWith (fun () ->
                    if state.workView = ClientWorkView.Settings then
                        Some state.settingsView
                    else
                        None)

        let next, effects = sendAs state.selected view context request state

        if effects.IsEmpty then
            next, effects
        else
            let id = Request.id request

            let next =
                match request with
                | Request.Settings(_, SettingsRequest.SetDefaults _) ->
                    ClientPanels.mapConfiguration (fun _ panel -> { panel with notice = None }) next
                | Request.Workspace(_, { action = WorkspaceAction.Preview _ | WorkspaceAction.GitDiff _ }) when
                    next.panel |> Option.exists (fun panel -> panel.name = PanelKind.Reference)
                    ->
                    next
                | Request.Workspace(_, ({ action = WorkspaceAction.Preview _ | WorkspaceAction.GitDiff _ } as payload)) ->
                    let kind =
                        match payload.action with
                        | WorkspaceAction.Preview _ -> PanelKind.Files
                        | _ -> PanelKind.Changes

                    let path = WorkspaceAction.path payload.action

                    let next =
                        { next with
                            workView = ClientWorkView.Conversation
                            activePanel = None }

                    change
                        next.selected
                        (fun view ->
                            let previous =
                                view.reader
                                |> Option.filter (fun reader -> reader.kind = kind && reader.path = path)

                            { view with
                                readerVisible = true
                                reader =
                                    Some
                                        { kind = kind
                                          path = path
                                          request = Some id
                                          data = previous |> Option.bind _.data
                                          notice = None } })
                        next
                | _ -> next

            next, effects

    let private rename title state =
        match (conversation state).session with
        | None ->
            { state with
                feedback = localFeedback ClientOperation.Rename "Send a message before naming this Session." state },
            []
        | Some _ when String.IsNullOrWhiteSpace title ->
            { state with
                feedback = localFeedback ClientOperation.Rename "Enter a Session title." state },
            []
        | Some _ when
            state.pending
            |> Map.exists (fun _ pending ->
                pending.target = state.selected
                && (match pending.request with
                    | Request.Rename _ -> true
                    | _ -> false))
            ->
            { state with
                feedback = localFeedback ClientOperation.Rename "A rename request is already pending." state },
            []
        | Some session ->
            let id, state = requestId state

            let payload: RenameRequest = { session_id = session; title = title }

            sendAs state.selected None RequestContext.Default (Request.Rename(id, payload)) state

    let private requestHistory target reveal (query: ConversationQuery) state =
        let view = state.conversations[target]

        match view.session with
        | None -> state, []
        | Some _ when not state.connected || view.historyRequest.IsSome -> state, []
        | Some session ->
            let id, state = requestId state

            let request =
                Request.ReadHistory(
                    id,
                    { session = session
                      view = HistoryReadView.Conversation query }
                )

            let next =
                change
                    target
                    (fun value ->
                        { value with
                            historyRequest = Some(id, reveal)
                            reveal = reveal |> Option.orElse value.reveal })
                    state

            sendAs target None RequestContext.Default request next

    let private historyBoundary target state =
        state.conversations[target].session
        |> Option.bind state.sessions.TryFind
        |> Option.filter (fun snapshot ->
            state.sessionInstance = Some snapshot.instance && snapshot.history_position > 0L)
        |> Option.map _.history_position

    let private synchronizeHistory target state =
        let view = state.conversations[target]

        match historyBoundary target state with
        | Some boundary when
            (target = state.selected || view.historyLoaded)
            && boundary > defaultArg view.historyThrough 0L
            ->
            requestHistory
                target
                None
                { query = None
                  around = None
                  record = None
                  cursor = None
                  after = view.historyThrough |> Option.filter (fun position -> position <= boundary)
                  through = Some boundary
                  pageSize = 32 }
                state
        | _ -> state, []

    let private history target (cursor: string option) (around: HistoryTarget option) state =
        if
            cursor.IsNone
            && around.IsNone
            && state.conversations[target].historyThrough.IsSome
        then
            synchronizeHistory target state
        else
            requestHistory
                target
                around
                { query = None
                  around = around |> Option.map _.record
                  record = None
                  cursor = cursor
                  after = None
                  through =
                    if cursor.IsNone && around.IsNone then
                        historyBoundary target state
                    else
                        None
                  pageSize = 32 }
                state

    let private historySnapshot request (data: HistoryPage) =
        match request with
        | Request.ReadHistory(_, { view = HistoryReadView.Conversation query }) ->
            match data.snapshot with
            | None when query.through.IsNone -> Ok(query, None)
            | None -> Error "History response omitted its snapshot boundary."
            | Some position when query.through |> Option.exists ((<>) position) ->
                Error "History response does not match the requested snapshot boundary."
            | Some position -> Ok(query, Some position)
        | _ -> Error "History response has no conversation request."

    let private finishHistory target id state =
        match state.conversations.TryFind target with
        | Some view when view.historyRequest |> Option.exists (fun (request, _) -> request = id) ->
            let wanted = view.desiredHistoryTarget

            let next =
                change
                    target
                    (fun value ->
                        { value with
                            historyRequest = None
                            desiredHistoryTarget = None })
                    state

            match wanted with
            | Some targetId -> history target None (Some targetId) next
            | None -> next, []
        | _ -> state, []

    let private currentHistory target id request state =
        match state.conversations.TryFind target, request with
        | Some view, Request.ReadHistory(_, read) ->
            view.historyRequest |> Option.exists (fun (active, _) -> active = id)
            && view.session = Some read.session
        | _ -> false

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
                    item.metadata
                    |> Option.map (ClientJson.text "command")
                    |> Option.filter (String.IsNullOrWhiteSpace >> not)
                elif item.kind = ItemKind.User then
                    item.fullText.TryFind RecordField.Text
                    |> Option.orElseWith (fun () ->
                        if
                            item.availability = Some ContentAvailability.Chunked
                            || item.availability = Some ContentAvailability.Unavailable
                            || (item.parts |> List.exists (fun part -> part.kind <> ContentPartKind.Text))
                        then
                            None
                        else
                            Some item.text)
                else
                    None)
            |> Seq.toList

        let local =
            match state.interaction.shellHistory.TryFind state.selected with
            | Some commands when shell -> commands
            | _ -> []

        local @ retained
        |> List.filter (String.IsNullOrEmpty >> not)
        |> List.distinct
        |> List.toArray

    let private inputNavigation direction state =
        let shell = (conversation state).shellMode
        let key = (EditorKey.composer state.selected shell)

        let editor =
            state.interaction.editors.TryFind key
            |> Option.defaultWith (fun () -> TextEditor())

        let navigation =
            match state.interaction.historyPositions.TryFind key with
            | Some(entries, index) when
                not editor.HasSelection
                && (if direction > 0 then
                        editor.Cursor = 0
                    else
                        editor.Cursor = editor.Length)
                && index >= 0
                && index < entries.Length
                && editor.Text = entries[index]
                ->
                Some(entries, index)
            | _ when direction > 0 && editor.Length = 0 && not editor.HasSelection -> Some(inputHistory shell state, -1)
            | _ -> None

        navigation
        |> Option.bind (fun (entries, index) ->
            if entries.Length = 0 then
                None
            else
                Some(key, entries, min (entries.Length - 1) (index + direction)))

    let canBrowseInput direction state =
        (inputNavigation direction state).IsSome

    let private updateEditor (key: EditorKey) (change: TextEditor -> TextEditor) (state: ClientSnapshot) =
        let current =
            state.interaction.editors.TryFind key
            |> Option.defaultWith (fun () -> TextEditor())

        let updated = change current

        if obj.ReferenceEquals(current, updated) then
            state
        else
            let completion =
                state.interaction.completions.TryFind key
                |> Option.defaultWith (fun () -> CommandCompletion())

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
                        completions =
                            if textChanged then
                                state.interaction.completions.Add(key, completion.TextChanged(updated.Text))
                            else
                                state.interaction.completions } }

    let private recoverMessage target (message: Message) admission (state: ClientSnapshot) =
        if message.context_only then
            state
        elif state.recoveredDrafts.ContainsKey message.id then
            { state with
                recoveredDrafts =
                    state.recoveredDrafts
                    |> Map.change message.id (Option.map (fun draft -> { draft with admission = admission })) }
        elif isRestored message.id state then
            state
        else
            let submitted = state.submittedDrafts.TryFind message.id

            let editor, clearedVersion =
                submitted
                |> Option.bind _.editor
                |> Option.defaultValue (TextEditor(message.text), -1L)

            let references = submitted |> Option.map _.references |> Option.defaultValue []

            let markRecovered state =
                { state with
                    submittedDrafts =
                        state.submittedDrafts
                        |> Map.change message.id (Option.map (fun draft -> { draft with recoveryPresented = true })) }

            let key = (EditorKey.composer target false)
            let current = state.interaction.editors.TryFind key

            let canRestore =
                (state.conversations.TryFind target
                 |> Option.exists (fun view -> view.references.IsEmpty))
                && (current
                    |> Option.exists (fun value ->
                        value.Version = clearedVersion && value.Text = "" && clearedVersion >= 0L))

            if canRestore then
                let interaction =
                    { state.interaction with
                        editors = state.interaction.editors.Add(key, editor) }

                let state =
                    change
                        target
                        (fun view ->
                            { view with
                                references = references @ view.references })
                        state

                { state with interaction = interaction } |> markRecovered
            else
                { state with
                    recoveredDrafts =
                        state.recoveredDrafts.Add(
                            message.id,
                            { target = target
                              text = message.text
                              references = references
                              editor = editor
                              admission = admission }
                        ) }
                |> markRecovered

    let private markRetainedAdmission id admission (drafts: Map<string, RetainedNewerDraft>) =
        drafts
        |> Map.change
            id
            (Option.map (fun retained ->
                { retained with
                    recovered =
                        { retained.recovered with
                            admission = admission } }))

    let private clearRenameDraft (target: string) (title: string) (state: ClientSnapshot) =
        let key = (EditorKey.composer target false)

        updateEditor
            key
            (fun editor ->
                let command = editor.Text.Trim()

                if
                    command.StartsWith("/rename ", StringComparison.Ordinal)
                    && command.Substring(8) = title
                then
                    editor.Replace ""
                else
                    editor)
            state

    let messageReason target (state: ClientSnapshot) =
        if not state.connected then
            Some "Disconnected; reconnect before sending."
        elif
            selectedSession { state with selected = target }
            |> Option.exists (fun session -> session.state = SessionRunState.Ended)
        then
            Some "This Session has ended. Start a new conversation to send a message."
        else
            None

    let private beginMessage
        (target: string)
        (references: CapturedContent list)
        (id: string)
        (text: string)
        (origin: MessageOrigin)
        (capture: JsonElement option)
        (state: ClientSnapshot)
        =
        let contextOnly = origin.shellDisplayId.IsSome

        match state.conversations.TryFind target with
        | None ->
            { state with
                feedback = localFeedback ClientOperation.Message "The originating conversation is unavailable." state },
            []
        | Some _ when (messageReason target state).IsSome ->
            { state with
                feedback = localFeedback ClientOperation.Message (messageReason target state).Value state },
            []
        | Some _ when not contextOnly && hasPendingCapture target state ->
            { state with
                feedback =
                    localFeedback
                        ClientOperation.Message
                        ("Reference capture is still in progress. The draft has been kept; send after capture finishes.")
                        state },
            []
        | Some _ when String.IsNullOrWhiteSpace text && (contextOnly || references.IsEmpty) -> state, []
        | Some _ when
            int64 text.Length > ClientLimits.maxMessageUtf8Bytes
            || int64 (Encoding.UTF8.GetByteCount text) > ClientLimits.maxMessageUtf8Bytes
            ->
            { state with
                feedback =
                    localFeedback
                        ClientOperation.Message
                        (if contextOnly then
                             sprintf
                                 "Shell output exceeds the %d-byte message limit and remains local."
                                 ClientLimits.maxMessageUtf8Bytes
                         else
                             sprintf
                                 "Message exceeds the %d-byte UTF-8 limit. Shorten it or add a file reference; the draft and references were kept."
                                 ClientLimits.maxMessageUtf8Bytes)
                        state },
            []
        | Some _ when
            (state.pending
             |> Map.toSeq
             |> Seq.sumBy (fun (_, pending) ->
                 match pending.request with
                 | Request.Message _ -> 1
                 | _ -> 0))
            + (state.queued |> Map.toSeq |> Seq.sumBy (snd >> List.length))
            >= messageAdmissionLimit
            ->
            { state with
                feedback =
                    localFeedback
                        ClientOperation.Message
                        (if contextOnly then
                             "Too many messages are awaiting admission. Shell output remains local."
                         else
                             "Too many messages are awaiting admission. The draft has been kept; wait for receipts or resolve unconfirmed messages.")
                        state },
            []
        | Some view ->
            let creating =
                state.pending
                |> Map.exists (fun _ pending ->
                    pending.target = target
                    && match pending.request with
                       | Request.Message { target = MessageTarget.Selector _ } -> true
                       | _ -> false)

            let message =
                { id = id
                  target =
                    match view.session with
                    | Some session -> MessageTarget.Session session
                    | None ->
                        MessageTarget.Selector(
                            target,
                            Some view.workdir,
                            view.modelChoice.explicitValue,
                            view.effortChoice.explicitValue
                        )
                  text = text
                  attachments = []
                  captures = if contextOnly then [] else references |> List.map _.token
                  context_only = contextOnly
                  capture = capture }

            let label =
                if contextOnly then
                    "User shell · sharing"
                else
                    "You · sending"

            let next =
                match origin.shellDisplayId with
                | Some _ -> shellDelivery target origin ItemState.Sharing state
                | None ->
                    add
                        target
                        (item ("pending:" + id) ItemKind.User label text ClientItemSource.Local ItemState.Sending)
                        state

            let next, effects =
                if creating then
                    let waiting = next.queued.TryFind target |> Option.defaultValue []

                    { next with
                        queued = next.queued.Add(target, waiting @ [ { message = message; origin = origin } ]) },
                    []
                else
                    sendAs target None (RequestContext.Message origin) (Request.Message message) next

            if contextOnly then
                next, effects
            else
                let captured = references |> List.map _.token |> Set.ofList

                let next =
                    if references.IsEmpty then
                        next
                    else
                        change
                            target
                            (fun view ->
                                { view with
                                    references =
                                        view.references |> List.filter (fun r -> not (captured.Contains r.token)) })
                            next

                { next with
                    submittedDrafts =
                        next.submittedDrafts.Add(
                            id,
                            { references = references
                              editor = None
                              recoveryPresented = false }
                        ) },
                effects

    let private reconcileFeedback event (before: ClientSnapshot) (next: ClientSnapshot) (effects: ClientEffect list) =
        let mutable feedback = next.feedback

        let report owner operation target text =
            feedback <- ClientFeedback.report owner operation target text feedback

        for effect in effects do
            match effect with
            | ClientEffect.Send request ->
                next.pending.TryFind(Request.id request)
                |> Option.iter (fun pending ->
                    let owner = requestOwner pending

                    match event with
                    | ClientEvent.Act _ when pending.target = next.selected ->
                        feedback <-
                            { feedback with
                                actionOwner = Some owner }
                    | _ -> ())
            | ClientEffect.SavePreferences _ ->
                feedback <-
                    { feedback with
                        actionOwner = Some FeedbackOwner.Preferences }
            | _ -> ()

        match event with
        | ClientEvent.Received(Notification.HistoryLimit retainedBytes) ->
            match retainedBytes with
            | Some bytes ->
                report
                    FeedbackOwner.HistoryLimit
                    "history_limit"
                    None
                    (sprintf
                        "History cleanup cannot meet its payload budget: %d bytes remain protected. Cleanup will retry."
                        bytes)
            | None -> feedback <- ClientFeedback.resolve FeedbackOwner.HistoryLimit feedback
        | ClientEvent.PreferencesSaved(operation, result) when before.interaction.preferencesPending = Some operation ->
            match result with
            | Ok() -> feedback <- ClientFeedback.resolve FeedbackOwner.Preferences feedback
            | Error text ->
                report FeedbackOwner.Preferences operation None ("Interface preferences were not saved: " + text)
        | ClientEvent.Received(Notification.Problem problem) ->
            match problem.id |> Option.bind before.pending.TryFind with
            | Some pending ->
                let owner = requestOwner pending

                let applies =
                    if pending.context = RequestContext.Configuration then
                        currentDefaults pending before
                    elif
                        (match pending.request with
                         | Request.Workspace(_, { action = WorkspaceAction.Preview _ | WorkspaceAction.GitDiff _ }) ->
                             true
                         | _ -> false)
                    then
                        before.conversations.TryFind pending.target
                        |> Option.bind _.reader
                        |> Option.exists (fun reader -> reader.request = problem.id)
                    else
                        true

                if pending.current && applies then
                    report owner problem.id.Value (Some pending.target) problem.text
            | None when problem.id.IsNone ->
                let target = problem.session |> Option.map (fun session -> keyFor session next)

                let owner = FeedbackOwner.Server problem.session

                report owner (string (feedback.sequence + 1L)) target problem.text
            | None -> ()
        | ClientEvent.Act(ClientAction.ChangePreferences(_, false)) ->
            feedback <- ClientFeedback.resolve FeedbackOwner.Preferences feedback
        | _ -> ()

        // A new submission deliberately supersedes recovered delivery failures in
        // that draft. Unresolved operations in other drafts remain owned there.
        match event with
        | ClientEvent.Act(ClientAction.SubmitDraft _)
        | ClientEvent.Act(ClientAction.SendMessage _) when not effects.IsEmpty ->
            let target =
                match event with
                | ClientEvent.Act(ClientAction.SubmitDraft(_, target, _, _, _, _)) -> target
                | _ -> next.selected

            feedback <-
                { feedback with
                    conditions =
                        feedback.conditions
                        |> Map.filter (fun owner condition ->
                            not (
                                (match owner with
                                 | FeedbackOwner.Message _ -> true
                                 | _ -> false)
                                && condition.target = Some target
                            )) }
        | _ -> ()

        match event with
        | ClientEvent.Received(Notification.Accepted(id, _, _, _)) ->
            before.pending.TryFind id
            |> Option.iter (fun pending ->
                let wasDraft =
                    before.conversations.TryFind pending.target
                    |> Option.exists (fun view -> view.session.IsNone)

                let hasSession =
                    next.conversations.TryFind pending.target
                    |> Option.exists (fun view -> view.session.IsSome)

                if wasDraft && hasSession then
                    feedback <- ClientFeedback.resolve (localOwner pending.target ClientOperation.Rename) feedback)
        | _ -> ()

        feedback <-
            { feedback with
                actionOwner =
                    if before.selected <> next.selected then
                        None
                    else
                        feedback.actionOwner }

        { next with
            feedback = ClientFeedback.select next.selected feedback }

    let rec private apply event state =
        let input =
            match event with
            | ClientEvent.Received(Notification.Workspace(id, _))
            | ClientEvent.Received(Notification.Settings(id, _))
            | ClientEvent.Received(Notification.Accepted(id, _, _, _))
            | ClientEvent.Received(Notification.History(id, _))
            | ClientEvent.Received(Notification.Sessions(id, _))
            | ClientEvent.Received(Notification.Capabilities(id, _))
            | ClientEvent.Received(Notification.Renamed(id, _)) ->
                match state.pending.TryFind id with
                | Some pending when pending.current ->
                    { state with
                        feedback = ClientFeedback.resolve (requestOwner pending) state.feedback }
                | _ -> state
            | ClientEvent.Act action ->
                match localAction action with
                | Some owner ->
                    { state with
                        feedback = ClientFeedback.resolve (localOwner state.selected owner) state.feedback }
                | None -> state
            | _ -> state

        let input =
            match event with
            | ClientEvent.Act ClientAction.BacktrackEscape
            | ClientEvent.Act ClientAction.RefreshLayout -> input
            | ClientEvent.Act _ ->
                { input with
                    interaction =
                        { input.interaction with
                            backtrackPrimed = false } }
            | _ -> input

        let (next: ClientSnapshot), effects = updateCore event input

        let next =
            if
                next.selected <> input.selected
                || next.workView <> input.workView
                || next.activePanel <> input.activePanel
            then
                { next with
                    pending =
                        next.pending
                        |> Map.map (fun _ pending ->
                            match pending.context with
                            | RequestContext.PrepareRewind _ -> { pending with current = false }
                            | _ -> pending) }
            else
                next

        reconcileFeedback event state next effects, effects

    and private updateCore event state =
        match event with
        | ClientEvent.Act action ->
            match action with
            | ClientAction.NewSession id ->
                let id, state =
                    if String.IsNullOrWhiteSpace id then
                        requestId state
                    else
                        id, state

                let next =
                    { state with
                        selected = id
                        pendingCopy = None
                        conversations = state.conversations.Add(id, draft state state.workdir)
                        workView = ClientWorkView.Conversation
                        activePanel = None
                        feedback = { state.feedback with transient = None } }

                apply (ClientEvent.Act(ClientAction.QueryConfiguration)) next
            | ClientAction.SelectSession id ->
                let key = keyFor id state

                let next =
                    if state.conversations.ContainsKey key then
                        state
                    else
                        let snapshot = state.sessions.TryFind id

                        let view =
                            { draft state (snapshot |> Option.map _.binding.workdir |> Option.defaultValue "") with
                                session = Some id }

                        { state with
                            conversations = state.conversations.Add(key, view) }

                let next =
                    { next with
                        selected = key
                        pendingCopy = None
                        workView = ClientWorkView.Conversation
                        activePanel = None
                        feedback = { next.feedback with transient = None } }

                let next, historyEffects = history key None None next

                if
                    next.sessions.TryFind id
                    |> Option.exists (fun snapshot ->
                        snapshot.state <> SessionRunState.Ended
                        && next.sessionInstance = Some snapshot.instance)
                then
                    next, historyEffects
                else
                    let loading, metadataEffects =
                        apply (ClientEvent.Act ClientAction.RefreshSelectedSessionMetadata) next

                    loading, historyEffects @ metadataEffects
            | ClientAction.RefreshSelectedSessionMetadata ->
                match (conversation state).session with
                | None -> state, []
                | Some session when
                    state.sessions.TryFind session
                    |> Option.exists (fun snapshot -> snapshot.state <> SessionRunState.Ended)
                    ->
                    state, []
                | Some _ when not state.connected ->
                    { state with
                        feedback =
                            localFeedback ClientOperation.SessionMetadata "Reconnect to load Session metadata." state },
                    []
                | Some _ when hasPendingMetadata (Some state.selected) state -> state, []
                | Some session -> requestSessionMetadata state.selected session state
            | ClientAction.RefreshGitBranch -> refreshGitBranch state
            | ClientAction.VisitSession(session, destination) ->
                let selected, firstEffects =
                    apply (ClientEvent.Act(ClientAction.SelectSession session)) state

                let arrived, nextEffects = apply (ClientEvent.Act destination) selected
                arrived, firstEffects @ nextEffects
            | ClientAction.OpenPanel name ->
                let data =
                    if name = PanelKind.Question then
                        selectedSession state
                        |> Option.bind _.question
                        |> Option.map ClientPanelData.Question
                    else
                        None

                let next =
                    match state.panel with
                    | Some panel when panel.name = name && panel.owner = state.selected ->
                        if name = PanelKind.Question then
                            ClientPanels.update state.activePanel.Value (fun panel -> { panel with data = data }) state
                        else
                            state
                    | _ -> ClientPanels.openPanel name data state

                let model = pageState next
                let panel = next.panel.Value

                let requested =
                    match name with
                    | PanelKind.Sessions -> Some(ClientAction.QuerySessions(sessionQuery model))
                    | PanelKind.Model
                    | PanelKind.Setup -> Some(ClientAction.QuerySettings(SettingsRequest.Get None))
                    | PanelKind.Files ->
                        if
                            panel.data
                            |> Option.exists (function
                                | ClientPanelData.Workspace(WorkspaceReply.Search _) -> true
                                | _ -> false)
                        then
                            Some(
                                workspace
                                    (WorkspaceAction.Search(
                                        panel.searchSource
                                        |> Option.map snd
                                        |> Option.defaultValue model.fileSearchDirectory,
                                        panel.searchSource |> Option.map fst |> Option.defaultValue model.fileSearch,
                                        WorkspaceSearchMode.Paths,
                                        None,
                                        50
                                    ))
                                    next
                            )
                        else
                            let root = if panel.tree.root = "" then "." else panel.tree.root

                            Some(workspace (WorkspaceAction.List(root, None, 128, false)) next)
                    | PanelKind.Changes -> Some(workspace (WorkspaceAction.GitStatus(".", None, 50)) next)
                    | PanelKind.Tools -> None
                    | _ -> None

                match requested with
                | Some action -> apply (ClientEvent.Act action) next
                | None when name = PanelKind.Rewind -> history next.selected None None next
                | None when name = PanelKind.Tools ->
                    apply (ClientEvent.Act(ClientAction.RefreshCapabilities("", None))) next
                | None -> next, []
            | ClientAction.OpenAttention ->
                let next =
                    if
                        state.panel
                        |> Option.exists (fun panel -> panel.name = PanelKind.Sessions && panel.view.attentionOnly)
                    then
                        state
                    else
                        let opened = ClientPanels.openFresh PanelKind.Sessions None state

                        ClientPanels.update
                            opened.activePanel.Value
                            (fun panel ->
                                { panel with
                                    view = { panel.view with attentionOnly = true } })
                            opened

                apply (ClientEvent.Act(ClientAction.OpenPanel PanelKind.Sessions)) next
            | ClientAction.OpenCall callId ->
                let model =
                    { panelModel state with
                        selectedCall = callId }

                let next =
                    { state with
                        panelModels = state.panelModels.Add(state.selected, model) }

                let opened, effects =
                    apply (ClientEvent.Act(ClientAction.OpenPanel PanelKind.Call)) next

                if
                    opened.calls.ContainsKey callId
                    || (conversation opened).toolDetails.ContainsKey callId
                then
                    opened, effects
                elif (conversation opened).session.IsSome then
                    let loading, emitted =
                        apply
                            (ClientEvent.Act(
                                queryHistory
                                    { ConversationQuery.empty with
                                        record = Some(RecordId.create callId) }
                                    opened
                            ))
                            opened

                    loading, effects @ emitted
                else
                    opened, effects
            | ClientAction.OpenEvidence record ->
                let next, _ = apply (ClientEvent.Act ClientAction.ShowConversation) state

                apply (ClientEvent.Act(ClientAction.LoadHistory(None, Some(HistoryTarget.recordOnly record)))) next
            | ClientAction.BacktrackEscape ->
                if not (canBacktrack state) || state.panel.IsSome then
                    { state with
                        interaction =
                            { state.interaction with
                                backtrackPrimed = false } },
                    []
                elif state.interaction.backtrackPrimed then
                    apply (ClientEvent.Act(ClientAction.OpenPanel PanelKind.Rewind)) state
                else
                    { state with
                        interaction =
                            { state.interaction with
                                backtrackPrimed = true } },
                    []
            | ClientAction.ForkConversation ->
                match (conversation state).session with
                | None -> apply (ClientEvent.Act(ClientAction.Notice "Send a message before creating a fork.")) state
                | Some session ->
                    match pendingFork session state with
                    | Some pending -> sendAs pending.target None pending.context pending.request state
                    | None ->
                        apply
                            (ClientEvent.Act(
                                control
                                    (fun _ ->
                                        ControlRequest.Fork(session, "fork-" + Guid.NewGuid().ToString("N"), None))
                                    state
                            ))
                            state
            | ClientAction.RewindPrompt input ->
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
            | ClientAction.BrowseInput direction ->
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
            | ClientAction.SetEditor(key, editor) ->
                let next = updateEditor key (fun _ -> editor) state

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
                        apply
                            (ClientEvent.Act ClientAction.ClosePanel)
                            { next with
                                interaction =
                                    { next.interaction with
                                        referenceOrigin = None } }
                    else
                        let query = editor.Text.Substring(start + 1, editor.Cursor - start - 1)
                        let model = panelModel next

                        if model.referenceQuery = query then
                            next, []
                        else
                            { next with
                                panelModels =
                                    next.panelModels.Add(
                                        target,
                                        TerminalPanelModel.setText PanelField.ReferenceQuery query model
                                    ) },
                            [ ClientEffect.DelayReferenceSearch(target, key, editor.Version, query) ]
                | _ -> next, []
            | ClientAction.SearchReferences target ->
                if target <> state.selected then
                    state, []
                else
                    let model = panelModel state

                    let queryText =
                        if state.panel |> Option.exists (fun panel -> panel.name = PanelKind.Reference) then
                            model.referenceQuery
                        else
                            (pageState state).path

                    let directory =
                        state.panel
                        |> Option.map _.tree.root
                        |> Option.filter ((<>) "")
                        |> Option.defaultValue "."

                    let next =
                        match state.activePanel with
                        | Some id ->
                            ClientPanels.update
                                id
                                (fun panel ->
                                    { panel with
                                        view =
                                            PanelViewState.update
                                                (PageAction.SetFileSearch(queryText, directory))
                                                panel.view })
                                state
                        | None -> state

                    apply
                        (ClientEvent.Act(
                            workspace
                                (WorkspaceAction.Search(directory, queryText, WorkspaceSearchMode.Paths, None, 50))
                                next
                        ))
                        next
            | ClientAction.SubmitComposer ->
                let view = conversation state
                let key = (EditorKey.composer state.selected view.shellMode)

                let editor =
                    state.interaction.editors.TryFind key
                    |> Option.defaultWith (fun () -> TextEditor())

                let text = editor.Text
                let dispatch action next = apply (ClientEvent.Act action) next

                if text.EndsWith('\\') then
                    updateEditor key (fun value -> value.DeleteBackward().Insert "\n") state, []
                elif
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
                        let next, effects = dispatch (ClientAction.RunShell(id, text)) next

                        if next.conversations[state.selected].shellRunning = Some id then
                            updateEditor key (fun value -> value.Replace "") next, effects
                        else
                            next, effects
                else
                    match ClientCommands.parse text with
                    | Some action ->
                        let action, next =
                            match action with
                            | ClientAction.NewSession _ ->
                                let id, next = requestId state
                                ClientAction.NewSession id, next
                            | _ -> action, state

                        let next, effects = dispatch action next

                        match action with
                        | ClientAction.RenameSession _ -> next, effects
                        | _ -> updateEditor key (fun value -> value.Replace "") next, effects
                    | None when text.StartsWith('/') ->
                        dispatch
                            (ClientAction.Notice "Unknown command. Edit the command or remove / to send a message.")
                            state
                    | None ->
                        let id, next = requestId state

                        dispatch
                            (ClientAction.SubmitDraft(id, state.selected, key, text, editor.Version, view.references))
                            next
            | ClientAction.RefreshLayout -> state, []
            | ClientAction.SetReader(key, reader) ->
                { state with
                    interaction =
                        { state.interaction with
                            readers = state.interaction.readers.Add(key, reader) } },
                []
            | ClientAction.SetCompletion(key, completion) ->
                { state with
                    interaction =
                        { state.interaction with
                            completions = state.interaction.completions.Add(key, completion) } },
                []
            | ClientAction.LoadPreferences result ->
                let interaction =
                    match result with
                    | Ok preferences ->
                        { state.interaction with
                            preferences = preferences
                            preferencesNotice = None }
                    | Error problem ->
                        { state.interaction with
                            preferencesNotice = Some problem }

                { state with interaction = interaction }, []
            | ClientAction.EditPreferences draft ->
                { state with
                    interaction =
                        { state.interaction with
                            preferencesDraft = draft } },
                []
            | ClientAction.SelectPreferenceAction action ->
                { state with
                    interaction =
                        { state.interaction with
                            preferenceAction = action } },
                []
            | ClientAction.ReadingRegionChanged region ->
                if region = FocusRegion.Reader || region = FocusRegion.Conversation then
                    { state with
                        interaction =
                            { state.interaction with
                                lastReadingRegion = state.interaction.lastReadingRegion.Add(state.selected, region) } },
                    []
                else
                    state, []
            | ClientAction.RevealSearchResult id ->
                let reader =
                    state.interaction.readers.TryFind(ReaderKey.Conversation state.selected)
                    |> Option.defaultWith (fun () -> TranscriptState())

                let returning =
                    state.activePanel
                    |> Option.map (fun panel -> state.selected, panel, reader.Bookmark(), (conversation state).expanded)

                let next =
                    { state with
                        interaction =
                            { state.interaction with
                                searchReturn = returning } }

                let next, effects = apply (ClientEvent.Act ClientAction.ClosePanel) next

                let next, loading =
                    apply (ClientEvent.Act(ClientAction.LoadHistory(None, Some id))) next

                next, effects @ loading
            | ClientAction.ReturnToSearch ->
                match state.interaction.searchReturn with
                | Some(target, panel, bookmark, _) when target = state.selected ->
                    let next, effects = apply (ClientEvent.Act(ClientAction.RestorePanel panel)) state

                    let reader =
                        next.interaction.readers.TryFind(ReaderKey.Conversation target)
                        |> Option.defaultWith (fun () -> TranscriptState())

                    { next with
                        interaction =
                            { next.interaction with
                                readers =
                                    next.interaction.readers.Add(
                                        ReaderKey.Conversation target,
                                        reader.RestoreBookmark bookmark
                                    )
                                searchReturn = None } },
                    effects
                | _ -> state, []
            | ClientAction.InsertComposerText part ->
                let view = conversation state
                let key = (EditorKey.composer state.selected view.shellMode)

                let editor =
                    state.interaction.editors.TryFind key
                    |> Option.defaultWith (fun () -> TextEditor())

                let position = editor.Cursor
                let before = editor.Text.Substring(0, position)

                let canComplete =
                    not editor.HasSelection
                    && not view.shellMode
                    && (position = 0 || Char.IsWhiteSpace before[before.Length - 1])
                    && before.Split("```").Length % 2 = 1
                    && before.Split('`').Length % 2 = 1

                if part = "!" && position = 0 && not view.shellMode then
                    apply (ClientEvent.Act(ClientAction.SetShellMode true)) state
                else
                    let next, effects =
                        apply (ClientEvent.Act(ClientAction.SetEditor(key, editor.Insert part))) state

                    if part = "@" && canComplete then
                        let model = panelModel next

                        let next =
                            { next with
                                interaction =
                                    { next.interaction with
                                        referenceOrigin = Some(next.selected, position) }
                                panelModels =
                                    next.panelModels.Add(
                                        next.selected,
                                        TerminalPanelModel.setText PanelField.ReferenceQuery "" model
                                    ) }

                        let next, opening =
                            apply (ClientEvent.Act(ClientAction.OpenPanel PanelKind.Reference)) next

                        next, effects @ opening
                    else
                        next, effects
            | ClientAction.UpdateDirectory(id, action) ->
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

                        { panel with tree = tree })
                    state,
                []
            | ClientAction.UpdatePage(id, action) ->
                if ClientPanels.isActive id state then
                    ClientPanels.update
                        id
                        (fun panel ->
                            { panel with
                                view = PanelViewState.update action panel.view })
                        state,
                    []
                else
                    state, []
            | ClientAction.UpdatePanel(target, action) ->
                let model =
                    state.panelModels.TryFind target |> Option.defaultValue TerminalPanelModel.empty

                { state with
                    panelModels = state.panelModels.Add(target, TerminalPanelModel.update action model) },
                []
            | ClientAction.FromPage _ -> invalidOp "ClientTransition must validate page actions before reduction."
            | ClientAction.ClosePanel ->
                let closed = { state with activePanel = None }

                let returnOwner =
                    state.interaction.panelReturn |> Option.map (fun (owner, _, _) -> owner)

                match returnOwner with
                | Some owner when owner <> state.selected ->
                    apply (ClientEvent.Act(ClientAction.SelectSession owner)) closed
                | _ -> closed, []
            | ClientAction.RestorePanel saved ->
                match state.panels.TryFind saved with
                | Some panel when panel.owner = state.selected ->
                    let state =
                        match state.interaction.searchReturn with
                        | Some(target, id, _, expanded) when target = state.selected && id = saved ->
                            change target (fun view -> { view with expanded = expanded }) state
                        | _ -> state

                    { state with activePanel = Some saved }, []
                | _ -> state, []
            | ClientAction.OpenWorkspace ->
                let next =
                    { state with
                        workView = ClientWorkView.Conversation
                        activePanel = None }

                if (conversation next).reader.IsSome then
                    change next.selected (fun view -> { view with readerVisible = true }) next, []
                else
                    apply (ClientEvent.Act(ClientAction.OpenPanel PanelKind.Files)) next
            | ClientAction.InspectReference token ->
                match
                    (conversation state).references
                    |> List.tryFind (fun reference -> reference.token = token)
                with
                | None ->
                    { state with
                        feedback = localFeedback ClientOperation.References "Reference is no longer available." state },
                    []
                | Some reference ->
                    let next =
                        { state with
                            workView = ClientWorkView.Conversation
                            activePanel = None }

                    change
                        next.selected
                        (fun view ->
                            { view with
                                readerVisible = true
                                reader =
                                    Some
                                        { kind = PanelKind.Reference
                                          path = reference.label
                                          request = None
                                          data = Some(ClientPanelData.Workspace(WorkspaceReply.Capture reference))
                                          notice = None } })
                        next,
                    []
            | ClientAction.CloseReader ->
                change state.selected (fun view -> { view with readerVisible = false }) state, []
            | ClientAction.ShowConversation ->
                let next =
                    { state with
                        workView = ClientWorkView.Conversation
                        activePanel = None }

                change next.selected (fun view -> { view with readerVisible = false }) next, []
            | ClientAction.CloseSettings ->
                { state with
                    workView = ClientWorkView.Conversation
                    activePanel = None },
                []
            | ClientAction.OpenSettings ->
                let next =
                    if
                        state.workView = ClientWorkView.Settings
                        && state.settings.owner = state.selected
                    then
                        state
                    else
                        let opened = ClientPanels.openPanel PanelKind.Settings None state

                        { opened with
                            settingsView = opened.activePanel.Value }

                let next =
                    { next with
                        workView = ClientWorkView.Settings
                        activePanel = None }

                apply (ClientEvent.Act(ClientAction.QuerySettings(SettingsRequest.Get None))) next
            | ClientAction.SendMessage(id, text) ->
                beginMessage state.selected (conversation state).references id text MessageOrigin.Composer None state
            | ClientAction.SubmitDraft(id, target, editorKey, text, editorVersion, references) ->
                let next, effects =
                    beginMessage target references id text MessageOrigin.Composer None state

                let accepted =
                    next.pending.ContainsKey id
                    || (next.queued.TryFind target
                        |> Option.exists (List.exists (fun queued -> queued.message.id = id)))

                if accepted then
                    let editor =
                        state.interaction.editors.TryFind editorKey
                        |> Option.defaultWith (fun () -> TextEditor())

                    let next, submittedEditor =
                        if editor.Version = editorVersion && editor.Text = text then
                            let cleared = updateEditor editorKey (fun current -> current.Replace "") next
                            cleared, (editor, cleared.interaction.editors[editorKey].Version)
                        else
                            next, (TextEditor(text), -1L)

                    { next with
                        submittedDrafts =
                            next.submittedDrafts
                            |> Map.change
                                id
                                (Option.map (fun draft ->
                                    { draft with
                                        editor = Some submittedEditor })) },
                    effects
                else
                    next, effects
            | ClientAction.RetryPending id ->
                match state.pending.TryFind id with
                | Some pending when state.connected ->
                    match pending.request with
                    | Request.Message _
                    | Request.Answer _ -> state, [ ClientEffect.Send pending.request ]
                    | _ -> state, []
                | _ ->
                    { state with
                        feedback =
                            if state.connected then
                                localFeedback
                                    ClientOperation.Retry
                                    "No unconfirmed request is available to retry."
                                    state
                            else
                                ClientFeedback.report
                                    FeedbackOwner.Connection
                                    (string (state.feedback.sequence + 1L))
                                    None
                                    "Reconnect before retrying admission. The request has not been resent."
                                    state.feedback },
                    []
            | ClientAction.RestoreRecovered id ->
                match state.recoveredDrafts.TryFind id with
                | None ->
                    { state with
                        feedback = localFeedback ClientOperation.Recovery "Recovered message is unavailable." state },
                    []
                | Some recovered when recovered.admission = AdmissionState.Accepted ->
                    { state with
                        feedback =
                            ClientFeedback.progress
                                ("Admission was confirmed. The message is already in the Session history.")
                                state.feedback },
                    []
                | Some recovered ->
                    let key = (EditorKey.composer recovered.target false)

                    match state.conversations.TryFind recovered.target with
                    | None ->
                        { state with
                            feedback =
                                localFeedback
                                    ClientOperation.Recovery
                                    "The originating conversation is unavailable."
                                    state },
                        []
                    | Some _ when
                        state.retainedNewerDrafts
                        |> Map.exists (fun _ retained -> retained.recovered.target = recovered.target)
                        ->
                        { state with
                            feedback =
                                localFeedback
                                    ClientOperation.Recovery
                                    ("Return the retained newer draft before restoring another message.")
                                    state },
                        []
                    | Some view ->
                        let newer =
                            { recovered = recovered
                              editor = state.interaction.editors.TryFind key |> Option.defaultValue (TextEditor())
                              references = view.references }

                        let state =
                            change
                                recovered.target
                                (fun view ->
                                    { view with
                                        references = recovered.references })
                                state

                        { state with
                            interaction =
                                { state.interaction with
                                    editors = state.interaction.editors.Add(key, recovered.editor) }
                            recoveredDrafts = state.recoveredDrafts.Remove id
                            retainedNewerDrafts = state.retainedNewerDrafts.Add(id, newer)
                            feedback =
                                ClientFeedback.progress
                                    ("Recovered message restored. The newer draft can be returned.")
                                    state.feedback },
                        []
            | ClientAction.ReturnNewerDraft id ->
                match state.retainedNewerDrafts.TryFind id with
                | None ->
                    { state with
                        feedback = localFeedback ClientOperation.Recovery "The newer draft is unavailable." state },
                    []
                | Some retained ->
                    let key = (EditorKey.composer retained.recovered.target false)

                    match state.conversations.TryFind retained.recovered.target with
                    | None ->
                        { state with
                            feedback =
                                localFeedback
                                    ClientOperation.Recovery
                                    "The originating conversation is unavailable."
                                    state },
                        []
                    | Some view ->
                        let current =
                            state.interaction.editors.TryFind key |> Option.defaultValue (TextEditor())

                        let recovered =
                            { retained.recovered with
                                text = current.Text
                                editor = current
                                references = view.references }

                        let next =
                            change
                                retained.recovered.target
                                (fun value ->
                                    { value with
                                        references = retained.references })
                                state

                        { next with
                            interaction =
                                { next.interaction with
                                    editors = next.interaction.editors.Add(key, retained.editor) }
                            recoveredDrafts = next.recoveredDrafts.Add(id, recovered)
                            retainedNewerDrafts = next.retainedNewerDrafts.Remove id
                            feedback =
                                ClientFeedback.progress
                                    ("Newer draft returned. The recovered message remains available.")
                                    next.feedback },
                        []
            | ClientAction.CopyRecovered id ->
                match state.recoveredDrafts.TryFind id with
                | Some recovered -> state, [ ClientEffect.Copy recovered.text ]
                | None ->
                    { state with
                        feedback = localFeedback ClientOperation.Recovery "Recovered message is unavailable." state },
                    []
            | ClientAction.RefreshCapabilities(queryText, cursor) ->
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

                        apply
                            (ClientEvent.Act(
                                ClientAction.QuerySettings(
                                    SettingsRequest.Capabilities
                                        { session_id = session
                                          query = queryText
                                          page_size = 30
                                          cursor = cursor }
                                )
                            ))
                            next
            | ClientAction.BeginGoalEdit ->
                match selectedSession state with
                | None ->
                    { state with
                        feedback = localFeedback ClientOperation.Goal "Send a message before setting a goal." state },
                    []
                | Some session when session.parent.IsSome ->
                    { state with
                        feedback =
                            localFeedback
                                ClientOperation.Goal
                                "Child assignments are changed from their parent Session."
                                state },
                    []
                | Some session ->
                    let model = panelModel state
                    let goal = session.goal

                    let model =
                        { TerminalPanelModel.setText
                              (PanelField.GoalObjective)
                              (goal |> Option.map _.objective |> Option.defaultValue "")
                              model with
                            goalEdit = GoalEdit.Editing(goal |> Option.map _.revision) }

                    { state with
                        panelModels = state.panelModels.Add(state.selected, model) },
                    []
            | ClientAction.ReviewGoalEdit ->
                match selectedSession state with
                | Some session ->
                    let model = panelModel state
                    let revision = session.goal |> Option.map _.revision

                    if model.goalEdit.isEditing && model.goalEdit.baseRevision <> revision then
                        let model =
                            { model with
                                goalEdit = GoalEdit.Editing revision }

                        { state with
                            panelModels = state.panelModels.Add(state.selected, model)
                            feedback =
                                ClientFeedback.progress
                                    ("Current goal reviewed. Apply will send your complete draft.")
                                    state.feedback },
                        []
                    else
                        state, []
                | None -> state, []
            | ClientAction.ApplyGoalEdit ->
                match selectedSession state with
                | None ->
                    { state with
                        feedback = localFeedback ClientOperation.Goal "This Session is unavailable." state },
                    []
                | Some session when session.parent.IsSome ->
                    { state with
                        feedback =
                            localFeedback
                                ClientOperation.Goal
                                "Child assignments are changed from their parent Session."
                                state },
                    []
                | Some session ->
                    let model = panelModel state
                    let currentRevision = session.goal |> Option.map _.revision

                    if not model.goalEdit.isEditing then
                        { state with
                            feedback =
                                localFeedback ClientOperation.Goal "Open Edit goal before applying changes." state },
                        []
                    elif currentRevision <> model.goalEdit.baseRevision then
                        { state with
                            feedback =
                                localFeedback
                                    ClientOperation.Goal
                                    ("Goal changed in another client. Review the current definition before applying this draft.")
                                    state },
                        []
                    else
                        let objective = (model.text PanelField.GoalObjective "").Trim()


                        if objective = "" then
                            { state with
                                feedback = localFeedback ClientOperation.Goal "Enter a goal objective." state },
                            []
                        else
                            let id, next = requestId state

                            let request =
                                { session = session.session
                                  expected_revision = model.goalEdit.baseRevision |> Option.defaultValue 0L
                                  definition = Some { objective = objective } }

                            sendAs
                                state.selected
                                None
                                RequestContext.Default
                                (Request.Control(id, ControlRequest.Goal request))
                                next
            | ClientAction.QuerySessions query ->
                let id, next = requestId state
                sendRequest RequestContext.Default (Request.Sessions(id, query)) next
            | ClientAction.ApplyDefaults ->
                let request =
                    (panelModel state).defaultsDraft
                    |> Option.map (ConfigurationDraft.request (panelModel state).defaultValues)
                    |> Option.defaultValue (Error "No settings were supplied.")

                match request with
                | Ok request -> apply (ClientEvent.Act(ClientAction.QuerySettings request)) state
                | Error reason ->
                    apply
                        (ClientEvent.Act(
                            ClientAction.ValidationFailed(
                                (ClientOperation.Settings SettingsOperation.SetDefaults),
                                reason
                            )
                        ))
                        state
            | ClientAction.QueryWorkspace request ->
                let operation = ClientOperation.Workspace(WorkspaceAction.operation request.action)

                let validation =
                    match request.action with
                    | WorkspaceAction.CaptureText(_, source) -> CaptureSource.validate source
                    | _ -> Ok()

                match validation with
                | Error reason -> apply (ClientEvent.Act(ClientAction.ValidationFailed(operation, reason))) state
                | Ok() ->
                    let id, next = requestId state
                    let request = Request.Workspace(id, request)
                    sendRequest (requestContext request next) request next
            | ClientAction.QuerySettings request ->
                let id, next = requestId state

                let request = Request.Settings(id, request)
                sendRequest (requestContext request next) request next
            | ClientAction.QueryHistory request ->
                let operation = ClientOperation.ofHistory request

                if String.IsNullOrWhiteSpace request.session then
                    apply
                        (ClientEvent.Act(ClientAction.ValidationFailed(operation, "History reads require a Session.")))
                        state
                else
                    let id, next = requestId state
                    sendRequest RequestContext.Default (Request.ReadHistory(id, request)) next
            | ClientAction.QueryConfiguration ->
                let view = conversation state
                let directory = if view.session.IsNone then Some view.workdir else None

                let id, next = requestId state
                sendRequest RequestContext.Configuration (Request.Settings(id, SettingsRequest.Get directory)) next

            | ClientAction.AnswerQuestion(session, question, text) ->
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
                            localFeedback
                                ClientOperation.Answer
                                "Enter a nonempty answer within the message size limit."
                                state },
                    []
                elif pendingAnswers state |> List.exists (fun (_, id, _) -> id = question) then
                    state, []
                else
                    let state =
                        { state with
                            panelModels =
                                state.panelModels.Add(
                                    state.selected,
                                    TerminalPanelModel.setText
                                        (PanelField.QuestionAnswer question)
                                        text
                                        (panelModel state)
                                ) }

                    let id, next = requestId state
                    sendRequest RequestContext.Default (Request.Answer(id, session, question, text)) next
            | ClientAction.SendRequest request -> sendRequest (requestContext request state) request state
            | ClientAction.SendControl control ->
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
                        sendAs pending.target state.activePanel pending.context pending.request state
                    | _ ->
                        { state with
                            feedback =
                                localFeedback
                                    ClientOperation.Control
                                    "A fork is awaiting confirmation. Use /fork before choosing another turn."
                                    state },
                        []
                | None ->
                    let id, next = requestId state
                    sendRequest RequestContext.Default (Request.Control(id, control)) next
            | ClientAction.RenameSession title -> rename title state
            | ClientAction.LoadHistory(cursor, around) ->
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
                | _ -> history state.selected cursor around state
            | ClientAction.LoadRecordText(displayId, field) -> ClientReads.loadText displayId field state
            | ClientAction.LoadContentPart(displayId, index) -> ClientReads.loadPart displayId index state
            | ClientAction.ClearReveal id ->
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
            | ClientAction.ToggleDetails id ->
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
                | Some value when view.expanded.Contains id && value.kind = ItemKind.Tool && value.call.IsSome ->
                    apply
                        (ClientEvent.Act(
                            queryHistory
                                { ConversationQuery.empty with
                                    record = Some(RecordId.create value.call.Value) }
                                next
                        ))
                        next
                | Some value when
                    view.expanded.Contains id
                    && value.availability = Some ContentAvailability.Chunked
                    ->
                    apply (ClientEvent.Act(ClientAction.LoadRecordText(id, RecordField.Text))) next
                | _ -> next, []
            | ClientAction.SetBinding(workdir, model, effort) ->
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

                    let next =
                        change
                            state.selected
                            (fun v ->
                                { v with
                                    workdir = defaultArg workdir v.workdir
                                    modelChoice = choose v.modelChoice model
                                    effortChoice = choose v.effortChoice effort })
                            state

                    if directoryChanged then
                        apply (ClientEvent.Act(ClientAction.QueryConfiguration)) next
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

                    apply (ClientEvent.Act(control (fun session -> ControlRequest.Bind(session, change)) state)) state
            | ClientAction.ClearEffort ->
                if (conversation state).session.IsNone then
                    let next =
                        change
                            state.selected
                            (fun v ->
                                { v with
                                    effortChoice = BindingChoice.Inherited((draft state v.workdir).effort) })
                            state

                    apply (ClientEvent.Act(ClientAction.QueryConfiguration)) next
                else
                    apply
                        (ClientEvent.Act(
                            control
                                (fun session ->
                                    ControlRequest.Bind(
                                        session,
                                        { BindingRequest.empty with
                                            reasoning_effort = Some None }
                                    ))
                                state
                        ))
                        state
            | ClientAction.SetShellMode enabled ->
                change state.selected (fun v -> { v with shellMode = enabled }) state, []
            | ClientAction.SetShellSharing enabled ->
                change state.selected (fun v -> { v with shareShell = enabled }) state, []
            | ClientAction.RunShell(id, command) ->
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
                            localFeedback
                                ClientOperation.Shell
                                "A user command is already running in this conversation."
                                state },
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
                            { item
                                  ("shell:" + id)
                                  ItemKind.Shell
                                  "User shell"
                                  ""
                                  ClientItemSource.Local
                                  ItemState.Running with
                                metadata =
                                    Some(
                                        JsonSerializer.SerializeToElement
                                            {| command = command
                                               directory = view.workdir
                                               host = state.machineName
                                               share = view.shareShell |}
                                    ) }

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
            | ClientAction.Interrupt ->
                let view = conversation state

                if view.shellMode then
                    match view.shellRunning with
                    | Some id when not view.shellPending ->
                        change state.selected (fun v -> { v with shellPending = true }) state,
                        [ ClientEffect.InterruptShell id ]
                    | _ -> state, []
                else
                    apply (ClientEvent.Act ClientAction.StopAgent) state
            | ClientAction.PauseAgent
            | ClientAction.ResumeAgent
            | ClientAction.StopAgent
            | ClientAction.CompactContext when (conversation state).session.IsNone ->
                { state with
                    feedback =
                        localFeedback ClientOperation.Control "Send the first message to create this Session." state },
                []
            | ClientAction.PauseAgent -> apply (ClientEvent.Act(control ControlRequest.Pause state)) state
            | ClientAction.ResumeAgent -> apply (ClientEvent.Act(control ControlRequest.Resume state)) state
            | ClientAction.CompactContext -> apply (ClientEvent.Act(control ControlRequest.Compact state)) state
            | ClientAction.StopAgent ->
                if hasPendingCancel state.selected state then
                    state, []
                else
                    apply (ClientEvent.Act(control ControlRequest.Cancel state)) state
            | ClientAction.RemoveReference token ->
                change
                    state.selected
                    (fun v ->
                        { v with
                            references = v.references |> List.filter (fun r -> r.token <> token) })
                    state,
                []
            | ClientAction.CopySelection key ->
                match state.interaction.readers.TryFind key with
                | Some reader when reader.SelectedText <> "" ->
                    { state with pendingCopy = None }, [ ClientEffect.CopySelection(key, reader) ]
                | _ -> state, []
            | ClientAction.CopyLatest ->
                let latest =
                    ConversationItems.ordered (conversation state)
                    |> List.tryFindBack (fun i -> i.kind = ItemKind.Assistant && i.state = ItemState.Complete)

                match latest with
                | Some reply ->
                    apply (ClientEvent.Act(ClientAction.CopyItem(reply.id, CopyContent.Record RecordField.Text))) state
                | None ->
                    { state with
                        pendingCopy = None
                        feedback = localFeedback ClientOperation.Copy "No completed reply is available to copy." state },
                    []
            | ClientAction.CopyItem(displayId, field) -> ClientReads.copyItem displayId field state
            | ClientAction.Copy text -> { state with pendingCopy = None }, [ ClientEffect.Copy text ]
            | ClientAction.ValidationFailed(action, text) ->
                { state with
                    feedback = localFeedback action text state },
                []
            | ClientAction.Notice text ->
                { state with
                    feedback = localFeedback ClientOperation.Notice text state },
                []
            | ClientAction.Progress text ->
                { state with
                    feedback = ClientFeedback.progress text state.feedback },
                []
            | ClientAction.DismissNotice ->
                { state with
                    feedback = ClientFeedback.dismiss state.feedback },
                []
            | ClientAction.ChangePreferences(value, persist) ->
                match ClientPreferences.validate value with
                | Error problem ->
                    { state with
                        interaction =
                            { state.interaction with
                                preferencesNotice = Some problem } },
                    []
                | Ok value ->
                    let operation, next = requestId state

                    { next with
                        interaction =
                            { next.interaction with
                                preferences = value
                                preferencesDraft = None
                                preferencesPending = if persist then Some operation else None
                                preferencesNotice =
                                    Some(
                                        if persist then
                                            "Saving interface preferences…"
                                        else
                                            "Applied for this client."
                                    ) } },
                    (if persist then
                         [ ClientEffect.SavePreferences(operation, value) ]
                     else
                         [])
            | ClientAction.Quit -> state, [ ClientEffect.Quit ]
            | ClientAction.QuitAgent -> state, [ ClientEffect.QuitAgent ]
        | ClientEvent.ReferenceSearchDue(target, key, version, queryText) ->
            let model = panelModel state

            if
                target = state.selected
                && state.panel |> Option.exists (fun panel -> panel.name = PanelKind.Reference)
                && state.interaction.referenceOrigin
                   |> Option.exists (fun (owner, _) -> owner = target)
                && state.interaction.editors.TryFind key
                   |> Option.exists (fun editor -> editor.Version = version)
                && model.referenceQuery = queryText
                && not (
                    (pageState state).fileSearch = queryText
                    && (state.panel |> Option.exists (fun panel -> panel.request.IsSome)
                        || state.panel
                           |> Option.bind _.searchSource
                           |> Option.exists (fun (query, _) -> query = queryText))
                )
            then
                apply (ClientEvent.Act(ClientAction.SearchReferences target)) state
            else
                state, []
        | ClientEvent.ClipboardStarted(operation, target, selection) ->
            let feedback =
                ClientFeedback.resolve (localOwner target ClientOperation.Copy) state.feedback

            { state with
                interaction =
                    { state.interaction with
                        clipboardPending = Some(operation, target, selection) }
                feedback =
                    if target = state.selected then
                        ClientFeedback.progress "Copying..." feedback
                    else
                        feedback },
            []
        | ClientEvent.ClipboardFinished(operation, target, result) ->
            match state.interaction.clipboardPending with
            | Some(current, owner, selection) when current = operation && owner = target ->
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

                match result, selection with
                | Ok(), Some(key, snapshot) -> updateCore (ClientEvent.SelectionCopied(key, snapshot)) next
                | _ -> next, []
            | _ -> state, []
        | ClientEvent.SelectionCopied(key, snapshot) ->
            { state with
                interaction =
                    { state.interaction with
                        readers =
                            state.interaction.readers
                            |> Map.change key (Option.map (fun reader -> reader.ClearCopiedSelection snapshot)) } },
            []
        | ClientEvent.PreferencesSaved(operation, result) ->
            if state.interaction.preferencesPending <> Some operation then
                state, []
            else
                { state with
                    interaction =
                        { state.interaction with
                            preferencesPending = None
                            preferencesNotice =
                                Some(
                                    match result with
                                    | Ok() -> "Saved interface preferences."
                                    | Error text -> "Applied for this client; save failed: " + text
                                ) } },
                []
        | ClientEvent.GitBranchRead(target, id, directory, branch) ->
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
        | ClientEvent.Disconnected reason ->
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
                    |> List.collect (fun (target, messages) ->
                        messages |> List.map (fun queued -> target, queued.origin))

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
                                (string (state.feedback.sequence + 1L))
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
                            reader =
                                view.reader
                                |> Option.map (fun reader ->
                                    if reader.request |> Option.exists (fun id -> not (retained.ContainsKey id)) then
                                        { reader with
                                            request = None
                                            notice = Some "Read interrupted by disconnection. Refresh to retry." }
                                    else
                                        reader)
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

                let next = { next with conversations = views }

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
                    ||> List.fold (fun current (target, origin) ->
                        shellDelivery target origin ItemState.NotShared current)

                { next with
                    submittedDrafts = next.submittedDrafts |> Map.filter (fun id _ -> not (queuedIds.Contains id)) },
                []
        | ClientEvent.Reconnected ->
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
        | ClientEvent.ShellOutput(target, id, text) ->
            match state.conversations[target].items.TryFind("shell:" + id) with
            | Some previous -> add target (ClientShell.append text previous) state, []
            | None -> state, []
        | ClientEvent.ShellFinished(target, id, share, result) ->
            let entry, message = ClientShell.capture state.machineName id share result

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
                    beginMessage target [] ("shell-" + id) message origin entry.metadata next

                let accepted =
                    sent.pending.ContainsKey("shell-" + id)
                    || (sent.queued.TryFind target
                        |> Option.exists (List.exists (fun queued -> queued.message.id = "shell-" + id)))

                (if accepted then
                     sent
                 else
                     shellDelivery target origin ItemState.NotShared sent),
                effects
        | ClientEvent.Received notification ->
            match notification with
            | Notification.Diagnostics _ -> state, []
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
            | Notification.Session snapshot when
                state.sessionInstance |> Option.exists ((<>) snapshot.instance)
                || (state.sessions.TryFind snapshot.session
                    |> Option.exists (fun previous ->
                        previous.instance = snapshot.instance && previous.revision > snapshot.revision))
                ->
                state, []
            | Notification.Session snapshot ->
                let pathChanged =
                    state.sessions.TryFind snapshot.session
                    |> Option.exists (fun previous -> previous.path_position <> snapshot.path_position)

                let bindingChanged =
                    state.sessions.TryFind snapshot.session
                    |> Option.exists (fun previous -> previous.binding <> snapshot.binding)

                let key =
                    state.conversations
                    |> Map.tryFindKey (fun _ view -> view.session = Some snapshot.session)
                    |> Option.defaultWith (fun () ->
                        if state.conversations.ContainsKey snapshot.selector then
                            snapshot.selector
                        else
                            snapshot.session)

                let next =
                    { state with
                        sessionInstance = Some snapshot.instance
                        sessions = state.sessions.Add(snapshot.session, snapshot)
                        metadataRefresh = state.metadataRefresh |> List.filter ((<>) key)
                        feedback =
                            ClientFeedback.resolve (operationOwner key ClientOperation.SessionMetadata) state.feedback }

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
                                        |> Option.filter (fun position -> position <= snapshot.history_position)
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

                let next =
                    if pathChanged then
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
                                next

                        let pending =
                            next.pending
                            |> Map.map (fun _ pending ->
                                match pending.request with
                                | Request.ReadHistory _ when pending.target = key -> { pending with current = false }
                                | _ -> pending)

                        { next with pending = pending }
                    else
                        next

                let attention =
                    let waitingGoal =
                        snapshot.goal |> Option.exists (fun goal -> goal.state = GoalRunState.Waiting)

                    let ended =
                        List.contains
                            snapshot.state
                            [ SessionRunState.Completed
                              SessionRunState.Failed
                              SessionRunState.Closed
                              SessionRunState.Ended ]

                    if
                        snapshot.question.IsNone
                        && snapshot.blocked_calls.IsEmpty
                        && (ended
                            || (snapshot.state <> SessionRunState.Paused
                                && snapshot.state <> SessionRunState.Stopped
                                && not waitingGoal))
                    then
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

                let next =
                    { next with
                        calls =
                            next.calls
                            |> Map.filter (fun _ call ->
                                call.session <> snapshot.session || call.state = CallRunState.Settled) }

                let next, callEffects =
                    ((next, []), snapshot.active_calls)
                    ||> List.fold (fun (current, effects) call ->
                        let updated, more =
                            updateCore (ClientEvent.Received(Notification.Call call)) current

                        updated, effects @ more)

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
                    |> synchronizeHistory key

                let previousQuestion =
                    state.sessions.TryFind snapshot.session
                    |> Option.bind _.question
                    |> Option.map _.id

                let question = snapshot.question

                let editor =
                    next.interaction.editors.TryFind(EditorKey.composer next.selected false)

                let view = conversation next

                let next =
                    if
                        key = next.selected
                        && question.IsSome
                        && previousQuestion <> (question |> Option.map _.id)
                        && next.panel.IsNone
                        && next.workView = ClientWorkView.Conversation
                        && not view.shellMode
                        && view.references.IsEmpty
                        && (editor |> Option.forall (fun value -> value.Length = 0))
                    then
                        ClientPanels.openPanel PanelKind.Question (question |> Option.map ClientPanelData.Question) next
                    else
                        next

                next, callEffects @ effects
            | Notification.Accepted(id, session, input, sequence) ->
                match state.pending.TryFind id with
                | None -> state, []
                | Some pending ->
                    let wasRestored = isRestored id state

                    let state =
                        ClientPanels.reply pending id (fun panel -> { panel with request = None }) state

                    let next =
                        { state with
                            pending = state.pending.Remove id
                            messageOrder = state.messageOrder |> List.filter ((<>) id)
                            submittedDrafts = state.submittedDrafts.Remove id
                            recoveredDrafts =
                                state.recoveredDrafts
                                |> Map.change
                                    id
                                    (Option.map (fun draft ->
                                        { draft with
                                            admission = AdmissionState.Accepted }))
                            retainedNewerDrafts =
                                markRetainedAdmission id AdmissionState.Accepted state.retainedNewerDrafts
                            feedback =
                                if wasRestored then
                                    ClientFeedback.progress
                                        "Admission confirmed. The restored draft remains in the composer; review it before sending again."
                                        state.feedback
                                else
                                    state.feedback }

                    match pending.request with
                    | Request.Message message ->
                        let inputId = "input:" + input

                        let confirmedId =
                            pending.messageOrigin.shellDisplayId |> Option.defaultValue inputId

                        let next =
                            match pending.messageOrigin.shellDisplayId with
                            | Some displayId ->
                                { next with
                                    shellInputs = next.shellInputs.Add("input:" + input, displayId) }
                            | None -> next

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
                                    { item
                                          inputId
                                          kind
                                          label
                                          message.text
                                          (ClientItemSource.Record sequence)
                                          ItemState.Complete with
                                        record = Some(RecordId.create input) }
                                    next

                        let waiting = next.queued.TryFind pending.target |> Option.defaultValue []

                        let next =
                            { next with
                                queued = next.queued.Remove pending.target }

                        let next, historyEffects = history pending.target None None next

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
                                        sendAs
                                            pending.target
                                            None
                                            (RequestContext.Message queued.origin)
                                            (Request.Message request)
                                            current

                                    updated, effects @ emitted)
                                (next, historyEffects)
                    | Request.Control(_, ControlRequest.Fork _) when next.selected = pending.target && pending.current ->
                        apply (ClientEvent.Act(ClientAction.SelectSession session)) next
                    | Request.Control(_, ControlRequest.Rewind _) ->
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

                                let next =
                                    change
                                        pending.target
                                        (fun view ->
                                            { view with
                                                references = draft.references @ view.references })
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

                        let next, effects = requestSessionMetadata pending.target session next

                        { next with
                            feedback =
                                ClientFeedback.progress
                                    "Conversation rewound. Files and external resources were not reverted."
                                    next.feedback },
                        effects
                    | Request.Answer(_, _, question, _) ->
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

                        let next, metadataEffects = requestSessionMetadata pending.target session next
                        let next, historyEffects = history pending.target None None next
                        next, metadataEffects @ historyEffects
                    | _ ->
                        { next with
                            feedback =
                                ClientFeedback.progress "Accepted; waiting for the resulting state." next.feedback },
                        []
            | Notification.HistoryLimit _ -> state, []
            | Notification.Problem problem ->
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

                match pending with
                | Some request ->
                    let next =
                        change
                            request.target
                            (fun v ->
                                let failedDefaults =
                                    request.context = RequestContext.Configuration && currentDefaults request state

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
                                            v.effortChoice
                                    reader =
                                        v.reader
                                        |> Option.map (fun reader ->
                                            if reader.request = problem.id then
                                                { reader with
                                                    request = None
                                                    notice = Some problem.text }
                                            else
                                                reader) })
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
                                (ConversationItems.remove (
                                    affectedIds |> List.map (fun id -> "pending:" + id) |> Set.ofList
                                ))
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
                            submittedDrafts =
                                affectedIds
                                |> List.fold (fun drafts id -> drafts.Remove id) next.submittedDrafts
                            retainedNewerDrafts =
                                markRetainedAdmission message.id AdmissionState.Refused next.retainedNewerDrafts },
                        []
                    | Request.Control(_, ControlRequest.Goal _) ->
                        { next with
                            metadataRefresh = (next.metadataRefresh @ [ request.target ]) |> List.distinct },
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
                        let id = problem.id.Value

                        let next =
                            change
                                request.target
                                (fun view ->
                                    match view.historyRequest with
                                    | Some(current, around) when current = id && view.reveal = around ->
                                        { view with reveal = None }
                                    | _ -> view)
                                next

                        finishHistory request.target id next
                    | _ -> next, []
                | None -> next, []
            | Notification.Settings(id, settings) ->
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
                                        (settings.effective.kind = ProviderKind.Stub) && pending.target = next.selected
                                    then
                                        ClientFeedback.progress "Demo echo · /settings for a real model." next.feedback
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
                                    { panel with
                                        request =
                                            panel.request |> Option.filter (fun id -> not (retired.ContainsKey id))
                                        data = Some(ClientPanelData.Settings settings)
                                        notice = Some "Defaults saved. Restart the backend to apply them." })
                                next

                        { next with
                            pending = remaining
                            feedback = feedback
                            panelModels =
                                next.panelModels
                                |> Map.map (fun _ model -> TerminalPanelModel.refreshDefaults settings model)
                                |> Map.change pending.target (fun model ->
                                    model
                                    |> Option.map (fun model ->
                                        match pending.request, model.defaultsDraft with
                                        | Request.Settings(_, (SettingsRequest.SetDefaults _ as submitted)),
                                          Some draft when
                                            ConfigurationDraft.request model.defaultValues draft = Ok submitted
                                            ->
                                            TerminalPanelModel.refreshDefaults
                                                settings
                                                { model with defaultsDraft = None }
                                        | _ -> model)) },
                        []
                    elif ClientPanels.pending pending.target id state |> Option.isNone then
                        next, []
                    else
                        let next =
                            { next with
                                panelModels =
                                    next.panelModels
                                    |> Map.change
                                        pending.target
                                        (Option.map (TerminalPanelModel.refreshDefaults settings)) }

                        ClientPanels.reply
                            pending
                            id
                            (fun panel ->
                                { panel with
                                    request = None
                                    data = Some(ClientPanelData.Settings settings)
                                    notice = None })
                            next,
                        []
            | Notification.Workspace(id, reply) ->
                match state.pending.TryFind id with
                | None -> state, []
                | Some pending ->
                    let next =
                        { state with
                            pending = state.pending.Remove id }

                    let panelData = ClientPanelData.Workspace reply

                    match reply with
                    | WorkspaceReply.Capture captured ->
                        let next =
                            ClientPanels.reply pending id (fun panel -> { panel with request = None }) next


                        let matchingDraft =
                            pending.referenceDraft
                            |> Option.forall (fun (key, version, _, _) ->
                                state.interaction.editors.TryFind key
                                |> Option.exists (fun editor -> editor.Version = version))

                        if not matchingDraft then
                            { next with
                                feedback =
                                    requestFeedback
                                        pending
                                        id
                                        ("Reference selection changed; the newer draft was kept.")
                                        next },
                            []
                        else
                            let closeReferencePanel =
                                (state.interaction.referenceOrigin
                                 |> Option.exists (fun (target, _) -> target = pending.target))
                                && (state.panel
                                    |> Option.exists (fun panel ->
                                        panel.name = PanelKind.Reference && panel.request = Some id))

                            let next =
                                change
                                    pending.target
                                    (fun v ->
                                        { v with
                                            references = v.references @ [ captured ] })
                                    { next with
                                        feedback =
                                            if pending.target = next.selected then
                                                ClientFeedback.progress
                                                    ("Added " + captured.label + " to message.")
                                                    next.feedback
                                            else
                                                next.feedback }

                            let next =
                                match pending.referenceDraft with
                                | Some(key, _, start, length) ->
                                    updateEditor
                                        key
                                        (fun editor ->
                                            ((editor.SetCursor start).SetCursor(start + length, true)).Insert "")
                                        next
                                | None -> next

                            (if closeReferencePanel then
                                 { next with
                                     activePanel = None
                                     interaction =
                                         { next.interaction with
                                             referenceOrigin = None } }
                             else
                                 next),
                            []
                    | WorkspaceReply.Preview _
                    | WorkspaceReply.GitDiff _ ->
                        match pending.view with
                        | Some _ ->
                            ClientPanels.reply
                                pending
                                id
                                (fun panel ->
                                    { panel with
                                        request = None
                                        data = Some panelData
                                        notice = None })
                                next,
                            []
                        | _ ->
                            change
                                pending.target
                                (fun view ->
                                    { view with
                                        reader =
                                            view.reader
                                            |> Option.map (fun reader ->
                                                if reader.request = Some id then
                                                    { reader with
                                                        request = None
                                                        data = Some panelData
                                                        notice = None }
                                                else
                                                    reader) })
                                next,
                            []
                    | _ -> browserReply pending id panelData state next, []
            | Notification.History(id, reply) ->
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

                            sendAs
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
                    | HistoryReply.Conversation data ->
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
                                    match entry.metadata with
                                    | Some metadata when metadata.ValueKind = JsonValueKind.Object ->
                                        match metadata.TryGetProperty "included_inputs" with
                                        | true, values when values.ValueKind = JsonValueKind.Array ->
                                            values.EnumerateArray()
                                            |> Seq.choose (fun value ->
                                                if value.ValueKind = JsonValueKind.String then
                                                    Some("input:" + value.GetString())
                                                else
                                                    None)
                                            |> Seq.toList
                                        | _ -> []
                                    | _ -> [])
                                |> Set.ofList

                            let next =
                                change
                                    pending.target
                                    (fun view ->
                                        { view with
                                            includedInputs = Set.union view.includedInputs included })
                                    next

                            let entries =
                                data.entries
                                |> List.filter (fun entry ->
                                    let kind = entry.kind

                                    (kind = ItemKind.Control
                                     && (entry.source = Some "runtime:context"
                                         || ((match entry.metadata with
                                              | Some metadata when metadata.ValueKind = JsonValueKind.Object ->
                                                  ClientJson.text "withdrawn_input" metadata <> ""
                                              | _ -> false))))
                                    || not (
                                        List.contains
                                            kind
                                            [ ItemKind.Model
                                              ItemKind.Reply
                                              ItemKind.Observation
                                              ItemKind.Control
                                              ItemKind.ToolResult
                                              ItemKind.Input ]
                                    ))
                                |> List.map ofHistoryItem

                            let next =
                                change
                                    pending.target
                                    (fun view ->
                                        let items =
                                            entries
                                            |> List.fold
                                                (fun items entry ->
                                                    let entry = sharedShell next view entry
                                                    let merged = mergeItem (Map.tryFind entry.id items) entry
                                                    Map.add entry.id merged items)
                                                view.items

                                        ConversationItems.mergeHistory items view)
                                    next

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
                                    pending.target
                                    next.conversations[pending.target].reveal
                                    { query with cursor = freshCursor }
                                    next
                            elif snapshot.IsSome then
                                synchronizeHistory pending.target next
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
                                    { panel with
                                        request = None
                                        data = Some(ClientPanelData.History data)
                                        notice = None })
                                next,
                            []
            | Notification.Sessions(id, data) ->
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
                                | Some snapshot -> updateCore (ClientEvent.Received(Notification.Session snapshot)) next
                    else
                        browserReply pending id (ClientPanelData.Sessions data) state next, []
            | Notification.Capabilities(id, data) ->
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
                                { view with
                                    entries = (view.entries @ page.entries) |> List.distinctBy _.id
                                    cursor = page.cursor
                                    version = page.version
                                    status = CapabilityStatus.Ready
                                    notice = None },
                                next.feedback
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
            | Notification.Renamed(id, _) ->
                match state.pending.TryFind id with
                | None -> state, []
                | Some pending ->
                    let next =
                        { state with
                            pending = state.pending.Remove id }

                    let title =
                        match pending.request with
                        | Request.Rename(_, request) -> request.title
                        | _ -> ""

                    { next with
                        feedback = ClientFeedback.progress "Session renamed." next.feedback }
                    |> clearRenameDraft pending.target title,
                    []
            | Notification.Call call when
                state.sessions.TryFind call.session
                |> Option.exists (fun snapshot ->
                    call.sequence < snapshot.path_position
                    || snapshot.history_position > 0L
                       && call.sequence <= snapshot.history_position
                       && not (snapshot.active_calls |> List.exists (fun active -> active.call = call.call)))
                ->
                state, []
            | Notification.Call call ->
                match state.calls.TryFind call.call with
                | Some prior when prior.sequence > call.sequence -> state, []
                | _ ->
                    let target = keyFor call.session state

                    let next =
                        { state with
                            calls = state.calls.Add(call.call, call) }

                    let preview =
                        call.result
                        |> Option.orElse call.problem
                        |> Option.orElse call.arguments
                        |> Option.defaultValue ""

                    let displayState =
                        if call.state = CallRunState.Blocked then
                            ItemState.Blocked
                        elif call.state = CallRunState.Settled && call.problem.IsSome then
                            ItemState.Failed
                        else
                            match call.state with
                            | CallRunState.Admitted -> ItemState.Admitted
                            | CallRunState.Running -> ItemState.Running
                            | CallRunState.Settled -> ItemState.Settled
                            | CallRunState.Blocked -> ItemState.Blocked
                            | CallRunState.Other value -> ItemState.Other value

                    let displayLabel =
                        if displayState = ItemState.Failed || displayState = ItemState.Blocked then
                            call.target.name
                            + (call.problem
                               |> Option.map (fun problem ->
                                   " · "
                                   + (if problem.Length > 80 then
                                          problem.Substring(0, 80) + "…"
                                      else
                                          problem))
                               |> Option.defaultValue "")
                        else
                            call.target.name

                    let entry =
                        { item
                              ("call:" + call.call)
                              ItemKind.Tool
                              displayLabel
                              preview
                              (ClientItemSource.Record call.sequence)
                              displayState with
                            call = Some call.call
                            tool = Some call.target.name
                            record = Some(RecordId.create call.call)

                            arguments = call.arguments
                            metadata =
                                call.approval
                                |> Option.map (fun approval ->
                                    JsonSerializer.SerializeToElement {| approval = approval |}) }

                    let next = if call.target.isModel then next else add target entry next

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

                    if
                        call.state <> CallRunState.Running
                        && (target = next.selected || next.conversations[target].historyLoaded)
                    then
                        history target None None next
                    else
                        next, []
            | Notification.Delta(session, turn, reasoning, text) ->
                let current = state.calls.TryFind turn

                let replaced =
                    state.sessions.TryFind session
                    |> Option.exists (fun snapshot ->
                        snapshot.path_position > 0L
                        && (current |> Option.forall (fun call -> call.sequence < snapshot.path_position)))

                if
                    replaced
                    || (current |> Option.exists (fun c -> c.state <> CallRunState.Running))
                then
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
            | Notification.Control(session, input, sequence, text) ->
                let target = keyFor session state
                let id = "input:" + input

                if
                    state.conversations.TryFind target
                    |> Option.exists (fun view -> view.items.ContainsKey id)
                then
                    state, []
                else
                    let entry =
                        { item id ItemKind.Control "control" text (ClientItemSource.Record sequence) ItemState.Complete with
                            record = Some(RecordId.create input)
                            availability = Some ContentAvailability.Chunked }

                    add target entry state, []
            | Notification.Reply(session, call, sequence, text, turn) ->
                let target = keyFor session state

                let id =
                    match turn with
                    | Some t -> "stream:" + t
                    | _ -> "call:" + call

                let previous =
                    state.conversations.TryFind target
                    |> Option.bind (fun view -> view.items.TryFind id)

                let parts =
                    match previous |> Option.map _.source with
                    | Some(ClientItemSource.Reply parts) -> parts
                    | _ -> Map.empty

                if
                    parts.ContainsKey call
                    || (previous |> Option.exists (fun item -> item.recordPosition.IsSome))
                then
                    state, []
                else
                    let parts = parts.Add(call, (sequence, text))

                    let combined =
                        parts
                        |> Map.toList
                        |> List.sortBy (fun (call, (sequence, _)) -> sequence, call)
                        |> List.map (snd >> snd)
                        |> String.concat ""

                    let exact =
                        previous |> Option.bind (fun item -> item.fullText.TryFind RecordField.Text)

                    let displayed, availability =
                        match exact, previous with
                        | Some retained, _ -> ClientText.ofString retained, ContentAvailability.Exact
                        | None, Some prior when ClientText.length prior.textContent > combined.Length ->
                            prior.textContent, ContentAvailability.Provisional
                        | _ -> ClientText.ofString combined, ContentAvailability.Chunked

                    let entry =
                        { item id ItemKind.Assistant "Agent" combined (ClientItemSource.Reply parts) ItemState.Complete with
                            textContent = displayed
                            call = turn |> Option.orElse (Some call)
                            turn = turn

                            record = Some(RecordId.create (turn |> Option.defaultValue call))
                            // A reply event confirms execution, but its text may only be
                            // a preview. Preserve a longer live body until the record is read.
                            availability = Some availability
                            fullText =
                                exact
                                |> Option.map (fun text -> Map.ofList [ RecordField.Text, text ])
                                |> Option.defaultValue Map.empty }

                    let next = change target (ConversationItems.put entry) state

                    if
                        availability = ContentAvailability.Provisional
                        && next.connected
                        && target = next.selected
                    then
                        loadTextFor target id RecordField.Text next
                    else
                        next, []

    /// Apply a validated event. ClientTransition owns validation, navigation, and presentation.
    let internal reduce event state =
        let model =
            panelModel state
            |> TerminalPanelModel.ensureWorkspace (state.selected, state.conversations[state.selected].workdir)

        let state =
            { state with
                panelModels = state.panelModels.Add(state.selected, model) }

        let next, effects = apply event state
        let next = invalidateWorkspace state next

        let rec refresh current =
            match current.metadataRefresh with
            | target :: rest when current.connected && not (hasPendingMetadata None current) ->
                let current = { current with metadataRefresh = rest }

                match current.conversations.TryFind target |> Option.bind _.session with
                | Some session -> requestSessionMetadata target session current
                | None -> refresh current
            | _ -> current, []

        let next, refreshEffects = refresh next
        let effects = effects @ refreshEffects
        next, effects
