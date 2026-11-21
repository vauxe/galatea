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

    /// Pending reads contain their page identity; navigation needs no second request index.
    let retainPages (state: ClientSnapshot) =
        { state with
            interaction =
                { state.interaction with
                    referenceOrigin =
                        state.interaction.referenceOrigin
                        |> Option.filter (fun (target, _) ->
                            ClientPanels.forTarget target state
                            |> List.exists (fun panel -> panel.name = PanelKind.Reference)) } }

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
                (fun target panel ->
                    if changed.Contains target && panel.name = PanelKind.Reference then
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

            let supersedes previous =
                not (isDefaultSave previous.request)
                && previous.view = view
                && requestOwner previous = owner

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
