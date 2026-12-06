namespace Galatea.Tui

open System
open System.IO
open Galatea.Protocol

/// Request identity, response ownership, supersession, and admission to the transport.
module internal ClientRequests =
    let correlate event (state: ClientSnapshot) =
        match event with
        | ClientEvent.Received frame ->
            match Response.requestId frame with
            | None -> if Response.consistent frame then Some event else None
            | Some id ->
                match state.pending.TryFind id with
                | None -> None
                | Some owner when Response.matches owner.request frame -> Some event
                | Some _ -> Some(ClientEvent.InvalidReply(id, Response.mismatch))
        | ClientEvent.InvalidReply(id, _) when not (state.pending.ContainsKey id) -> None
        | _ -> Some event

    let registerSubscription request (state: ClientSnapshot) =
        let sameStream previous =
            match request, previous with
            | Request.SessionSubscription _, Request.SessionSubscription _
            | Request.Group(_, GroupRequest.Subscribe _), Request.Group(_, GroupRequest.Subscribe _) -> true
            | _ -> false

        let pending =
            state.pending |> Map.filter (fun _ owner -> not (sameStream owner.request))

        let owner =
            {
                request = request
                target = state.active.target
                panelScope = None
                current = true
                context = RequestContext.Default
                unconfirmed = false
            }

        { state with
            pending = pending.Add(Request.id request, owner)
        }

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
                | Request.AnswerPayload(session, question, _), _ -> RequestSource.Answer(session, question)
                | Request.Settings(_, SettingsRequest.Get _), RequestContext.SettingsRead panel ->
                    RequestSource.SettingsPanel panel
                | Request.ReadHistory(_,
                                      {
                                          view = HistoryReadView.RecordText(record, field, _)
                                      }),
                  (RequestContext.RecordText entry | RequestContext.ConversationBody entry) ->
                    RequestSource.RecordText(record, entry, field)
                | _ -> RequestSource.Operation

            FeedbackOwner.Request(pending.target, pending.operation, source)

    let localFeedbackFor target action text (state: ClientSnapshot) =
        let owner = localOwner target action

        let feedback =
            ClientFeedback.report owner (string<int64>(state.feedback.sequence + 1L)) (Some target) text state.feedback

        if target = state.active.target then
            { feedback with
                actionOwner = Some owner
            }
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

    // Initialization chooses the namespace; allocation is a replayable transition.
    let requestId state =
        let sequence = state.requestSequence + 1L

        state.requestPrefix + "-" + string<int64> sequence,
        { state with
            requestSequence = sequence
        }

    let private isDefaultSave =
        function
        | Request.Settings(_, SettingsRequest.Update _) -> true
        | _ -> false

    let savingDefaults (state: ClientSnapshot) =
        state.pending |> Map.exists (fun _ pending -> isDefaultSave pending.request)

    let saveInProgress = "A settings save is already in progress."

    let private send initiatedByUser target panelScope context request (state: ClientSnapshot) =
        let pending =
            {
                target = target
                panelScope = panelScope
                context = context
                request = request
                unconfirmed = false
                current = true
            }

        let operation = pending.operation

        if not state.connected then
            { state with
                feedback = localFeedback operation "Reconnect to send." state
            },
            []
        elif isDefaultSave request && savingDefaults state then
            { state with
                feedback = localFeedback operation saveInProgress state
            },
            []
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
                            actionOwner = Some owner
                        }
                    else
                        state.feedback
                pending =
                    state.pending
                    |> Map.map (fun _ previous ->
                        if previous.current && supersedes previous then
                            { previous with current = false }
                        else
                            previous)
                    |> Map.add id pending
            }
            |> (fun next ->
                match panelScope with
                | Some scope ->
                    PanelRouter.map
                        (fun panel ->
                            if panel.scope = scope then
                                { ClientPanel.withRequest (Some id) panel with
                                    notice = None
                                }
                            else
                                panel)
                        next
                | None -> next),
            [ ClientEffect.Send request ]

    let sendAs target panelScope context request state =
        send true target panelScope context request state

    let sendBackground target panelScope context request state =
        send false target panelScope context request state
