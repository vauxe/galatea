namespace Galatea.Tui

open System
open System.IO
open Galatea.Protocol

/// Request identity, response ownership, supersession, and admission to the transport.
module internal ClientRequests =
    let accepts event (state: ClientSnapshot) =
        match event with
        | ClientEvent.Received notification ->
            match Response.requestId notification with
            | Some id ->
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
                | Request.Answer(_, session, question, _), _ -> RequestSource.Answer(session, question)
                | Request.Control(_, ControlRequest.Cancel session), RequestContext.ChannelCancel ->
                    RequestSource.ChannelCancel session
                | Request.Settings(_, SettingsRequest.Get _), RequestContext.SettingsRead panel ->
                    RequestSource.SettingsPanel panel
                | Request.ReadHistory(_, { view = HistoryReadView.RecordText(record, field, _) }),
                  (RequestContext.RecordText entry | RequestContext.ConversationBody entry) ->
                    RequestSource.RecordText(record, entry, field)
                | _ -> RequestSource.Operation

            FeedbackOwner.Request(pending.target, pending.operation, source)

    let localFeedbackFor target action text (state: ClientSnapshot) =
        let owner = localOwner target action

        let feedback =
            ClientFeedback.report owner (string<int64> (state.feedback.sequence + 1L)) (Some target) text state.feedback

        if target = state.active.target then
            { feedback with
                actionOwner = Some owner }
        else
            feedback

    let localFeedback action text (state: ClientSnapshot) =
        localFeedbackFor state.active.target action text state

    let requestFeedback (pending: PendingRequest) id text (state: ClientSnapshot) =
        let owner = requestOwner pending

        if pending.current then
            ClientFeedback.report owner id (Some pending.target) text state.feedback
        else
            state.feedback

    let retainReferenceOrigin (state: ClientSnapshot) =
        { state with
            interaction =
                { state.interaction with
                    referenceOrigin =
                        state.interaction.referenceOrigin
                        |> Option.filter (fun (target, _) ->
                            ClientPanels.exists
                                (fun panel -> panel.owner = target && panel.name = PanelKind.Reference)
                                state) } }

    /// Reference candidates belong to the working directory they were listed in.
    let invalidateWorkspace (before: ClientSnapshot) (state: ClientSnapshot) =
        let changed =
            state.presentationUpdates
            |> Seq.filter (fun target ->
                match before.conversations.TryFind target, state.conversations.TryFind target with
                | Some previous, Some view -> previous.workdir <> view.workdir
                | _ -> false)
            |> Set.ofSeq

        if changed.IsEmpty then
            state
        else
            ClientPanels.map
                (fun panel ->
                    if changed.Contains panel.owner && panel.name = PanelKind.Reference then
                        { panel with
                            state = PanelState.Reference None }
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
        | Request.Settings(_, SettingsRequest.Update _) -> true
        | _ -> false

    let savingDefaults (state: ClientSnapshot) =
        state.pending |> Map.exists (fun _ pending -> isDefaultSave pending.request)

    let private send initiatedByUser target panelScope context request state =
        let pending =
            { target = target
              panelScope = panelScope
              context = context
              request = request
              current = true }

        let operation = pending.operation

        if not state.connected then
            { state with
                feedback = localFeedback operation "Reconnect to send." state },
            []
        elif isDefaultSave request && savingDefaults state then
            state, []
        else
            let id = Request.id request

            let owner = requestOwner pending

            let supersedes previous =
                not (isDefaultSave previous.request)
                && (previous.panelScope = panelScope
                    || operation = ClientOperation.Settings SettingsOperation.Capabilities)
                && requestOwner previous = owner

            let order =
                match request with
                | Request.Message _ when not (List.contains id state.messageOrder) -> state.messageOrder @ [ id ]
                | _ -> state.messageOrder

            { state with
                messageOrder = order
                feedback =
                    if initiatedByUser && target = state.active.target then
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
                match panelScope with
                | Some scope ->
                    ClientPanels.map
                        (fun panel ->
                            if panel.scope = scope then
                                { panel with
                                    request = Some id
                                    notice = None }
                            else
                                panel)
                        next
                | None -> next),
            [ ClientEffect.Send request ]

    let sendAs target panelScope context request state =
        send true target panelScope context request state

    let sendBackground target panelScope context request state =
        send false target panelScope context request state
