namespace Galatea.Tui

open Galatea.App.Common
open System
open Galatea.Protocol
open Galatea.Terminal

module internal ClientRuntimeEvents =
    open ClientConversations
    open ClientRequests
    open ClientState
    open ClientDrafts

    let onSelectionCopied key snapshot (state: ClientSnapshot) =
        match state.interaction.readers.TryFind key with
        | Some reader ->
            let cleared = reader.ClearCopiedSelection snapshot

            let focus =
                if
                    key = state.readerKey
                    && canReturnFocusToComposer state
                    && state.focusOrigin.region = FocusRegion.Conversation
                    && reader.Selection.IsSome
                    && cleared.Selection.IsNone
                then
                    FocusIntent.Composer
                else
                    state.interaction.focusIntent

            { state with
                interaction =
                    { state.interaction with
                        readers = state.interaction.readers.Add(key, cleared)
                        focusIntent = focus
                    }
            },
            []
        | None -> state, []

    let onClipboardStarted operation target selection (state: ClientSnapshot) =
        let feedback =
            ClientFeedback.resolve (localOwner target ClientOperation.Copy) state.feedback

        { state with
            interaction =
                { state.interaction with
                    clipboardPending =
                        Some
                            {
                                operation = operation
                                target = target
                                selection = selection
                            }
                }
            feedback =
                if target = state.active.target then
                    ClientFeedback.progress "Copying..." feedback
                else
                    feedback
        },
        []

    let onClipboardFinished operation target result (state: ClientSnapshot) =
        match state.interaction.clipboardPending with
        | Some pending when pending.operation = operation && pending.target = target ->
            let feedback =
                match result with
                | Ok _ -> ClientFeedback.resolve (localOwner target ClientOperation.Copy) state.feedback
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
                            clipboardPending = None
                        }
                    feedback =
                        match result with
                        | Ok delivery when target = state.active.target ->
                            let message =
                                match delivery with
                                | ClipboardDelivery.Native -> "Copied."
                                | ClipboardDelivery.Terminal -> "Copy request sent to terminal."

                            ClientFeedback.confirm message feedback
                        | _ -> feedback
                }

            match result, pending.selection with
            | Ok _, Some(key, snapshot) -> onSelectionCopied key snapshot next
            | _ -> next, []
        | _ -> state, []

    let onGitBranchRead target id directory branch (state: ClientSnapshot) =
        match state.conversations.TryFind target with
        | Some view when
            view.gitBranchRequest =
                Some
                    {
                        id = id
                        directory = directory
                        session = view.session
                    }
            && view.workdir = directory
            ->
            change
                target
                (fun view ->
                    { view with
                        gitBranchCache =
                            Some
                                {
                                    directory = directory
                                    session = view.session
                                    branch = branch
                                }
                        gitBranchRequest = None
                    })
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
                        | Request.Message message when not message.context_only -> Some message.id
                        | _ -> None))

            let queued =
                [
                    for KeyValue(target, view) in state.conversations do
                        for message in view.queued do
                            yield target, message
                ]

            let retained =
                state.pending
                |> Map.filter (fun _ request ->
                    match request.request, request.context with
                    | Request.Message _, _
                    | Request.AnswerPayload _, _
                    | Request.Group(_, GroupRequest.Post _), _
                    | Request.Control(_, ControlRequest.Fork _), _
                    | Request.Control(_, ControlRequest.Rewind _), RequestContext.RestorePrompt _ -> true
                    | _ -> false)
                |> Map.map (fun _ pending ->
                    match pending.request with
                    | Request.AnswerPayload _
                    | Request.Group(_, GroupRequest.Post _) -> { pending with unconfirmed = true }
                    | _ -> pending)

            let next =
                { state with
                    connection = ConnectionState.Disconnected
                    pendingCopy = None
                    compactingSessions = Set.empty
                    recordProgress = Map.empty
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
                                        |> Option.filter (fun _ -> view.session.IsSome)
                                        |> Option.map (fun capabilities ->
                                            { capabilities with
                                                status = CapabilityStatus.Unavailable
                                                cursor = None
                                                notice = Some "Reconnect to refresh tools."
                                            })
                                })
                    feedback =
                        ClientFeedback.report
                            FeedbackOwner.Connection
                            (string<int64>(state.feedback.sequence + 1L))
                            None
                            (if
                                 pendingMessages.IsEmpty
                                 && not (
                                     retained
                                     |> Map.exists (fun _ pending ->
                                         pending.unconfirmed && pending.operation = ClientOperation.GroupPost)
                                 )
                             then
                                 "Connection dropped. " + reason
                             else
                                 "Connection dropped before confirmation. Check or retry your message.")
                            (state.pending
                             |> Map.fold
                                 (fun feedback id pending ->
                                     match pending.request, pending.context with
                                     | Request.Group(_, GroupRequest.Post _), _ ->
                                         ClientFeedback.report
                                             (requestOwner pending)
                                             id
                                             (Some pending.target)
                                             "Connection dropped before the group post was confirmed."
                                             feedback
                                     | _, RequestContext.SessionMetadata _ when pending.current ->
                                         ClientFeedback.report
                                             (requestOwner pending)
                                             id
                                             (Some pending.target)
                                             "Connection dropped while loading chat details."
                                             feedback
                                     | _ -> feedback)
                                 state.feedback)
                }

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
                                        state = ItemState.Unconfirmed
                                    }
                                elif item.state = ItemState.Streaming then
                                    { item with
                                        state = ItemState.Interrupted
                                        label = "Interrupted · output may be incomplete"
                                        availability = Some ContentAvailability.Partial
                                    }
                                else
                                    item)
                    })

            let next =
                { next with
                    conversations = views
                    presentationUpdates = Set.union next.presentationUpdates (views |> Map.keys |> Set.ofSeq)
                }

            let next =
                (next, state.pending)
                ||> Map.fold (fun current _ pending ->
                    match pending.context with
                    | RequestContext.ChatDefaultSave section ->
                        chatDefaultWarning
                            section
                            pending.target
                            "Applied to this chat; saving global default was unconfirmed after disconnect."
                            current
                    | _ -> current)

            let next =
                (next, List.rev queued)
                ||> List.fold (fun current (target, queued) ->
                    match queued.origin with
                    | MessageOrigin.Composer -> recover queued.message.id AdmissionState.NotSent current
                    | MessageOrigin.Shell _ -> shellDelivery target queued.origin ItemState.NotShared current)

            let next =
                (next, List.rev pendingMessages)
                ||> List.fold (fun current id -> recover id AdmissionState.Unknown current)

            PanelRouter.map
                (fun panel ->
                    let panel =
                        match panel.state with
                        | PanelPage.ModelPicker picker ->
                            let retained =
                                picker.availableModels
                                |> Map.toSeq
                                |> Seq.choose (fun (provider, entry) ->
                                    match entry with
                                    | AvailableModelState.Loading(_, previous) ->
                                        previous
                                        |> Option.map (fun models -> provider, AvailableModelState.Ready models)
                                    | _ -> Some(provider, entry))
                                |> Map.ofSeq

                            ClientPanel.setAvailableModels retained panel
                        | _ -> panel

                    { panel with
                        notice =
                            if panel.name = PanelKind.Btw && panel.request.IsSome then
                                Some(PanelNotice.Attention "Connection dropped before the answer arrived.")
                            else
                                panel.notice
                    }
                    |> ClientPanel.withRequest (panel.requestId |> Option.filter retained.ContainsKey))
                (ClientGroups.disconnected next),
            []

    let onReconnected (state: ClientSnapshot) =
        let next =
            { state with
                connection = ConnectionState.Connected
                sessions = state.sessions.disconnect ()
                host = None
                metadataRefresh =
                    state.selected :: (state.conversations |> Map.keys |> Seq.toList)
                    |> List.distinct
                feedback =
                    ClientFeedback.confirm
                        ("Reconnected.")
                        (ClientFeedback.resolve FeedbackOwner.Connection state.feedback)
            }

        let next, browser =
            ClientGroups.list (PanelRouter.mapStatus (fun local -> { local with snapshot = None }) next)

        let refreshed, effects =
            match next.panel with
            | Some { state = PanelPage.Hub _ } -> HubActions.search None next
            | Some({
                       state = PanelPage.Settings _ | PanelPage.ModelPicker _
                   } as panel)
            | Some({
                       state = PanelPage.SettingsDetail { detail = SettingsDetail.Collection _ }
                   } as panel) -> querySettings (RequestContext.SettingsRead panel.name) (SettingsRequest.Get None) next
            | Some { state = PanelPage.Context _ } -> requestContext next
            | Some { state = PanelPage.Tools _ } -> Tools.initialize true next
            | Some {
                       state = PanelPage.Profiles _ | PanelPage.SettingsDetail {
                                                                                   detail = SettingsDetail.SessionProfile _
                                                                               }
                   } -> listProfiles next
            | Some panel -> initializePanel panel next
            | None -> next, []

        refreshed, browser @ effects

    let onShellFinished target id share result (state: ClientSnapshot) =
        let entry, message = ClientShell.capture id share result

        let next =
            change
                target
                (fun view ->
                    { view with
                        shellRunning = None
                        shellPending = false
                    })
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
