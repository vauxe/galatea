namespace Galatea.Tui

open System
open System.Text
open System.Text.Json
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

    let localOwner target action = "local:" + target + ":" + action

    let operationOwner target operation = "request:" + target + ":" + operation

    let settingsReadOwner target panel =
        operationOwner target "get" + ":" + panel

    let requestOwner (pending: PendingRequest) =
        let owner = operationOwner pending.target pending.operation

        match pending.request with
        | Request.Settings(_, SettingsRequest.Get _) ->
            match pending.purpose with
            | PendingPurpose.SettingsRead panel -> settingsReadOwner pending.target panel
            | _ -> owner
        | Request.Message message -> "message:" + pending.target + ":" + message.id
        | Request.ReadHistory(_, read) ->
            let source =
                match read.view with
                | HistoryReadView.ContentBytes(digest, _) -> [ digest ]
                | HistoryReadView.RecordText(record, entry, field, _) -> [ record; defaultArg entry ""; field ]
                | HistoryReadView.Conversation _ -> []

            owner + ":" + JsonSerializer.Serialize source
        | Request.Workspace(_, request) ->
            let source =
                match request.action with
                | WorkspaceAction.List(path, _, _, _) -> Some(JsonSerializer.Serialize path)
                | WorkspaceAction.CaptureText(_, source) ->
                    Some(
                        JsonSerializer.Serialize(
                            (source.kind,
                             source.id,
                             source.path,
                             source.baseVersion,
                             source.target,
                             source.rangeStart,
                             source.rangeEnd)
                        )
                    )
                | WorkspaceAction.CaptureFile(path, offset, maximum, _) ->
                    Some(JsonSerializer.Serialize((path, offset, maximum)))
                | _ -> None

            match source with
            | None -> owner
            | Some source ->
                let identity =
                    source
                    |> Encoding.UTF8.GetBytes
                    |> System.Security.Cryptography.SHA256.HashData
                    |> Convert.ToHexString

                owner + ":" + identity
        | _ -> owner

    let localFeedback action text (state: ClientSnapshot) =
        let owner = localOwner state.selected action

        let feedback =
            ClientFeedback.report
                owner
                (string (state.feedback.sequence + 1L))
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

    /// Navigation determines which panels still own directory reads, including covered panels.
    let reconcileDirectoryRequests (before: ClientSnapshot) (state: ClientSnapshot) =
        let owners target =
            ClientPanels.forTarget target state |> List.map _.name |> Set.ofList

        let models =
            state.panelModels
            |> Map.map (fun target model ->
                let live = owners target

                { model with
                    directoryRequests =
                        model.directoryRequests
                        |> Map.filter (fun (panel, _) id -> live.Contains panel && state.pending.ContainsKey id) })

        let identities models =
            models
            |> Map.values
            |> Seq.collect (fun model -> model.directoryRequests |> Map.values)
            |> Set.ofSeq

        let retired =
            Set.union (identities before.panelModels) (identities state.panelModels)
            - identities models

        { state with
            panelModels = models
            pending = state.pending |> Map.filter (fun id _ -> not (retired.Contains id))
            interaction =
                { state.interaction with
                    referenceOrigin =
                        state.interaction.referenceOrigin
                        |> Option.filter (fun (target, _) -> (owners target).Contains "reference") } }

    /// A workspace request belongs to the binding that issued it, even after changing back.
    let invalidateWorkspace (before: ClientSnapshot) (state: ClientSnapshot) =
        let changed =
            state.conversations
            |> Map.filter (fun target view ->
                before.conversations.TryFind target
                |> Option.exists (fun previous -> previous.workdir <> view.workdir))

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
                    panelModels =
                        (state.panelModels, changed)
                        ||> Map.fold (fun models target view ->
                            models
                            |> Map.change
                                target
                                (Option.map (TerminalPanelModel.ensureWorkspace (target + "\u0000" + view.workdir))))
                    conversations =
                        state.conversations
                        |> Map.map (fun target view ->
                            if
                                changed.ContainsKey target
                                && view.reader
                                   |> Option.exists (fun reader -> reader.kind = "files" || reader.kind = "changes")
                            then
                                { view with
                                    reader = None
                                    readerVisible = false }
                            else
                                view) }

            ClientPanels.map
                (fun target panel ->
                    if
                        changed.ContainsKey target
                        && (List.contains panel.name [ "files"; "changes"; "reference" ]
                            || panel.request |> Option.exists retired.ContainsKey)
                    then
                        { panel with
                            request = None
                            data = None
                            notice = Some "Workspace changed. Refresh to browse." }
                    else
                        panel)
                state

    // Initialization chooses the namespace; allocation is a replayable transition.
    let requestId state =
        let sequence = state.requestSequence + 1L

        state.requestPrefix + "-" + string sequence,
        { state with
            requestSequence = sequence }

    let private isDefaultSave =
        function
        | Request.Settings(_, SettingsRequest.SetDefaults _) -> true
        | _ -> false

    let savingDefaults (state: ClientSnapshot) =
        state.pending |> Map.exists (fun _ pending -> isDefaultSave pending.request)

    let sendAs target (purpose: PendingPurpose) request state =
        let operation = purpose.operation

        if not state.connected then
            { state with
                feedback = localFeedback operation "Disconnected; reconnect before sending." state },
            []
        elif isDefaultSave request && savingDefaults state then
            state, []
        else
            let id = Request.id request

            let pending =
                { target = target
                  purpose = purpose
                  request = request
                  current = true }

            let owner = requestOwner pending

            let replacedRead =
                if target <> state.selected then
                    None
                else
                    match state.panel with
                    | Some panel -> panel.request
                    | None when state.workView = ClientWorkView.Settings -> state.settings.request
                    | None -> None

            let supersedes previous =
                if isDefaultSave previous.request then
                    false
                else
                    match purpose, previous.purpose with
                    | PendingPurpose.SettingsRead _, PendingPurpose.SettingsRead _ ->
                        previous.target = target && replacedRead = Some(Request.id previous.request)
                    | _ -> requestOwner previous = owner

            let order =
                match request with
                | Request.Message _ when not (List.contains id state.messageOrder) -> state.messageOrder @ [ id ]
                | _ -> state.messageOrder

            { state with
                messageOrder = order
                pending =
                    state.pending
                    |> Map.map (fun _ previous ->
                        if previous.current && supersedes previous then
                            { previous with current = false }
                        else
                            previous)
                    |> Map.add id pending },
            [ ClientEffect.Send request ]
