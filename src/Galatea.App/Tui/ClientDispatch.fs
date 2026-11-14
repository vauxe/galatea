namespace Galatea.Tui

open System
open System.IO
open System.Text
open Galatea.Protocol
open Galatea.Terminal

module internal ClientDispatch =
    open ClientConversations
    open ClientRequests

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
        state.drafts.submitted.TryFind id |> Option.exists _.recoveryPresented

    let metadataFailure target (state: ClientSnapshot) =
        state.feedback.conditions.TryFind(operationOwner target ClientOperation.SessionMetadata)
        |> Option.map _.text

    let localAction =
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

    let panelState state =
        state.panelStates.TryFind state.selected
        |> Option.defaultValue ConversationPanelState.empty

    let pageState (state: ClientSnapshot) =
        state.panel |> Option.map _.view |> Option.defaultValue PanelViewState.Empty

    let panelEditor field fallback (state: ClientSnapshot) =
        ClientEditors.panelEditor state.selected field fallback state

    let panelText field fallback (state: ClientSnapshot) =
        ClientEditors.panelText state.selected field fallback state

    let pageText field fallback (state: ClientSnapshot) =
        state.panel
        |> Option.map (fun panel -> ClientEditors.pageText panel field fallback state)
        |> Option.defaultValue fallback

    let panelDefaultValues (state: ClientSnapshot) =
        ClientEditors.defaultValues state.selected (panelState state) state

    let create workdir selector =
        { selected = selector
          requestPrefix = Guid.NewGuid().ToString("N")
          requestSequence = 0L
          workdir = workdir
          machineName = Environment.MachineName
          conversations = Map.ofList [ selector, fresh workdir ]
          presentationUpdates = Set.singleton selector
          sessionInstance = None
          host = None
          sessions = Map.empty
          calls = Map.empty
          pending = Map.empty
          queued = Map.empty
          messageOrder = []
          drafts = DraftRecoveryStore.empty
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
          panelStates = Map.empty
          interaction = TerminalInteractionState.empty
          connected = true
          feedback = ClientFeedback.empty
          attention = Set.empty }

    let draft state workdir =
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

    let pendingFork session (state: ClientSnapshot) =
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
            && (item.metadata |> Option.bind _.starts_turn) = Some true)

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

    let composerKey (state: ClientSnapshot) =
        EditorKey.composer state.selected (conversation state).shellMode

    let composerEditor (state: ClientSnapshot) =
        state.interaction.editors.TryFind(composerKey state)
        |> Option.defaultWith (fun () -> TextEditor())

    let composerFocused (state: ClientSnapshot) =
        let origin = state.focusOrigin

        origin.region = FocusRegion.Composer
        && (origin.key.IsNone || origin.composerControl = Some ComposerControl.Editor)

    let executionActive (state: ClientSnapshot) =
        let view = conversation state

        if view.shellMode then
            view.shellRunning.IsSome || view.shellPending
        else
            hasPendingCancel state.selected state
            || selectedSession state
               |> Option.exists (fun session -> session.running_calls > 0)

    let completionVisible (state: ClientSnapshot) =
        let current = composerEditor state

        let completion =
            state.interaction.completions.TryFind(composerKey state)
            |> Option.defaultWith (fun () -> CommandCompletion())

        state.panel
        |> Option.forall (fun panel -> TerminalLayout.isWorkArea panel.name || TerminalLayout.isInline panel.name)
        && not (conversation state).shellMode
        && (completion.Update(current.Text, current.Cursor, [])).Visible
        && composerFocused state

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

    let workspaceRequest action state : WorkspaceRequest =
        let view = conversation state

        { target =
            match view.session with
            | Some id -> WorkspaceTarget.Session id
            | None -> WorkspaceTarget.Directory view.workdir
          action = action }

    let workspace action state =
        ClientAction.QueryWorkspace(workspaceRequest action state)

    let historyRequest query state : HistoryRead =
        { session = (conversation state).session |> Option.defaultValue ""
          view = HistoryReadView.Conversation query }

    let queryHistory query state =
        ClientAction.QueryHistory(historyRequest query state)

    let currentDefaults (pending: PendingRequest) state =
        pending.current
        && match pending.request with
           | Request.Settings(_, SettingsRequest.Get workdir) ->
               workdir
               |> Option.forall (fun directory ->
                   state.conversations.TryFind pending.target
                   |> Option.exists (fun view -> view.session.IsNone && view.workdir = directory))
           | _ -> false

    let sessionQuery (panel: ClientPanel) (state: ClientSnapshot) =
        let model = panel.view

        { SessionsQuery.empty with
            include_ended = true
            attention_only = model.attentionOnly
            query = Some(ClientEditors.pageText panel PanelField.SessionQuery "" state)
            directory = nonempty (ClientEditors.pageText panel PanelField.DirectoryFilter "" state)
            state = model.stateFilter }

    let controlRequest create state =
        let target = (conversation state).session |> Option.defaultValue state.selected
        create target

    let control create state =
        ClientAction.SendControl(controlRequest create state)

    let refreshGitBranch state =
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

    let browserReply (pending: PendingRequest) id data before state =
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

    let requestContext request state =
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

    let requestSessionMetadata initiatedByUser target session state =
        let id, next = requestId state

        let request =
            Request.Sessions(
                id,
                { SessionsQuery.empty with
                    session_id = Some session
                    include_ended = true }
            )

        if initiatedByUser then
            sendAs target None RequestContext.SessionMetadata request next
        else
            sendBackground target None RequestContext.SessionMetadata request next

    let sendRequest context request (state: ClientSnapshot) =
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

    let rename title state =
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

    let requestHistory initiatedByUser target reveal (query: ConversationQuery) state =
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

            if initiatedByUser then
                sendAs target None RequestContext.Default request next
            else
                sendBackground target None RequestContext.Default request next

    let private historyBoundary target state =
        state.conversations[target].session
        |> Option.bind state.sessions.TryFind
        |> Option.filter (fun snapshot ->
            state.sessionInstance = Some snapshot.instance && snapshot.history_position > 0L)
        |> Option.map _.history_position

    let synchronizeHistory initiatedByUser target state =
        let view = state.conversations[target]

        match historyBoundary target state with
        | Some boundary when
            (target = state.selected || view.historyLoaded)
            && boundary > defaultArg view.historyThrough 0L
            ->
            requestHistory
                initiatedByUser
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

    let history initiatedByUser target (cursor: string option) (around: HistoryTarget option) state =
        if
            cursor.IsNone
            && around.IsNone
            && state.conversations[target].historyThrough.IsSome
        then
            synchronizeHistory initiatedByUser target state
        else
            requestHistory
                initiatedByUser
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

    let historySnapshot request (data: HistoryPage) =
        match request with
        | Request.ReadHistory(_, { view = HistoryReadView.Conversation query }) ->
            match data.snapshot with
            | None when query.through.IsNone -> Ok(query, None)
            | None -> Error "History response omitted its snapshot boundary."
            | Some position when query.through |> Option.exists ((<>) position) ->
                Error "History response does not match the requested snapshot boundary."
            | Some position -> Ok(query, Some position)
        | _ -> Error "History response has no conversation request."

    let finishHistory target id state =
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
            | Some targetId -> history false target None (Some targetId) next
            | None -> next, []
        | _ -> state, []

    let currentHistory target id request state =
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
                    |> Option.bind _.shell
                    |> Option.bind _.command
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

    let inputNavigation direction state =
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

    let updateEditor (key: EditorKey) (change: TextEditor -> TextEditor) (state: ClientSnapshot) =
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

    let clearRenameDraft (target: string) (title: string) (state: ClientSnapshot) =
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

    let applyTransition event transition (state: ClientSnapshot) =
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
            | ClientEvent.Act ClientAction.Escape
            | ClientEvent.Act ClientAction.RefreshLayout -> input
            | ClientEvent.Act _ ->
                { input with
                    interaction =
                        { input.interaction with
                            backtrackPrimed = false } }
            | _ -> input

        let (next: ClientSnapshot), effects = transition input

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

        { next with
            feedback = ClientFeedback.select next.selected next.feedback },
        effects

    /// Nested actions keep feedback and request invalidation around their direct handler call.
    let applyAction action transition state =
        applyTransition (ClientEvent.Act action) transition state

    let validationFailed action text (state: ClientSnapshot) =
        { state with
            feedback = localFeedback action text state },
        []

    let queryWorkspace request (state: ClientSnapshot) =
        let operation = ClientOperation.Workspace(WorkspaceAction.operation request.action)

        let validation =
            match request.action with
            | WorkspaceAction.CaptureText(_, source) -> CaptureSource.validate source
            | _ -> Ok()

        match validation with
        | Error reason ->
            applyAction (ClientAction.ValidationFailed(operation, reason)) (validationFailed operation (reason)) state
        | Ok() ->
            let id, next = requestId state
            let request = Request.Workspace(id, request)
            sendRequest (requestContext request next) request next

    let sendWorkspace action state =
        let request = workspaceRequest action state
        applyAction (ClientAction.QueryWorkspace request) (queryWorkspace request) state

    let querySettings request (state: ClientSnapshot) =
        let id, next = requestId state

        let request = Request.Settings(id, request)
        sendRequest (requestContext request next) request next

    let queryHistoryRequest request (state: ClientSnapshot) =
        let operation = ClientOperation.ofHistory request

        if String.IsNullOrWhiteSpace request.session then
            applyAction
                (ClientAction.ValidationFailed(operation, "History reads require a Session."))
                (validationFailed operation ("History reads require a Session."))
                state
        else
            let id, next = requestId state
            sendRequest RequestContext.Default (Request.ReadHistory(id, request)) next

    let readHistory query state =
        let request = historyRequest query state
        applyAction (ClientAction.QueryHistory request) (queryHistoryRequest request) state

    let queryConfiguration (state: ClientSnapshot) =
        let view = conversation state
        let directory = if view.session.IsNone then Some view.workdir else None

        let id, next = requestId state
        sendRequest RequestContext.Configuration (Request.Settings(id, SettingsRequest.Get directory)) next

    let sendControlRequest control (state: ClientSnapshot) =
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

    let sendControl create state =
        let request = controlRequest create state
        applyAction (ClientAction.SendControl request) (sendControlRequest request) state

    let refreshSelectedSessionMetadata initiatedByUser (state: ClientSnapshot) =
        match (conversation state).session with
        | None -> state, []
        | Some session when
            state.sessions.TryFind session
            |> Option.exists (fun snapshot -> snapshot.state <> SessionRunState.Ended)
            ->
            state, []
        | Some _ when not state.connected ->
            { state with
                feedback = localFeedback ClientOperation.SessionMetadata "Reconnect to load Session metadata." state },
            []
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
                let snapshot = state.sessions.TryFind id

                let view =
                    { draft state (snapshot |> Option.map _.binding.workdir |> Option.defaultValue "") with
                        session = Some id }

                { state with
                    conversations = state.conversations.Add(key, view)
                    presentationUpdates = state.presentationUpdates.Add key }

        let next =
            { next with
                selected = key
                pendingCopy = None
                workView = ClientWorkView.Conversation
                activePanel = None
                feedback = { next.feedback with transient = None } }

        let next, historyEffects = history userOwned key None None next

        let result, effects =
            if
                next.sessions.TryFind id
                |> Option.exists (fun snapshot ->
                    snapshot.state <> SessionRunState.Ended
                    && next.sessionInstance = Some snapshot.instance)
            then
                next, historyEffects
            else
                let loading, metadataEffects =
                    applyAction
                        ClientAction.RefreshSelectedSessionMetadata
                        (refreshSelectedSessionMetadata userOwned)
                        next

                loading, historyEffects @ metadataEffects

        if selectionChanged then
            { result with
                feedback =
                    { result.feedback with
                        actionOwner = None } },
            effects
        else
            result, effects

    let searchReferences target (state: ClientSnapshot) =
        if target <> state.selected then
            state, []
        else
            let queryText =
                if state.panel |> Option.exists (fun panel -> panel.name = PanelKind.Reference) then
                    panelText PanelField.ReferenceQuery "" state
                else
                    pageText PanelField.Path "." state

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
                                    PanelViewState.update (PanelAction.SetFileSearch(queryText, directory)) panel.view })
                        state
                | None -> state

            sendWorkspace (WorkspaceAction.Search(directory, queryText, WorkspaceSearchMode.Paths, None, 50)) next
