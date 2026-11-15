namespace Galatea.Tui

open System
open System.IO
open Galatea.Protocol

/// Request identity, response ownership, supersession, and admission to the transport.
module internal ClientRequests =
    let accepts event (state: ClientSnapshot) =
        match event with
        | ClientEvent.Received notification ->
            match Response.key notification with
            | Some(id, _) ->
                state.pending.TryFind id
                |> Option.forall (fun pending -> Response.matches pending.request notification)
            | None -> true
        | _ -> true

    let localOwner target action = FeedbackOwner.Local(target, action)

    let operationOwner target operation =
        FeedbackOwner.Request(target, operation, RequestSource.Operation)

    let settingsReadOwner target panel =
        FeedbackOwner.Request(
            target,
            (ClientOperation.Settings SettingsOperation.Get),
            RequestSource.SettingsPanel panel
        )

    let requestOwner (pending: PendingRequest) =
        match pending.request with
        | Request.Message message -> FeedbackOwner.Message(pending.target, message.id)
        | request ->
            let source =
                match request, pending.context with
                | Request.Answer(_, _, question, _), _ -> RequestSource.Answer question
                | Request.Settings(_, SettingsRequest.Get _), RequestContext.SettingsRead panel ->
                    RequestSource.SettingsPanel panel
                | Request.ReadHistory(_, { view = HistoryReadView.ContentBytes(digest, _) }), _ ->
                    RequestSource.Content digest
                | Request.ReadHistory(_, { view = HistoryReadView.RecordText(record, entry, field, _) }), _ ->
                    RequestSource.RecordText(record, entry, field)
                | Request.Workspace(_, { action = WorkspaceAction.List(path, _, _, _) }), _ ->
                    RequestSource.Directory path
                | Request.Workspace(_, { action = WorkspaceAction.CaptureText(_, source) }), _ ->
                    // A retry for the same selection owns its previous failure, even after the source changes.
                    RequestSource.TextCapture { source with version = None }
                | Request.Workspace(_, { action = WorkspaceAction.CaptureFile(path, offset, maximum, _) }), _ ->
                    RequestSource.FileCapture(path, offset, maximum)
                | _ -> RequestSource.Operation

            FeedbackOwner.Request(pending.target, pending.operation, source)

    let localFeedback action text (state: ClientSnapshot) =
        let owner = localOwner state.selected action

        let feedback =
            ClientFeedback.report
                owner
                (string<int64> (state.feedback.sequence + 1L))
                (Some state.selected)
                text
                state.feedback

        { feedback with
            actionOwner = Some owner }

    let requestFeedback (pending: PendingRequest) id text (state: ClientSnapshot) =
        let owner = requestOwner pending

        if pending.current then
            ClientFeedback.report owner id (Some pending.target) text state.feedback
        else
            state.feedback

    let private directoryPath (state: ClientSnapshot) (pending: PendingRequest) =
        match pending.request with
        | Request.Workspace(_, { action = WorkspaceAction.List(path, _, _, _) }) ->
            let workdir = state.conversations[pending.target].workdir

            let path =
                try
                    Path.GetFullPath(path, Path.GetFullPath workdir)
                    |> Path.TrimEndingDirectorySeparator
                with
                | :? ArgumentException
                | :? NotSupportedException -> path

            Some path
        | _ -> None

    let ownsDirectory (pending: PendingRequest) (state: ClientSnapshot) =
        pending.current
        && pending.view
           |> Option.bind state.panels.TryFind
           |> Option.exists (fun panel ->
               panel.owner = pending.target
               && (panel.name = PanelKind.Files || panel.name = PanelKind.Reference))

    /// Pending reads contain their page identity; navigation needs no second request index.
    let retainPages (state: ClientSnapshot) =
        { state with
            pending =
                state.pending
                |> Map.filter (fun _ pending ->
                    match pending.request, pending.view with
                    | Request.Workspace(_, { action = WorkspaceAction.List _ }), Some _ -> ownsDirectory pending state
                    | _ -> true)
            interaction =
                { state.interaction with
                    referenceOrigin =
                        state.interaction.referenceOrigin
                        |> Option.filter (fun (target, _) ->
                            ClientPanels.forTarget target state
                            |> List.exists (fun panel -> panel.name = PanelKind.Reference)) } }

    /// A workspace request belongs to the binding that issued it, even after changing back.
    let invalidateWorkspace (before: ClientSnapshot) (state: ClientSnapshot) =
        let changed =
            state.presentationUpdates
            |> Seq.choose (fun target ->
                match before.conversations.TryFind target, state.conversations.TryFind target with
                | Some previous, Some view when previous.workdir <> view.workdir -> Some(target, view)
                | _ -> None)
            |> Map.ofSeq

        if changed.IsEmpty then
            state
        else
            let retired, pending =
                state.pending
                |> Map.partition (fun _ pending ->
                    changed.ContainsKey pending.target
                    && match pending.request with
                       | Request.Workspace _ -> true
                       | _ -> false)

            let state =
                { state with
                    pending = pending
                    feedback =
                        (state.feedback, retired)
                        ||> Map.fold (fun feedback _ pending -> ClientFeedback.resolve (requestOwner pending) feedback)
                        |> ClientFeedback.select state.selected
                    panelStates =
                        (state.panelStates, changed)
                        ||> Map.fold (fun models target view ->
                            models
                            |> Map.change
                                target
                                (Option.map (ConversationPanelState.ensureWorkspace (target, view.workdir)))) }

            let droppedReaderIds =
                state.panels
                |> Map.toSeq
                |> Seq.choose (fun (id, panel) ->
                    if
                        changed.ContainsKey panel.owner
                        && (panel.reader
                            |> Option.exists (fun reader -> reader.source <> ReaderSource.Capture))
                    then
                        Some id
                    else
                        None)
                |> Set.ofSeq

            let remainingNavigation =
                state.interaction.navigation
                |> List.filter (fun frame -> not (droppedReaderIds.Contains frame.pageId))

            let activePanel, remainingNavigation =
                match state.activePanel with
                | Some id when droppedReaderIds.Contains id ->
                    match remainingNavigation with
                    | head :: tail -> Some head.pageId, tail
                    | [] -> None, []
                | active -> active, remainingNavigation

            let state =
                { state with
                    activePanel = activePanel
                    panels = state.panels |> Map.filter (fun id _ -> not (droppedReaderIds.Contains id))
                    interaction =
                        { state.interaction with
                            navigation = remainingNavigation
                            searchReturn =
                                state.interaction.searchReturn
                                |> Option.filter (fun frame -> not (droppedReaderIds.Contains frame.pageId))
                            editors =
                                (state.interaction.editors, state.panels)
                                ||> Map.fold (fun editors _ panel ->
                                    if changed.ContainsKey panel.owner then
                                        editors.Remove(EditorKey.Page(panel.viewIdentity, PanelField.Path))
                                    else
                                        editors) } }

            ClientPanels.map
                (fun target panel ->
                    if
                        changed.ContainsKey target
                        && (List.contains panel.name [ PanelKind.Files; PanelKind.Changes; PanelKind.Reference ]
                            || panel.request |> Option.exists retired.ContainsKey)
                    then
                        let cleared =
                            panel
                            |> ClientPanel.withData None
                            |> ClientPanel.withTree DirectoryTree.empty
                            |> ClientPanel.withSearchSource None

                        { cleared with
                            request = None
                            view = PanelViewState.resetWorkspace panel.view
                            notice = Some "Workspace changed. Refresh to browse." }
                    else
                        panel)
                state

    // Initialization chooses the namespace; allocation is a replayable transition.
    let requestId state =
        let sequence = state.requestSequence + 1L

        state.requestPrefix + "-" + string<int64> sequence,
        { state with
            requestSequence = sequence }

    let private isDefaultSave =
        function
        | Request.Settings(_, SettingsRequest.SetDefaults _) -> true
        | _ -> false

    let savingDefaults (state: ClientSnapshot) =
        state.pending |> Map.exists (fun _ pending -> isDefaultSave pending.request)

    let private send initiatedByUser target view context request state =
        let pending =
            { target = target
              view = view
              context = context
              request = request
              current = true }

        let operation = pending.operation

        if not state.connected then
            { state with
                feedback = localFeedback operation "Disconnected; reconnect before sending." state },
            []
        elif isDefaultSave request && savingDefaults state then
            state, []
        else
            let id = Request.id request

            let owner = requestOwner pending
            let directory = directoryPath state pending

            let supersedes previous =
                if isDefaultSave previous.request then
                    false
                else
                    match directory, directoryPath state previous with
                    | Some path, Some previousPath ->
                        previous.target = target
                        && previous.view = view
                        && String.Equals(
                            path,
                            previousPath,
                            if OperatingSystem.IsWindows() then
                                StringComparison.OrdinalIgnoreCase
                            else
                                StringComparison.Ordinal
                        )
                    | _ -> previous.view = view && requestOwner previous = owner

            let order =
                match request with
                | Request.Message _ when not (List.contains id state.messageOrder) -> state.messageOrder @ [ id ]
                | _ -> state.messageOrder

            { state with
                messageOrder = order
                feedback =
                    if initiatedByUser && target = state.selected then
                        { state.feedback with
                            actionOwner = Some owner }
                    else
                        state.feedback
                pending =
                    state.pending
                    |> Map.map (fun _ previous ->
                        if previous.current && supersedes previous then
                            { previous with current = false }
                        else
                            previous)
                    |> Map.add id pending }
            |> (fun next ->
                match view with
                | Some view ->
                    ClientPanels.update
                        view
                        (fun panel ->
                            { panel with
                                request = Some id
                                notice = None })
                        next
                | None -> next),
            [ ClientEffect.Send request ]

    let sendAs target view context request state =
        send true target view context request state

    let sendBackground target view context request state =
        send false target view context request state
